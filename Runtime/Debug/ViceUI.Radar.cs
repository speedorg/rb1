using System;
using System.Collections.Generic;
using System.IO;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.UIElements;

/// ViceUI: the HUD radar (MapView over MapAtlas, heading-up with the camera, zoom by speed) and its feed. Blips from the
/// client world (other players, foot cops and gang members, police cars, cash pickups) and from gameloop.json (hospitals,
/// police stations, gun shops, spray garages, mission starts), the mission goal or this HUD's waypoint (MapWaypoint, ViceUI.Map.cs), and the GPS line: A* on
/// the traffic lane graph (LaneRouter), Town.Plan when that finds nothing. Everything lives on this ViceUI instance.
/// Logs "[Vice] RADAR ..." on the first feed and every RadarLogEvery s (the Play proof reads it).
public partial class ViceUI
{
    public const float RadarLogEvery = 10f;
    public static readonly Color BlipCop = new(0.3f, 0.5f, 1f), BlipGang = new(0.9f, 0.25f, 0.25f), BlipCash = new(0.3f, 0.9f, 0.35f),
        BlipMission = new(1f, 0.82f, 0.2f), BlipWaypoint = new(0.86f, 0.42f, 0.95f), BlipPlayer = new(1f, 0.5f, 0.7f),
        BlipHospital = new(0.95f, 0.3f, 0.35f), BlipPolice = new(0.3f, 0.55f, 1f), BlipShop = new(1f, 0.6f, 0.2f), BlipSpray = new(0.35f, 0.82f, 0.38f);

    MapView m_Radar;
    readonly GpsSlot m_Gps = new();
    readonly LaneRouter m_Router = new();
    List<RadarBlip> m_Places, m_MissionBlips;
    World m_QWorld;
    int m_WaypointSeen;
    readonly Dictionary<World, (EntityQuery, EntityQuery, EntityQuery, EntityQuery)> m_QOther = new();   // the log's per-client counts
    (EntityQuery players, EntityQuery peds, EntityQuery cars, EntityQuery cash) m_Q;
    readonly List<World> m_QGone = new();
    float m_RadarRange = 140f, m_RadarLogAt = -1f;
    bool m_StepKnown; int m_StepId, m_StepNo;
    GoalKind m_GoalKind;

    public enum GoalKind : byte { None, Mission, Waypoint }
    static string GoalName(GoalKind k) => k == GoalKind.Mission ? "mission" : k == GoalKind.Waypoint ? "waypoint" : "none";

    /// Which goal the GPS drives to (pure, tested): the waypoint wins, else the mission step's place.
    public static GoalKind GpsGoal(bool waypoint, bool missionGoal) => waypoint ? GoalKind.Waypoint : missionGoal ? GoalKind.Mission : GoalKind.None;

    /// A new mission step with a place to go takes the GPS back from an older waypoint (pure, tested).
    public static bool MissionStepTakesGps(int lastId, int lastStep, int id, int step, bool hasGoal)
        => hasGoal && id != 0 && (id != lastId || step != lastStep);
    public MapView Radar => m_Radar;
    public GpsSlot Gps => m_Gps;

    /// The radar box for the HUD's minimap slot.
    VisualElement BuildRadar()
    {
        var box = new VisualElement { pickingMode = PickingMode.Ignore };
        box.AddToClassList("vice-minimap");
        box.style.overflow = Overflow.Hidden;
        box.style.backgroundColor = (Color)MapAtlas.Grass;
        m_Radar = new MapView { Atlas = MapAtlas.Texture, AtlasMin = MapAtlas.Min, AtlasMax = MapAtlas.Max, FocusOffset = new Vector2(0, 0.2f), RouteWidth = 4f, RimInset = 9f };
        box.Add(m_Radar);
        m_RadarLogAt = -1f;
        return box;
    }

    /// The fixed places as blips from gameloop.json (GameLoopData: hospitals, police stations, shops #22, sprays #23); short
    /// range on the radar (they show when near, like GTA's shop icons), all of them on the pause map.
    public static List<RadarBlip> Places(GameLoopData d)
    {
        var list = new List<RadarBlip>();
        foreach (var h in d.hospitals) list.Add(new RadarBlip(h.P, BlipHospital, BlipIcon.Glyph, 1f, 4, glyph: "H") { Cat = MapCat.Hospital });
        foreach (var s in d.policeStations) list.Add(new RadarBlip(s.P, BlipPolice, BlipIcon.Star, 1.1f, 4) { Cat = MapCat.Police });
        foreach (var s in d.shops) list.Add(new RadarBlip(s.P, BlipShop, BlipIcon.Glyph, 1f, 4, glyph: "G") { Cat = MapCat.Shop });
        foreach (var s in d.sprays) list.Add(new RadarBlip(s.P, BlipSpray, BlipIcon.Glyph, 1f, 4, glyph: "S") { Cat = MapCat.Spray });
        return list;
    }

    /// Camera heading (deg, 0 = north): the radar turns with the view. The aim yaw when there is no camera.
    static float ViewYaw()
    {
        var cam = Camera.main;
        return cam != null ? cam.transform.eulerAngles.y : ViceCamera.AimYaw;
    }

    void FeedRadar(bool have, float3 p, World w, bool me, MissionState ms, GameLoopData data)
    {
        if (m_Radar == null) return;
        var r = m_Radar;
        r.style.display = have ? DisplayStyle.Flex : DisplayStyle.None;
        if (!have)
        {
            // no player: nothing dynamic survives (the pause map copies these): fixed places only, no GPS line
            r.Blips.Clear(); r.Route.Clear(); m_Gps.Clear();
            if (m_Places != null) r.Blips.AddRange(m_Places);
            return;
        }
        // zoom by speed: on foot 140 m, in a car 160 -> 300 m with speed (eased)
        float want = ViceCamera.InCar ? math.lerp(160f, 300f, math.saturate(math.abs(ViceCamera.Speed) / 30f)) : 140f;
        m_RadarRange = math.lerp(m_RadarRange, want, 1f - math.exp(-Time.unscaledDeltaTime * 1.6f));
        // in a car: the car's forward (stopped or reversing too), not the free-look camera
        float2 carFwd = ViceCamera.InCar ? math.normalizesafe(ViceCamera.CarForward.xz) : float2.zero;
        float yaw = ViewYaw();
        r.Center = p.xz; r.Range = m_RadarRange; r.Rotation = yaw;
        r.Player = p; r.PlayerYaw = math.lengthsq(carFwd) > 0 ? math.degrees(math.atan2(carFwd.x, carFwd.y)) : ViceCamera.AimYaw;
        r.Blips.Clear(); r.Route.Clear();

        m_Places ??= Places(data);
        r.Blips.AddRange(m_Places);
        int places = m_Places.Count;
        if (w != null && w.IsCreated)
        {
            if (m_QWorld != w) { m_QWorld = w; m_Q = Queries(w.EntityManager); }   // built once per world, not per frame
            EcsBlips(m_Q, r.Blips);
        }
        if (me && ms.Id == 0)
        {
            if (m_MissionBlips == null)
            {
                m_MissionBlips = new List<RadarBlip>();
                foreach (var m in data.missions)
                    m_MissionBlips.Add(new RadarBlip(m.start.P, BlipMission, BlipIcon.Glyph, 1.1f, 8, true, string.IsNullOrEmpty(m.title) ? "M" : m.title.Substring(0, 1).ToUpperInvariant()) { Cat = MapCat.Mission });
            }
            r.Blips.AddRange(m_MissionBlips);
        }

        // GPS (GTA): the player's own waypoint wins over the mission route, but the mission goal pin always shows, and a new
        // mission step with a goal takes the GPS back (clears the waypoint); a waypoint set during the step overrides it again
        float3 mgoal = default;
        bool missionGoal = me && GameLoopHud.MissionGoal(ms, out mgoal);
        if (me)
        {
            if (m_StepKnown && MissionStepTakesGps(m_StepId, m_StepNo, ms.Id, ms.Step, missionGoal)) m_Waypoint.Clear();
            m_StepId = ms.Id; m_StepNo = ms.Step; m_StepKnown = true;
        }
        if (m_Waypoint.Has && math.distance(p.xz, m_Waypoint.At.xz) < GpsSlot.Arrive) m_Waypoint.Clear();
        if (m_Waypoint.Version != m_WaypointSeen) { m_WaypointSeen = m_Waypoint.Version; m_Gps.Invalidate(); }   // any move: recalc now
        m_GoalKind = GpsGoal(m_Waypoint.Has, missionGoal);
        if (missionGoal) r.Blips.Add(new RadarBlip(mgoal, BlipMission, BlipIcon.Pin, 1.1f, 11, true) { HeightArrows = true, Cat = MapCat.Mission });
        if (m_Waypoint.Has) r.Blips.Add(new RadarBlip(m_Waypoint.At, BlipWaypoint, BlipIcon.Pin, 1.1f, 11, true) { HeightArrows = true, Cat = MapCat.Waypoint });
        if (m_GoalKind != GoalKind.None)
        {
            var goal = m_GoalKind == GoalKind.Waypoint ? m_Waypoint.At : mgoal;
            m_Gps.Update(m_Router, ref TrafficGraph.Blob.Value, p, goal, carFwd, Time.unscaledTime);
            r.Route.AddRange(m_Gps.Points);
            r.RouteColor = m_GoalKind == GoalKind.Mission ? BlipMission : BlipWaypoint;
        }
        else m_Gps.Clear();
        r.Refresh();

        if (m_RadarLogAt < 0 || Time.unscaledTime - m_RadarLogAt >= RadarLogEvery)
        {
            m_RadarLogAt = Time.unscaledTime;
            string via = !m_Gps.Active ? "none" : m_Gps.ViaTown ? "town" : m_Gps.Points.Count > 1 ? "lanes" : "fail";
            Debug.Log(FormattableString.Invariant($"[Vice] RADAR world={(w != null ? w.Name : "-")} blips={r.Blips.Count} places={places} {Counts(r.Blips)} goal={GoalName(m_GoalKind)} route={m_Gps.Length:0}m via={via} pts={m_Gps.Points.Count} recalcs={m_Gps.Recalcs} atlas={(r.Atlas != null ? r.Atlas.width : 0)} at=({p.x:0},{p.z:0})"));
            // every client world in this process (2 clients in one process share this HUD): what its radar feed would show
            var tmp = new List<RadarBlip>();
            m_QGone.Clear();
            foreach (var kv in m_QOther) if (!kv.Key.IsCreated) m_QGone.Add(kv.Key);
            foreach (var gone in m_QGone) m_QOther.Remove(gone);   // disposed client worlds (reconnects) do not pile up
            foreach (var cw in World.All)
            {
                if (!cw.IsCreated || !cw.IsClient() || cw.IsThinClient()) continue;
                tmp.Clear();
                if (!m_QOther.TryGetValue(cw, out var qs)) m_QOther[cw] = qs = Queries(cw.EntityManager);
                EcsBlips(qs, tmp);
                Debug.Log($"[Vice] RADAR client={cw.Name} {Counts(tmp)}");
            }
        }
    }

    /// "players=n cops=n cars=n cash=n" of a blip list (the log's multiplayer proof: other players seen by this client).
    static string Counts(List<RadarBlip> blips)
    {
        int players = 0, cops = 0, cars = 0, cash = 0;
        foreach (var b in blips)
        {
            if (b.Icon == BlipIcon.Vehicle) cars++;
            else if (b.C == BlipPlayer && b.LongRange) players++;
            else if (b.C == BlipCop) cops++;
            else if (b.C == BlipCash) cash++;
        }
        return $"players={players} cops={cops} cars={cars} cash={cash}";
    }

    /// Blips from the client world: other players (long range), foot cops and gang members, police cars (flashing), cash.
    static (EntityQuery, EntityQuery, EntityQuery, EntityQuery) Queries(EntityManager em) => (
        em.CreateEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<LocalTransform>() },
            None = new[] { ComponentType.ReadOnly<GhostOwnerIsLocal>() },
        }),
        em.CreateEntityQuery(ComponentType.ReadOnly<PedWalker>(), ComponentType.ReadOnly<LocalTransform>()),
        em.CreateEntityQuery(ComponentType.ReadOnly<ViceCar>(), ComponentType.ReadOnly<LocalTransform>()),
        em.CreateEntityQuery(ComponentType.ReadOnly<CashPickup>(), ComponentType.ReadOnly<LocalTransform>()));

    /// Queries are the world's own (EntityManager caches them; they live as long as the world).
    static void EcsBlips((EntityQuery players, EntityQuery peds, EntityQuery cars, EntityQuery cash) qs, List<RadarBlip> blips)
    {
        {
            var q = qs.players;
            using var px = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            foreach (var x in px) blips.Add(new RadarBlip(x.Position, BlipPlayer, BlipIcon.Dot, 1.2f, 9, true) { HeightArrows = true, Cat = MapCat.Player });
        }
        {
            var q = qs.peds;
            using var pw = q.ToComponentDataArray<PedWalker>(Allocator.Temp);
            using var px = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            for (int i = 0; i < pw.Length; i++)
                if (pw[i].Look == ViceLife.LifeKinds.LookCop) blips.Add(new RadarBlip(px[i].Position, BlipCop, BlipIcon.Dot, 0.7f, 6) { Cat = MapCat.Cop });
                else if (pw[i].Look == ViceLife.LifeKinds.LookGang) blips.Add(new RadarBlip(px[i].Position, BlipGang, BlipIcon.Dot, 0.6f, 5) { Cat = MapCat.Gang });
        }
        {
            var q = qs.cars;
            using var cars = q.ToComponentDataArray<ViceCar>(Allocator.Temp);
            using var cx = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            bool flash = ((int)(Time.unscaledTime * 4f) & 1) == 0;
            for (int i = 0; i < cars.Length; i++)
            {
                if (cars[i].Color != GameLoopRules.PoliceColor) continue;
                var f = math.rotate(cx[i].Rotation, new float3(0, 0, 1));
                blips.Add(new RadarBlip(cx[i].Position, flash ? new Color(1f, 0.2f, 0.2f) : BlipCop, BlipIcon.Vehicle, 1f, 7) { Yaw = math.degrees(math.atan2(f.x, f.z)), Cat = MapCat.Cop });
            }
        }
        {
            var q = qs.cash;
            using var cx = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            foreach (var x in cx) blips.Add(new RadarBlip(x.Position, BlipCash, BlipIcon.Dot, 0.6f, 3) { Cat = MapCat.Cash });
        }
    }
}
