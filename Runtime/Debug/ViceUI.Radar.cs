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

/// ViceUI: the HUD radar (RadarView over MapAtlas, heading-up with the camera, zoom by speed) and its feed. Blips from the
/// client world (other players, foot cops and gang members, police cars, cash pickups) and from gameloop.json (hospitals,
/// police stations, gun shops, spray garages, mission starts), the mission goal or the waypoint, and the GPS line: A* on
/// the traffic lane graph (LaneRouter), Town.Plan when that finds nothing. Everything lives on this ViceUI instance.
/// Logs "[Vice] RADAR ..." on the first feed and every RadarLogEvery s (the Play proof reads it).
public partial class ViceUI
{
    public const float RadarLogEvery = 10f;
    public static readonly Color BlipCop = new(0.3f, 0.5f, 1f), BlipGang = new(0.9f, 0.25f, 0.25f), BlipCash = new(0.3f, 0.9f, 0.35f),
        BlipMission = new(1f, 0.82f, 0.2f), BlipWaypoint = new(0.86f, 0.42f, 0.95f), BlipPlayer = new(1f, 0.5f, 0.7f),
        BlipHospital = new(0.95f, 0.3f, 0.35f), BlipPolice = new(0.3f, 0.55f, 1f), BlipShop = new(1f, 0.6f, 0.2f), BlipSpray = new(0.35f, 0.82f, 0.38f);

    RadarView m_Radar;
    readonly GpsSlot m_Gps = new();
    readonly LaneRouter m_Router = new();
    List<RadarBlip> m_Places;
    float m_RadarRange = 140f, m_RadarLogAt = -1f;
    public RadarView Radar => m_Radar;
    public GpsSlot Gps => m_Gps;

    /// The radar box for the HUD's minimap slot.
    VisualElement BuildRadar()
    {
        var box = new VisualElement { pickingMode = PickingMode.Ignore };
        box.AddToClassList("vice-minimap");
        box.style.overflow = Overflow.Hidden;
        box.style.backgroundColor = (Color)MapAtlas.Grass;
        m_Radar = new RadarView { Atlas = MapAtlas.Texture, FocusOffset = new Vector2(0, 0.2f), RouteWidth = 4f, RimInset = 9f };
        box.Add(m_Radar);
        m_RadarLogAt = -1f;
        return box;
    }

    // gameloop.json places that GameLoopData does not carry (shops: PR #22, sprays: PR #23; both optional)
    [Serializable] class PlaceFile { public GameLoopData.XZ[] shops = new GameLoopData.XZ[0], sprays = new GameLoopData.XZ[0], sprayGarages = new GameLoopData.XZ[0]; }

    /// The fixed places as blips (short range: they show when near, like GTA's shop icons).
    public static List<RadarBlip> Places(GameLoopData d, string json)
    {
        var list = new List<RadarBlip>();
        foreach (var h in d.hospitals) list.Add(new RadarBlip(h.P, BlipHospital, BlipIcon.Glyph, 1f, 4, glyph: "H"));
        foreach (var s in d.policeStations) list.Add(new RadarBlip(s.P, BlipPolice, BlipIcon.Star, 1.1f, 4));
        PlaceFile f = null;
        try { f = json != null ? JsonUtility.FromJson<PlaceFile>(json) : null; } catch (Exception) { }
        f ??= new PlaceFile();
        foreach (var s in f.shops ?? Array.Empty<GameLoopData.XZ>()) list.Add(new RadarBlip(s.P, BlipShop, BlipIcon.Glyph, 1f, 4, glyph: "G"));
        foreach (var s in f.sprays ?? Array.Empty<GameLoopData.XZ>()) list.Add(new RadarBlip(s.P, BlipSpray, BlipIcon.Glyph, 1f, 4, glyph: "S"));
        foreach (var s in f.sprayGarages ?? Array.Empty<GameLoopData.XZ>()) list.Add(new RadarBlip(s.P, BlipSpray, BlipIcon.Glyph, 1f, 4, glyph: "S"));
        return list;
    }

    static string GameLoopJson()
    {
        try { return File.ReadAllText(Path.Combine(Application.streamingAssetsPath, "gameloop.json")); }
        catch (Exception) { return null; }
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
        if (!have) return;
        // zoom by speed: on foot 140 m, in a car 160 -> 300 m with speed (eased)
        float want = ViceCamera.InCar ? math.lerp(160f, 300f, math.saturate(math.abs(ViceCamera.Speed) / 30f)) : 140f;
        m_RadarRange = math.lerp(m_RadarRange, want, 1f - math.exp(-Time.unscaledDeltaTime * 1.6f));
        float yaw = ViewYaw();
        r.Center = p.xz; r.Range = m_RadarRange; r.Rotation = yaw;
        r.Player = p; r.PlayerYaw = ViceCamera.AimYaw;
        r.Blips.Clear(); r.Route.Clear();

        m_Places ??= Places(data, GameLoopJson());
        r.Blips.AddRange(m_Places);
        int places = m_Places.Count;
        if (w != null) EcsBlips(w.EntityManager, r.Blips);
        if (me && ms.Id == 0)
            foreach (var m in data.missions)
                r.Blips.Add(new RadarBlip(m.start.P, BlipMission, BlipIcon.Glyph, 1.1f, 8, true, string.IsNullOrEmpty(m.title) ? "M" : m.title.Substring(0, 1).ToUpperInvariant()));

        // GPS: the mission step's place, else the waypoint (cleared on arrival)
        if (GameLoopHud.HasWaypoint && ms.Id == 0 && math.distance(p.xz, GameLoopHud.Waypoint.xz) < GpsSlot.Arrive) GameLoopHud.HasWaypoint = false;
        if (me && GameLoopHud.Goal(ms, out var goal))
        {
            bool mission = ms.Id != 0;
            float2 heading = ViceCamera.InCar ? new float2(math.sin(math.radians(ViceCamera.AimYaw)), math.cos(math.radians(ViceCamera.AimYaw))) : float2.zero;
            m_Gps.Update(m_Router, ref TrafficGraph.Blob.Value, p, goal, heading, Time.unscaledTime);
            r.Route.AddRange(m_Gps.Points);
            r.RouteColor = mission ? BlipMission : BlipWaypoint;
            r.Blips.Add(new RadarBlip(goal, mission ? BlipMission : BlipWaypoint, BlipIcon.Pin, 1.1f, 11, true) { HeightArrows = true });
        }
        else m_Gps.Clear();
        r.Refresh();

        if (m_RadarLogAt < 0 || Time.unscaledTime - m_RadarLogAt >= RadarLogEvery)
        {
            m_RadarLogAt = Time.unscaledTime;
            string via = !m_Gps.Active ? "none" : m_Gps.ViaTown ? "town" : m_Gps.Points.Count > 1 ? "lanes" : "fail";
            Debug.Log(FormattableString.Invariant($"[Vice] RADAR world={(w != null ? w.Name : "-")} blips={r.Blips.Count} places={places} route={m_Gps.Length:0}m via={via} pts={m_Gps.Points.Count} recalcs={m_Gps.Recalcs} atlas={(r.Atlas != null ? r.Atlas.width : 0)} at=({p.x:0},{p.z:0})"));
        }
    }

    /// Blips from the client world: other players (long range), foot cops and gang members, police cars (flashing), cash.
    static void EcsBlips(EntityManager em, List<RadarBlip> blips)
    {
        using (var q = em.CreateEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<LocalTransform>() },
            None = new[] { ComponentType.ReadOnly<GhostOwnerIsLocal>() },
        }))
        {
            using var px = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            foreach (var x in px) blips.Add(new RadarBlip(x.Position, BlipPlayer, BlipIcon.Dot, 1.2f, 9, true) { HeightArrows = true });
        }
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PedWalker>(), ComponentType.ReadOnly<LocalTransform>()))
        {
            using var pw = q.ToComponentDataArray<PedWalker>(Allocator.Temp);
            using var px = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            for (int i = 0; i < pw.Length; i++)
                if (pw[i].Look == ViceLife.LifeKinds.LookCop) blips.Add(new RadarBlip(px[i].Position, BlipCop, BlipIcon.Dot, 0.7f, 6));
                else if (pw[i].Look == ViceLife.LifeKinds.LookGang) blips.Add(new RadarBlip(px[i].Position, BlipGang, BlipIcon.Dot, 0.6f, 5));
        }
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ViceCar>(), ComponentType.ReadOnly<LocalTransform>()))
        {
            using var cars = q.ToComponentDataArray<ViceCar>(Allocator.Temp);
            using var cx = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            bool flash = ((int)(Time.unscaledTime * 4f) & 1) == 0;
            for (int i = 0; i < cars.Length; i++)
            {
                if (cars[i].Color != GameLoopRules.PoliceColor) continue;
                var f = math.rotate(cx[i].Rotation, new float3(0, 0, 1));
                blips.Add(new RadarBlip(cx[i].Position, flash ? new Color(1f, 0.2f, 0.2f) : BlipCop, BlipIcon.Vehicle, 1f, 7) { Yaw = math.degrees(math.atan2(f.x, f.z)) });
            }
        }
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CashPickup>(), ComponentType.ReadOnly<LocalTransform>()))
        {
            using var cx = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            foreach (var x in cx) blips.Add(new RadarBlip(x.Position, BlipCash, BlipIcon.Dot, 0.6f, 3));
        }
    }
}
