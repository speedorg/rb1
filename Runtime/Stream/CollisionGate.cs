using System.Collections.Generic;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Scripting.LifecycleManagement;
using Unity.Transforms;
using UnityEngine;

/// The under_world fixes (docs/DECISIONS.md "under_world"), all borrowed from GTA (re3 / gta-reversed):
///  1. Streaming gate = GTA's bIsStaticWaitingForCollision + CColStore::HasCollisionLoaded: a body whose cell has no
///     collision loaded in this world (or that left the 2 km map) is held still until it has. Characters (players, full
///     peds) through ThirdPersonCharacterControl.Frozen (the KCC update skips them); rigid bodies (cars) are pinned:
///     the pose is put back and the velocity zeroed after every physics step.
///  2. Fallen-body net = GTA's CWorld::RemoveFallenPeds / RemoveFallenCars (every 8 frames, below MAP_Z_LOW_LIMIT): the
///     server puts a body that is below FallenY or off the map back on the nearest sidewalk (characters) or lane (cars),
///     on the ground, still. It logs a "fallen_recover" event each time, so a new cause still shows (InvariantSystem
///     reports under_world from -5 m first).
///  3. Ground snap = GTA's CWorld::FindGroundZFor3DCoord: GroundY() for teleports and recoveries.
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
public partial class CollisionGateSystem : SystemBase
{
    public const float MapMargin = 20f;   // m past the city edge that still counts as "on the map" (city walls sit at the edge)
    [AutoStaticsCleanup]
    public static int FrozenChars, PinnedBodies, Freezes;
    public readonly Dictionary<Entity, LocalTransform> Pinned = new();

    public static bool OnMap(float3 p) => math.all(math.abs(p.xz) < CityLayout.Half + MapMargin);

    /// Collision under p is loaded in this world: on the map, its streamed cell loaded, and, near anything not loaded (a cell
    /// within EdgeCheck m, or no cell data at all: the CharLab crop), static ground under the probe point (the splitter puts a
    /// long road piece in the cell of its centre, so the last loaded cell's roads can end short of its border).
    public const float EdgeCheck = 40f;
    public static bool Ready(CityStreamingSystem s, in CollisionWorld cw, float3 p, float3 probe)
    {
        if (!OnMap(p) || !OnMap(probe)) return false;
        bool cells = s != null && StreamConfig.Enabled && CityStreamingSystem.Ready;
        if (cells && !s.IsCollisionReady(p)) return false;
        if (cells && s.IsCollisionReady(p + new float3(EdgeCheck, 0, 0)) && s.IsCollisionReady(p - new float3(EdgeCheck, 0, 0))
            && s.IsCollisionReady(p + new float3(0, 0, EdgeCheck)) && s.IsCollisionReady(p - new float3(0, 0, EdgeCheck))) return true;
        return GroundBelow(cw, p) && GroundBelow(cw, probe);
    }

    public static bool GroundBelow(in CollisionWorld cw, float3 p)
    {
        var input = new RaycastInput { Start = p + new float3(0, 1.5f, 0), End = p - new float3(0, 200f, 0), Filter = CollisionFilter.Default };
        var col = new StaticOnlyRayHit(cw.NumDynamicBodies);
        return cw.CastRay(input, ref col);
    }

    protected override void OnUpdate()
    {
        var stream = World.GetExistingSystemManaged<CityStreamingSystem>();
        if (!SystemAPI.HasSingleton<GameReady>() || !SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pw)) return;
        CompleteDependency();
        var cw = pw.CollisionWorld;
        bool off = UnderWorldScenarioSystem.Active && UnderWorldScenarioSystem.GateOff;
        int frozen = 0;
        foreach (var (ctl, xf, kb) in SystemAPI.Query<RefRW<ThirdPersonCharacterControl>, RefRO<LocalTransform>, RefRO<KinematicCharacterBody>>().WithAll<Simulate>())
        {
            var p = xf.ValueRO.Position;
            bool wait = !off && ctl.ValueRO.Seated == 0 && !Ready(stream, cw, p, p + new float3(kb.ValueRO.RelativeVelocity.x, 0, kb.ValueRO.RelativeVelocity.z) * 0.15f);
            if (wait && ctl.ValueRO.Frozen == 0) Freezes++;
            ctl.ValueRW.Frozen = (byte)(wait ? 1 : 0);
            if (wait) frozen++;
        }
        FrozenChars = frozen;
        // rigid bodies: cars (player, promoted, free); traffic rows are kinematic and analytic, ragdoll rigs follow their character.
        // The probe is the front bumper plus 0.15 s of travel, so a car stops at the end of the loaded road, not after its nose dips.
        var seen = new HashSet<Entity>();
        foreach (var (xf, v, e) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<PhysicsVelocity>>().WithAll<ViceCar, Simulate>().WithEntityAccess())
        {
            seen.Add(e);
            var p = xf.ValueRO.Position;
            bool pinned = Pinned.TryGetValue(e, out var pin);
            float3 vel = new float3(v.ValueRO.Linear.x, 0, v.ValueRO.Linear.z);
            float3 dir = math.lengthsq(vel) > 0.25f ? math.normalize(vel) : math.forward(xf.ValueRO.Rotation);
            dir.y = 0; dir = math.normalizesafe(dir);
            bool wait = !off && !Ready(stream, cw, p, p + dir * (TrafficGraph.HalfLen + math.length(vel) * 0.15f));
            if (wait && !pinned) { Pinned[e] = xf.ValueRO; Freezes++; }
            else if (!wait && pinned) Pinned.Remove(e);
        }
        if (Pinned.Count > seen.Count) foreach (var k in new List<Entity>(Pinned.Keys)) if (!seen.Contains(k)) Pinned.Remove(k);
        PinnedBodies = Pinned.Count;
    }

    /// Height of the static ground under (x, z), cast from above p (GTA FindGroundZFor3DCoord); false where nothing is loaded.
    public static bool GroundY(in CollisionWorld cw, float3 p, out float y, float above = 60f)
    {
        var input = new RaycastInput { Start = new float3(p.x, p.y + above, p.z), End = new float3(p.x, p.y - 400f, p.z), Filter = CollisionFilter.Default };
        var hits = new NativeList<Unity.Physics.RaycastHit>(Allocator.Temp);
        y = p.y;
        bool found = false; float best = float.MaxValue;
        if (cw.CastRay(input, ref hits))
            foreach (var h in hits)
                if (h.RigidBodyIndex >= cw.NumDynamicBodies && h.Fraction < best && PhysicsUtilities.IsCollidable(h.Material)) { best = h.Fraction; y = h.Position.y; found = true; }
        hits.Dispose();
        return found;
    }
}

/// Puts pinned rigid bodies back where they waited (after the step, before anything reads the new pose).
[UpdateInGroup(typeof(AfterPhysicsSystemGroup), OrderFirst = true)]
public partial class CollisionGatePinSystem : SystemBase
{
    protected override void OnUpdate()
    {
        var gate = World.GetExistingSystemManaged<CollisionGateSystem>();
        if (gate == null || gate.Pinned.Count == 0) return;
        var em = EntityManager;
        foreach (var kv in gate.Pinned)
        {
            if (!em.Exists(kv.Key) || !em.HasComponent<LocalTransform>(kv.Key) || !em.HasComponent<PhysicsVelocity>(kv.Key)) continue;
            em.SetComponentData(kv.Key, kv.Value);
            em.SetComponentData(kv.Key, new PhysicsVelocity());
        }
    }
}

/// Server: GTA RemoveFallenPeds / RemoveFallenCars. Every 8 ticks, a player, ped or car below FallenY or off the map goes
/// back to the nearest sidewalk (characters) or lane point (cars), snapped to the ground, velocity zero. Logged.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup), OrderLast = true)]
[UpdateBefore(typeof(InvariantSystem))]
public partial class FallenBodySystem : SystemBase
{
    public const float FallenY = -20f;
    [AutoStaticsCleanup]
    public static int Recovered;
    [AutoStaticsCleanup]
    public static string Last = "";

    protected override void OnCreate() { RequireForUpdate<GameReady>(); RequireForUpdate<NetworkTime>(); }

    protected override void OnUpdate()
    {
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        if (tick % 8 != 0 || (UnderWorldScenarioSystem.Active && UnderWorldScenarioSystem.NetOff)) return;
        CompleteDependency();
        var em = EntityManager;
        var fallen = new List<(Entity e, string kind, float3 p)>();
        foreach (var (xf, e) in SystemAPI.Query<RefRO<LocalTransform>>().WithAny<PlayerTag, ViceCar, PedWalker>().WithEntityAccess())
        {
            var p = xf.ValueRO.Position;
            if (p.y >= FallenY && CollisionGateSystem.OnMap(p) && math.all(math.isfinite(p))) continue;
            if (em.HasComponent<ThirdPersonCharacterControl>(e) && em.GetComponentData<ThirdPersonCharacterControl>(e).Seated != 0) continue;   // goes with its car
            string kind = em.HasComponent<PlayerTag>(e) ? "player" : em.HasComponent<ViceCar>(e) ? (em.HasComponent<AutoPilot>(e) ? "traffic-car" : "free-car") : "ped";
            fallen.Add((e, kind, p));
        }
        if (fallen.Count == 0) return;
        var cw = SystemAPI.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
        foreach (var (e, kind, p0) in fallen)
        {
            var p = math.all(math.isfinite(p0)) ? p0 : float3.zero;
            bool car = em.HasComponent<ViceCar>(e);
            float3 to; quaternion rot;
            if (car) { NearestLane(p, out to, out var fwd); rot = quaternion.LookRotationSafe(fwd, math.up()); }
            else
            {
                int block = Lanes.BlockOf(p);
                Lanes.PedPose(block, Lanes.Project(block, p, Lanes.PedOffset, Lanes.PedCorner), out to, out var fwd);
                rot = quaternion.LookRotationSafe(fwd, math.up());
            }
            to.y = CollisionGateSystem.GroundY(cw, to, out var gy, 3f) ? gy : 0f;
            to.y += car ? Lanes.CarRide + 0.3f : 0.1f;
            em.SetComponentData(e, LocalTransform.FromPositionRotation(to, rot));
            if (em.HasComponent<PhysicsVelocity>(e)) em.SetComponentData(e, new PhysicsVelocity());
            if (em.HasComponent<KinematicCharacterBody>(e)) { var kb = em.GetComponentData<KinematicCharacterBody>(e); kb.RelativeVelocity = 0; kb.ParentEntity = Entity.Null; em.SetComponentData(e, kb); }
            if (car && em.HasComponent<ViceCar>(e))
            {   // its people come along
                var vc = em.GetComponentData<ViceCar>(e);
                foreach (var who in new[] { vc.Driver, vc.Passenger })
                    if (who != Entity.Null && em.Exists(who)) { var w = em.GetComponentData<LocalTransform>(who); w.Position = to; em.SetComponentData(who, w); }
            }
            Recovered++;
            Last = $"{kind} {p0} -> {to}";
            EventLog.Write(World, tick, e, "fallen_recover", kind, $"\"from\":\"{p0}\",\"to\":\"{to}\"");
            Debug.LogWarning($"[Vice] fallen_recover tick={tick} {kind} entity={e.Index}:{e.Version} {p0} -> {to}");
        }
    }

    static void NearestLane(float3 p, out float3 best, out float3 fwd)
    {
        ref var g = ref TrafficGraph.Blob.Value;
        best = float3.zero; fwd = new float3(0, 0, 1);
        float bd = float.MaxValue;
        for (int l = 0; l < g.Lanes.Length; l++)
        {
            var ln = g.Lanes[l];
            for (int i = 0; i < ln.PtN; i++)
            {
                var q = g.Pts[ln.Pt0 + i];
                float d = math.distancesq(q.xz, p.xz);
                if (d < bd) { bd = d; best = q; int j = math.min(i + 1, ln.PtN - 1), k = j == i ? i - 1 : i; fwd = math.normalizesafe(j == i ? q - g.Pts[ln.Pt0 + k] : g.Pts[ln.Pt0 + j] - q, fwd); }
            }
        }
        fwd.y = 0;
    }
}

/// Closest-hit collector that keeps static bodies only (the streamed city), early out on the first.
public struct StaticOnlyRayHit : ICollector<Unity.Physics.RaycastHit>
{
    public int NumDynamic;
    public bool EarlyOutOnFirstHit => true;
    public float MaxFraction { get; private set; }
    public int NumHits { get; private set; }
    public StaticOnlyRayHit(int numDynamic) { NumDynamic = numDynamic; MaxFraction = 1f; NumHits = 0; }
    public bool AddHit(Unity.Physics.RaycastHit hit)
    {
        if (hit.RigidBodyIndex < NumDynamic || !PhysicsUtilities.IsCollidable(hit.Material)) return false;
        NumHits = 1; return true;
    }
}
