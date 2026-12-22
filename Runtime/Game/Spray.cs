using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;
using ViceLife;

// =====================================================================================================================
// Spray garages (#23; old Vice paid garage repair, GTA Pay 'n' Spray). Markers from gameloop.json "sprays". A player who
// drives a car into one and keeps it stopped for sprayStopTicks gets the respray when no cop or patrol-car driver sees them
// (the BS Brain heat record's CopSeenT is older than spraySeenS): stars 0 (the Life heat cleared in its own HeatRec, the
// path the HUD stars come from), car health back to full and any fire put out (CarWreck #15), sprayCost paid. Short of cash: refused, "Need $100".
// Seen: refused, nothing changes. Every result needs the car to leave the marker before the next try.
// =====================================================================================================================

public partial class GameLoopData
{
    public string spraySource;
    public XZ[] sprays = new XZ[0];
    public int sprayCost = 100;
    public int sprayStopTicks = 120;     // 2 s at 60 Hz
    public float sprayRadius = 5f;       // m around the marker (car centre)
    public float sprayStopSpeed = 0.5f;  // m/s: the car counts as stopped below this
    public float spraySeenS = 1.5f;      // s: a cop sighting this recent refuses the respray
}

public static class SprayResult { public const byte None = 0, Done = 1, NeedCash = 2, Seen = 3; }

/// Replicated: the last spray result (Seq bumps on each, the HUD shows its banner). Server-only: the stop timer.
public struct SprayState : IComponentData
{
    [GhostField] public byte Seq, Result;
    public int Ticks;                    // server: ticks stopped in the marker
    public uint LastTick;
    public byte Used;                    // server: a result was given; leave the marker to try again
}

public static partial class SprayRules
{
    [AutoStaticsCleanup]
    public static int Sprays, Refused;

    /// The marker index p is in (xz within sprayRadius), -1 when none.
    public static int At(GameLoopData d, float3 p)
    {
        for (int i = 0; i < d.sprays.Length; i++) if (math.distance(p.xz, new float2(d.sprays[i].x, d.sprays[i].z)) <= d.sprayRadius) return i;
        return -1;
    }

    /// HUD banner text for a result.
    public static string Banner(byte result, int cost) => result switch
    {
        SprayResult.Done => $"RESPRAYED\n-${cost}",
        SprayResult.NeedCash => $"Need ${cost}",
        SprayResult.Seen => "The cops can see you",
        _ => null,
    };

    /// Life on: a cop (or a patrol-car driver, faction 1) had this player in sight within spraySeenS (SenseSystems HeatJob
    /// stamps CopSeenT on every cop sighting of a wanted player).
    public static bool Seen(EntityManager em, Entity player, float seenS)
    {
        if (!em.HasComponent<Pid>(player)) return false;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<SimClock>(), ComponentType.ReadOnly<HeatRec>());
        if (q.CalculateEntityCount() != 1) return false;
        var single = q.GetSingletonEntity();
        float t = em.GetComponentData<SimClock>(single).T;
        int pid = em.GetComponentData<Pid>(player).Value;
        var hb = em.GetBuffer<HeatRec>(single, true);
        for (int i = 0; i < hb.Length; i++) if (hb[i].Offender == pid) return t - hb[i].CopSeenT <= seenS;
        return false;
    }

    /// Stars to 0: the Life heat record of this player cleared (HeatJob then derives 0 stars, LifeVice copies them to Wanted),
    /// and Wanted itself so the HUD drops them this tick.
    public static void ClearHeat(EntityManager em, Entity player)
    {
        em.SetComponentData(player, new Wanted { Stars = 0 });
        if (!em.HasComponent<Pid>(player)) return;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<SimClock>(), ComponentType.ReadWrite<HeatRec>());
        if (q.CalculateEntityCount() != 1) return;
        int pid = em.GetComponentData<Pid>(player).Value;
        var hb = em.GetBuffer<HeatRec>(q.GetSingletonEntity());
        for (int i = 0; i < hb.Length; i++)
            if (hb[i].Offender == pid) { var r = hb[i]; r.Heat = 0; r.Stars = 0; r.CopSeenT = -1e9f; hb[i] = r; }   // LastCrimeT kept: witnesses of the old crime must not add its heat again
    }

    /// No stars and a whole car that is not smoking or burning: a stop in the marker is just a stop (no charge, no banner;
    /// a player waiting in traffic on a marker kept paying $100 for nothing, night train 1 review).
    public static bool NothingToDo(EntityManager em, Entity player, Entity car)
    {
        if (em.GetComponentData<Wanted>(player).Stars != 0) return false;
        if (!em.HasComponent<CarHealth>(car)) return true;
        var h = em.GetComponentData<CarHealth>(car);
        return h.State == CarFire.Ok && h.Health >= CarWreck.Row.health - 0.01f;
    }

    /// One respray try (the player has sat stopped long enough): the result, and on Done the cash, stars and car health.
    public static byte Try(EntityManager em, Entity player, Entity car, GameLoopData d)
    {
        if (Seen(em, player, d.spraySeenS)) { Refused++; return SprayResult.Seen; }
        var cash = em.GetComponentData<Cash>(player);
        if (cash.Value < d.sprayCost) { Refused++; return SprayResult.NeedCash; }
        cash.Value -= d.sprayCost; em.SetComponentData(player, cash);
        ClearHeat(em, player);
        if (em.HasComponent<CarHealth>(car))
        {
            var h = em.GetComponentData<CarHealth>(car);
            // A smoking or burning car is fixed too: the fire goes out and the explosion fuse is cancelled (CarWreckSystem only
            // explodes State == Burning). A wreck never gets here (SpraySystem skips wrecks; their occupants are thrown out).
            if (h.State < CarFire.Wrecked) { h.Health = CarWreck.Row.health; h.State = CarFire.Ok; h.FuseEnd = 0; em.SetComponentData(car, h); }
        }
        Sprays++;
        return SprayResult.Done;
    }
}

/// Server: drivers stopped in a spray marker for sprayStopTicks get their respray try (SprayRules.Try).
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(GameLoopServerSystem))]
public partial class SpraySystem : SystemBase
{
    protected override void OnCreate() { RequireForUpdate<NetworkTime>(); }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        var data = GameLoopData.Get;
        if (data.sprays.Length == 0) return;
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        var players = SystemAPI.QueryBuilder().WithAll<PlayerTag, PlayerSeat, Cash, Wanted, SprayState>().Build().ToEntityArray(Allocator.Temp);
        foreach (var p in players)
        {
            var s = em.GetComponentData<SprayState>(p);
            uint dt = s.LastTick == 0 ? 1u : math.max(0u, tick - s.LastTick);
            s.LastTick = tick;
            var car = em.GetComponentData<PlayerSeat>(p).Car;
            bool driver = car != Entity.Null && em.Exists(car) && em.HasComponent<ViceCar>(car) && em.GetComponentData<ViceCar>(car).Driver == p
                && em.HasComponent<LocalTransform>(car) && !CarWreck.IsWreck(em, car);
            bool alive = (!em.HasComponent<MeleeBody>(p) || em.GetComponentData<MeleeBody>(p).Dead == 0) && (!em.HasComponent<PlayerFate>(p) || em.GetComponentData<PlayerFate>(p).Kind == 0);
            bool inside = driver && alive && SprayRules.At(data, em.GetComponentData<LocalTransform>(car).Position) >= 0;
            if (!inside) { s.Ticks = 0; s.Used = 0; em.SetComponentData(p, s); continue; }
            float v = em.HasComponent<PhysicsVelocity>(car) ? math.length(em.GetComponentData<PhysicsVelocity>(car).Linear) : 0f;
            if (s.Used != 0 || v > data.sprayStopSpeed) { s.Ticks = 0; em.SetComponentData(p, s); continue; }
            s.Ticks += (int)math.min(dt, 10u);
            if (s.Ticks >= data.sprayStopTicks && SprayRules.NothingToDo(em, p, car)) { s.Used = 1; s.Ticks = 0; }   // latch set: no result, no Seq bump
            else if (s.Ticks >= data.sprayStopTicks)
            {
                s.Result = SprayRules.Try(em, p, car, data);
                s.Seq++; s.Used = 1; s.Ticks = 0;
                Debug.Log($"[Vice] SPRAY {p}: {SprayRules.Banner(s.Result, data.sprayCost).Replace('\n', ' ')} (cash {em.GetComponentData<Cash>(p).Value}, stars {em.GetComponentData<Wanted>(p).Stars})");
                if (s.Result == SprayResult.Done && GameLoopSave.Enabled && em.HasComponent<GhostOwner>(p))   // paid: the cash is saved as a shop buy is
                    GameLoopSave.Write(em.GetComponentData<GhostOwner>(p).NetworkId, em.GetComponentData<Cash>(p), em.GetComponentData<MissionState>(p), em.GetComponentData<PackageState>(p), em.GetComponentData<Gun>(p));
            }
            em.SetComponentData(p, s);
        }
    }
}

/// Clients: a blue marker on every spray garage spot that streams in here.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class SprayViewSystem : SystemBase
{
    readonly List<GameObject> m_Markers = new();

    protected override void OnUpdate()
    {
        var d = GameLoopData.Get;
        if (m_Markers.Count == 0)
            foreach (var s in d.sprays)
            {
                if (!CityLayout.InLab(s.P)) continue;
                var go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                go.name = "SprayMarker";
                UnityEngine.Object.Destroy(go.GetComponent<UnityEngine.Collider>());
                go.transform.localScale = new Vector3(d.sprayRadius * 2f, 0.05f, d.sprayRadius * 2f);
                go.transform.position = new Vector3(s.x, 0.2f, s.z);
                go.GetComponent<MeshRenderer>().material.color = new Color(0.2f, 0.5f, 1f, 0.5f);
                m_Markers.Add(go);
            }
        if (m_Markers.Count == 0) Enabled = false;
    }

    protected override void OnDestroy()
    {
        foreach (var go in m_Markers) if (go != null) UnityEngine.Object.Destroy(go);
    }
}

public static partial class GameLoopHud
{
    /// The local player's spray state (client world).
    public static SprayState LocalSpray(EntityManager em)
    {
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<SprayState>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var a = q.ToComponentDataArray<SprayState>(Allocator.Temp);
        return a.Length > 0 ? a[0] : default;
    }
}
