using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Transforms;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Ambient life on the server: traffic rows (super-dummy: cursor only; dummy: kinematic body near players; full: a
// promoted Car ghost after a contact) and pedestrians (row on a sidewalk ring; full Character Controller ghost near
// players). Rows are static-optimized ghosts: sent once, the pose is analytic from (block, s0, tick0, speed).
// =====================================================================================

/// Rows near a player (server: any player; client: the local player) carry a kinematic body placed on the lane pose
/// of the tick being simulated. Same formula on server and client, so a predicted car meets the row where the server has it.
/// Rows are not predicted ghosts, so on the client GhostPredictionDisableSimulateSystem turns their Simulate off at
/// the start of every predicted tick, and BuildPhysicsWorld then builds a kinematic body without Simulate with zero
/// velocity (PhysicsWorldBuilder): the predicted car met a parked wall instead of a moving row (soft, wrong contact).
/// This system runs after that and turns Simulate back on for the rows it poses.
[BurstCompile]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
public partial struct LaneBodyPoseSystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt) || !nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        if (!SystemAPI.TryGetSingleton<LaneGraphRef>(out var graph)) return;
        ref var g = ref graph.Value.Value;
        foreach (var (row, xf, v, sim) in SystemAPI.Query<RefRO<TrafficRow>, RefRW<LocalTransform>, RefRW<PhysicsVelocity>, EnabledRefRW<Simulate>>()
                     .WithAll<LaneBody>().WithOptions(EntityQueryOptions.IgnoreComponentEnabledState))
        {
            sim.ValueRW = true;
            var r = row.ValueRO;
            TrafficGraph.CarPose(ref g, r, tick, out var p, out var q, out var f);
            xf.ValueRW = LocalTransform.FromPositionRotation(p, q);
            TrafficGraph.CarPose(ref g, r, tick + 1, out var p1, out var q1, out _);
            v.ValueRW.Linear = (p1 - p) * Lanes.TickRate;
            float3 f1 = math.rotate(q1, new float3(0, 0, 1));
            v.ValueRW.Angular = new float3(0, math.atan2(math.cross(f, f1).y, math.dot(f, f1)) * Lanes.TickRate, 0);
        }
    }
}

/// Adds / removes the dummy-level kinematic body on rows by distance (structural, every 10 frames).
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
[UpdateAfter(typeof(GhostSimulationSystemGroup))]
[UpdateBefore(typeof(PredictedSimulationSystemGroup))]
public partial class LaneBodyAssignSystem : SystemBase
{
    int m_Frame;
    [AutoStaticsCleanup]
    public static int BodiesServer, BodiesClient;
    protected override void OnCreate() { RequireForUpdate<GameTuning>(); RequireForUpdate<NetworkTime>(); }

    protected override void OnUpdate()
    {
        if (++m_Frame % 10 != 0) return;
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        bool server = World.IsServer();
        float r = SystemAPI.GetSingleton<GameTuning>().LaneBodyRadius;
        var focus = new NativeList<float3>(Allocator.Temp);
        foreach (var (xf, e) in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<PlayerTag>().WithEntityAccess())
            if (server || SystemAPI.IsComponentEnabled<GhostOwnerIsLocal>(e)) focus.Add(xf.ValueRO.Position);
        var em = EntityManager;
        var add = new NativeList<Entity>(Allocator.Temp);
        var remove = new NativeList<Entity>(Allocator.Temp);
        int count = 0;
        foreach (var (row, e) in SystemAPI.Query<RefRO<TrafficRow>>().WithEntityAccess())
        {
            TrafficGraph.CarPose(row.ValueRO, tick, out var p, out _, out _);
            float near = float.MaxValue;
            for (int i = 0; i < focus.Length; i++) near = math.min(near, math.distance(focus[i], p));
            bool has = SystemAPI.HasComponent<LaneBody>(e);
            if (!has && near < r) add.Add(e);
            else if (has && near > r * 1.2f) remove.Add(e);
            if (has) count++;
        }
        var col = VehicleFactory.ChassisCollider(em, VehicleHandling.ArcadeSedan, Layers.Dummy);
        foreach (var e in add)
        {
            TrafficGraph.CarPose(em.GetComponentData<TrafficRow>(e), tick, out var p, out var q, out _);
            if (!em.HasComponent<LocalTransform>(e)) em.AddComponentData(e, LocalTransform.FromPositionRotation(p, q));
            if (!em.HasComponent<LocalToWorld>(e)) em.AddComponentData(e, new LocalToWorld { Value = float4x4.TRS(p, q, 1) });
            em.AddComponentData(e, new PhysicsCollider { Value = col });
            em.AddComponentData(e, new PhysicsVelocity());
            em.AddComponentData(e, PhysicsMass.CreateKinematic(col.Value.MassProperties));
            em.AddSharedComponent(e, new PhysicsWorldIndex(0));
            em.AddComponent<LaneBody>(e);
        }
        foreach (var e in remove)
        {
            em.RemoveComponent<PhysicsCollider>(e);
            em.RemoveComponent<PhysicsVelocity>(e);
            em.RemoveComponent<PhysicsMass>(e);
            em.RemoveComponent<PhysicsWorldIndex>(e);
            em.RemoveComponent<LaneBody>(e);
        }
        count += add.Length - remove.Length;
        if (server) BodiesServer = count; else BodiesClient = count;
    }
}

/// Server: car-vs-row contacts this tick (promotion requests).
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(AfterPhysicsSystemGroup))]
public partial class TrafficContactSystem : SystemBase
{
    public readonly List<(Entity row, Entity car)> Requests = new();
    protected override void OnCreate() => RequireForUpdate<SimulationSingleton>();

    protected override void OnUpdate()
    {
        if (SystemAPI.GetSingleton<PhysicsWorldSingleton>().PhysicsWorldIndex.Value != 0) return;
        CompleteDependency();
        var rows = SystemAPI.GetComponentLookup<TrafficRow>(true);
        var cars = SystemAPI.GetComponentLookup<VehicleHandling>(true);
        foreach (var ev in SystemAPI.GetSingleton<SimulationSingleton>().AsSimulation().CollisionEvents)
        {
            if (rows.HasComponent(ev.EntityA) && cars.HasComponent(ev.EntityB)) Requests.Add((ev.EntityA, ev.EntityB));
            else if (rows.HasComponent(ev.EntityB) && cars.HasComponent(ev.EntityA)) Requests.Add((ev.EntityB, ev.EntityA));
        }
    }
}

/// Server-only bookkeeping on promoted cars.
public struct CarCalm : IComponentData { public float Seconds; }

/// Server: pedestrian population and level changes; walks full pedestrians along their ring.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
[UpdateAfter(typeof(GhostSimulationSystemGroup))]
[UpdateBefore(typeof(PredictedSimulationSystemGroup))]
public partial class PedSystem : SystemBase
{
    Random m_Rng = new Random(777);
    int m_Frame;
    [AutoStaticsCleanup]
    public static int Rows, Full, Promotions, Demotions;
    public const int MaxFullPeds = 64;   // full (physics) pedestrians on the server, all players together

    protected override void OnCreate() { RequireForUpdate<GameReady>(); RequireForUpdate<GamePrefabs>(); }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        var prefabs = SystemAPI.GetSingleton<GamePrefabs>();
        var tun = SystemAPI.GetSingleton<GameTuning>();
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        float dt = 1f / Lanes.TickRate;

        // ---- walk full pedestrians
        foreach (var (w, ctl, xf, rc) in SystemAPI.Query<RefRW<PedWalker>, RefRW<ThirdPersonCharacterControl>, RefRO<LocalTransform>, RefRO<RagdollCharacter>>().WithNone<ViceLife.LifeSteer>()) // Life-steered: LifeMoveSystem
        {
            ref var pw = ref w.ValueRW;
            if (ctl.ValueRO.Knocked != 0 || rc.ValueRO.Knocked != 0) { ctl.ValueRW.MoveVector = 0; pw.S = -1; continue; }
            float3 pos = xf.ValueRO.Position;
            if (pw.S < 0) pw.S = Lanes.Project(pw.Block, pos, Lanes.PedOffset, Lanes.PedCorner);
            pw.S += pw.Dir * pw.Speed * dt;
            Lanes.PedPose(pw.Block, pw.S + pw.Dir * 1.5f, out var target, out _);
            var d = target - pos; d.y = 0;
            float len = math.length(d);
            if (len > 4f) { pw.S = -1; }
            ctl.ValueRW.MoveVector = len > 1e-3f ? d / len * math.saturate(len) : 0;
            ctl.ValueRW.Jump = false;
        }

        if (++m_Frame % 15 != 0) return;
        var players = Ambient.PlayerPositions(this);

        // ---- full -> row
        var demote = new List<Entity>();
        foreach (var (w, xf, rc, e) in SystemAPI.Query<RefRW<PedWalker>, RefRO<LocalTransform>, RefRO<RagdollCharacter>>().WithNone<ViceLife.LifeNpc>().WithEntityAccess())
        {
            bool calm = rc.ValueRO.Knocked == 0 && rc.ValueRO.State == RagdollState.Animated && Ambient.Nearest(players, xf.ValueRO.Position) > tun.PedRowRadius;
            w.ValueRW.CalmTime = calm ? w.ValueRO.CalmTime + 0.25f : 0f;
            if (w.ValueRO.CalmTime > 1f || xf.ValueRO.Position.y < -20f) demote.Add(e);
        }
        // corpses (gun deaths, slice 7) leave after 30 s or once nobody is near; never back as a live row (Sol slice-7)
        var bury = new List<Entity>();
        foreach (var (mb, xf, e) in SystemAPI.Query<RefRO<MeleeBody>, RefRO<LocalTransform>>().WithAll<PedWalker>().WithNone<ViceLife.LifeNpc>().WithEntityAccess())
            if (mb.ValueRO.Dead != 0 && (tick - mb.ValueRO.LastHitTick > 1800 || Ambient.Nearest(players, xf.ValueRO.Position) > tun.PedRowRadius)) bury.Add(e);
        foreach (var e in bury) { demote.Remove(e); em.DestroyEntity(e); }
        foreach (var e in demote)
        {
            var w = em.GetComponentData<PedWalker>(e);
            var p = em.GetComponentData<LocalTransform>(e).Position;
            em.DestroyEntity(e);
            if (p.y < -20f) continue;
            SpawnRow(prefabs.PedRow, w.Block, Lanes.Project(w.Block, p, Lanes.PedOffset, Lanes.PedCorner), w.Dir * w.Speed, tick, w.Look, w.Pid);
            Demotions++;
        }

        // ---- row -> full (near a player)
        var promote = new List<Entity>();
        foreach (var (row, e) in SystemAPI.Query<RefRO<PedRow>>().WithEntityAccess())
        {
            var r = row.ValueRO;
            Lanes.PedPose(r.Block, Lanes.S(r.S0, r.Tick0, r.Speed, tick), out var p, out _);
            if (Ambient.Nearest(players, p) < tun.PedFullRadius) promote.Add(e);
        }
        int fullNow = SystemAPI.QueryBuilder().WithAll<PedWalker>().Build().CalculateEntityCount();
        foreach (var e in promote)
        {
            if (fullNow >= MaxFullPeds) break;   // many spread-out players: the rest stay rows until a slot frees
            fullNow++;
            var r = em.GetComponentData<PedRow>(e);
            float s = Lanes.S(r.S0, r.Tick0, r.Speed, tick);
            Lanes.PedPose(r.Block, s, out var p, out var f);
            em.DestroyEntity(e);
            var ped = em.Instantiate(prefabs.PedFull);
            sbyte dir = (sbyte)(r.Speed < 0 ? -1 : 1);
            em.SetComponentData(ped, LocalTransform.FromPositionRotation(p, quaternion.LookRotationSafe(f * dir, math.up())));
            em.SetComponentData(ped, new PedWalker { Block = r.Block, Dir = dir, Look = r.Look, S = s, Speed = math.abs(r.Speed), Pid = r.Pid });
            Promotions++;
        }

        // ---- population (rows + full)
        var rq = SystemAPI.QueryBuilder().WithAll<PedRow>().Build();
        var fq = SystemAPI.QueryBuilder().WithAll<PedWalker>().Build();
        int rows = rq.CalculateEntityCount(), full = fq.CalculateEntityCount();
        int want = (int)(ViceArgs.Peds * math.saturate(tun.PedDensity));
        for (int i = rows + full; i < want && i < rows + full + 100; i++)
        {
            int b = m_Rng.NextInt(0, Lanes.BlockCount);
            if (!CityLayout.InLab(new float3(Lanes.BlockCenter(b).x, 0, Lanes.BlockCenter(b).y))) continue;   // lab: its blocks only
            float s = m_Rng.NextFloat(0, Lanes.Perimeter(Lanes.PedOffset, Lanes.PedCorner));
            Lanes.PedPose(b, s, out var p, out _);
            if (Ambient.Nearest(players, p) < tun.PedRowRadius) continue;
            SpawnRow(prefabs.PedRow, b, s, m_Rng.NextFloat(1.1f, 1.6f) * (m_Rng.NextBool() ? 1 : -1), tick, (byte)m_Rng.NextInt(0, 8), NextPid++);
        }
        if (rows + full > want)
        {
            using var es = rq.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < rows + full - want && i < es.Length; i++) em.DestroyEntity(es[i]);
        }
        Rows = rq.CalculateEntityCount(); Full = fq.CalculateEntityCount();
    }

    /// The one Life id counter (pedestrians, players, NPCs, cars; ids are never reused in a server run).
    [AutoStaticsCleanup]
    public static int NextPid = 1000;

    void SpawnRow(Entity prefab, int block, float s, float speed, uint tick, byte look, int pid)
    {
        var e = EntityManager.Instantiate(prefab);
        EntityManager.SetComponentData(e, new PedRow { Block = (ushort)block, S0 = s, Tick0 = tick, Speed = speed, Look = look, Pid = pid });
    }
}

/// Server: rows, pedestrians and promoted cars farther than RelevancyRadius from a connection's player are not sent to it.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(TrafficSystem))]
public partial class AmbientRelevancySystem : SystemBase
{
    int m_Frame;
    protected override void OnCreate() { RequireForUpdate<GhostRelevancy>(); RequireForUpdate<GameTuning>(); }

    protected override void OnUpdate()
    {
        if (++m_Frame % 20 != 0) return;
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        float r = SystemAPI.GetSingleton<GameTuning>().RelevancyRadius;
        ref var rel = ref SystemAPI.GetSingletonRW<GhostRelevancy>().ValueRW;
        rel.GhostRelevancyMode = GhostRelevancyMode.SetIsIrrelevant;
        var set = rel.GhostRelevancySet;
        set.Clear();
        var conns = new NativeList<(int id, float3 pos)>(Allocator.Temp);
        var xfs = SystemAPI.GetComponentLookup<LocalTransform>(true);
        CompleteDependency();                                     // main-thread reads (character jobs write LocalTransform)
        foreach (var (id, link) in SystemAPI.Query<RefRO<NetworkId>, RefRO<PlayerLink>>())
            if (xfs.HasComponent(link.ValueRO.Player)) conns.Add((id.ValueRO.Value, xfs[link.ValueRO.Player].Position));
        if (conns.Length == 0) return;
        foreach (var (row, gi) in SystemAPI.Query<RefRO<TrafficRow>, RefRO<GhostInstance>>())
        {
            TrafficGraph.CarPose(row.ValueRO, tick, out var p, out _, out _);
            Mark(set, conns, p, r, gi.ValueRO.ghostId);
        }
        foreach (var (row, gi) in SystemAPI.Query<RefRO<PedRow>, RefRO<GhostInstance>>())
        {
            var rr = row.ValueRO;
            Lanes.PedPose(rr.Block, Lanes.S(rr.S0, rr.Tick0, rr.Speed, tick), out var p, out _);
            Mark(set, conns, p, r, gi.ValueRO.ghostId);
        }
        foreach (var (xf, gi) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<GhostInstance>>().WithAll<PedWalker>())
            Mark(set, conns, xf.ValueRO.Position, r, gi.ValueRO.ghostId);
        foreach (var (xf, gi) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<GhostInstance>>().WithAll<CarCalm>())
            Mark(set, conns, xf.ValueRO.Position, r, gi.ValueRO.ghostId);
    }

    static void Mark(NativeParallelHashMap<RelevantGhostForConnection, int> set, NativeList<(int id, float3 pos)> conns, float3 p, float r, int ghostId)
    {
        for (int i = 0; i < conns.Length; i++)
            if (math.distancesq(conns[i].pos, p) > r * r) set.TryAdd(new RelevantGhostForConnection(conns[i].id, ghostId), 1);
    }
}

public static class Ambient
{
    public static NativeList<float3> PlayerPositions(SystemBase sys)
    {
        var list = new NativeList<float3>(Allocator.Temp);
        var em = sys.EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<LocalTransform>());
        using var xs = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
        foreach (var x in xs) list.Add(x.Position);
        return list;
    }

    public static float Nearest(NativeList<float3> pts, float3 p)
    {
        float n = float.MaxValue;
        for (int i = 0; i < pts.Length; i++) n = math.min(n, math.distance(pts[i], p));
        return n;
    }
}
