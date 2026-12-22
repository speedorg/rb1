using System.Collections.Generic;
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
// Traffic at three levels on the town's lane graph (EcsTrafficSpike runtime, Vice glue):
//   row    = TrafficSim (IDM at 10 Hz, signals, give-way, lane changes, parking) on the server; each row is a
//            TrafficRow ghost holding a dead-reckoning keyframe that is rewritten only when it drifts.
//   dummy  = rows near a player carry a kinematic body on the keyframe pose (LaneBodyAssignSystem, Ambient.cs),
//            the same pose on the server and every client.
//   real   = the nearest rows to any player (Promoter: 40 within 150 m) and any row a car hits become Vice Car
//            ghosts driven by an autopilot that follows the row's lane and IDM acceleration.
// =====================================================================================

/// Server: steps the row sim, promotes/demotes, keeps one TrafficRow ghost per non-promoted row.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(PredictedSimulationSystemGroup))]
public partial class TrafficSystem : SystemBase
{
    public TrafficSim Sim;
    public Promoter Promoter;
    Entity[] m_RowEnt;
    int m_Frame;
    [AutoStaticsCleanup]
    public static int Rows, Promoted, Promotions, Demotions, Keyframes, Released;
    [AutoStaticsCleanup]
    public static double StepMs;
    public const int StepTicks = 6;              // 10 Hz rows
    public const float DriftM = 0.25f, DriftV = 0.5f;
    public const uint KeyframeTicks = 120;

    protected override void OnCreate() { RequireForUpdate<GameReady>(); RequireForUpdate<GamePrefabs>(); }

    protected override void OnDestroy()
    {
        Sim?.Dispose(); Sim = null;
        Rows = Promoted = Promotions = Demotions = Keyframes = Released = 0;
    }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        var prefabs = SystemAPI.GetSingleton<GamePrefabs>();
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        var tun = SystemAPI.GetSingleton<GameTuning>();
        if (Sim == null)
        {
            int n = math.max(1, (int)(ViceArgs.Traffic * math.saturate(tun.TrafficDensity)));
            Setup(new TrafficSim(TrafficGraph.Blob, n, TrafficParams.Default(RowModel.Idm), 12345), prefabs.Car);
        }

        // ---- contact promotions (a car hit a dummy body)
        var contacts = World.GetExistingSystemManaged<TrafficContactSystem>().Requests;
        foreach (var (row, car) in contacts)
        {
            if (!em.Exists(row) || !em.HasComponent<TrafficRow>(row)) continue;
            int i = em.GetComponentData<TrafficRow>(row).Row;
            if (Promoter.Cars.ContainsKey(i)) continue;
            var c = Promoter.Force(i);                       // parked rows stay dummies (no handoff, keep the collider)
            if (c == Entity.Null) continue;
            em.DestroyEntity(row); m_RowEnt[i] = Entity.Null;
            EventLog.Write(World, tick, c, "traffic_promote", "contact", $"\"by\":\"{car.Index}:{car.Version}\",\"row\":{i}");
        }
        contacts.Clear();

        // ---- a player took a promoted car: it leaves traffic
        foreach (var (vc, ap, e) in SystemAPI.Query<RefRO<ViceCar>, RefRO<AutoPilot>>().WithEntityAccess())
            if (Driven(em, vc.ValueRO.Driver)) { Promoter.Release(ap.ValueRO.Row, tick); Released++; }
        if (Released > 0)
        {
            using var q = SystemAPI.QueryBuilder().WithAll<ViceCar, AutoPilot>().Build().ToEntityArray(Allocator.Temp);
            foreach (var e in q) if (Driven(em, em.GetComponentData<ViceCar>(e).Driver)) em.RemoveComponent<AutoPilot>(e);
        }

        // ---- rows at 10 Hz (deadlines, so a server that batches ticks never skips a step or a selection)
        if (m_NextStep == 0 || (int)(tick - m_NextStep) >= 0)
        {
            m_NextStep = tick - tick % StepTicks + StepTicks;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Promoter.MirrorAll();
            Sim.Step().Complete();
            Sim.UpdatePositions().Complete();
            if (m_NextSelect == 0 || (int)(tick - m_NextSelect) >= 0)
            {
                m_NextSelect = tick - tick % 60 + 60;
                Promoter.Focus.Clear();
                foreach (var p in Ambient.PlayerPositions(this)) Promoter.Focus.Add(p);
                int p0 = Promoter.Promotions, d0 = Promoter.Demotions;
                Promoter.Select();
                Promotions += Promoter.Promotions - p0; Demotions += Promoter.Demotions - d0;
            }
            SyncGhosts(prefabs.TrafficRow, tick);
            StepMs = sw.Elapsed.TotalMilliseconds;
            Promoted = Promoter.Cars.Count;
        }

        // ---- abandoned cars (not traffic any more): gone when calm and far, or lost
        if (++m_Frame % 30 != 0) return;
        var players = Ambient.PlayerPositions(this);
        var drop = new List<Entity>();
        var spare = new List<(float near, Entity e)>();
        int abandoned = 0;
        foreach (var (vc, xf, v, calm, tel, e) in SystemAPI.Query<RefRO<ViceCar>, RefRO<LocalTransform>, RefRO<PhysicsVelocity>, RefRW<CarCalm>, RefRO<VehicleTelemetry>>().WithNone<AutoPilot>().WithEntityAccess())
        {
            if (Driven(em, vc.ValueRO.Driver)) { calm.ValueRW.Seconds = 0; continue; }
            float3 p = xf.ValueRO.Position;
            bool lost = p.y < -20f || !math.all(math.isfinite(p));
            if (!lost && em.HasComponent<CarHealth>(e) && em.GetComponentData<CarHealth>(e).State >= CarFire.Burning) continue;   // #15: CarWreckSystem owns burning cars and wrecks (gone at removeRadius)
            float near = Ambient.Nearest(players, p);
            bool quiet = math.length(v.ValueRO.Linear) < 1.5f && near > 60f;
            calm.ValueRW.Seconds = quiet || near > 250f ? calm.ValueRO.Seconds + 0.5f : 0f;
            if (lost || calm.ValueRO.Seconds > tun.DemoteCalmSeconds) drop.Add(e);
            else if (!(em.HasComponent<GhostOwner>(e) && em.GetComponentData<GhostOwner>(e).NetworkId > 0))   // exit sets -1: abandoned
            {
                abandoned++;
                if (near > 30f) spare.Add((near, e));
            }
        }
        foreach (var e in drop) { em.DestroyEntity(e); EventLog.Write(World, tick, e, "traffic_abandoned_removed", "calm"); }
        // cap: at most players + 8 abandoned traffic cars; the farthest go first (bots teleporting leave one per jump)
        int cap = players.Length + 8, over = abandoned - cap;
        if (over > 0)
        {
            spare.Sort((a, b) => b.near.CompareTo(a.near));
            for (int k = 0; k < over && k < spare.Count; k++) { em.DestroyEntity(spare[k].e); EventLog.Write(World, tick, spare[k].e, "traffic_abandoned_removed", "cap"); }
        }
    }

    uint m_NextStep, m_NextSelect;

    public void Setup(TrafficSim sim, Entity carPrefab)
    {
        Sim = sim;
        Sim.UpdatePositions().Complete();
        Promoter = new Promoter(Sim, EntityManager, carPrefab);
        m_RowEnt = new Entity[sim.Rows.Length];
        Rows = sim.Rows.Length;
    }

    /// #15: a gun hit a parked row's dummy: a real car replaces it on the spot (Promoter.Unpark); the dummy goes now (no
    /// overlap with the new car). Null when the dummy is not a parked row.
    public Entity Unpark(Entity dummy, uint tick)
    {
        var em = EntityManager;
        if (Promoter == null || !em.Exists(dummy) || !em.HasComponent<TrafficRow>(dummy)) return Entity.Null;
        var key = em.GetComponentData<TrafficRow>(dummy);
        if (key.Next != TrafficGraph.ParkedNext || key.Row < 0 || key.Row >= Sim.Rows.Length) return Entity.Null;
        var c = Promoter.Unpark(key.Row, tick);
        if (c == Entity.Null) return c;
        if (m_RowEnt[key.Row] == dummy) m_RowEnt[key.Row] = Entity.Null;
        em.DestroyEntity(dummy);
        EventLog.Write(World, tick, c, "traffic_unpark", "gun", $"\"row\":{key.Row}");
        return c;
    }

    /// #12: a player pressed F beside this row's dummy: the row becomes its physics car now (Promoter.Force, the dummy goes,
    /// like a contact promotion). Null when the row is parked or gone.
    public Entity TakeRow(Entity dummy, uint tick)
    {
        var em = EntityManager;
        if (Promoter == null || !em.Exists(dummy) || !em.HasComponent<TrafficRow>(dummy)) return Entity.Null;
        int i = em.GetComponentData<TrafficRow>(dummy).Row;
        if (i < 0 || i >= Sim.Rows.Length || Promoter.Cars.ContainsKey(i)) return Entity.Null;
        var c = Promoter.Force(i);
        if (c == Entity.Null) return c;
        if (m_RowEnt[i] == dummy) m_RowEnt[i] = Entity.Null;
        em.DestroyEntity(dummy);
        EventLog.Write(World, tick, c, "traffic_promote", "enter", $"\"row\":{i}");
        return c;
    }

    /// A car is driven only while its driver entity still exists (a disconnected bot leaves a stale reference).
    static bool Driven(EntityManager em, Entity driver) => driver != Entity.Null && em.Exists(driver);

    /// One ghost per non-promoted row; rewrite its keyframe when the dead-reckoned front drifts from the row.
    void SyncGhosts(Entity prefab, uint tick)
    {
        var em = EntityManager;
        ref var g = ref Sim.Graph.Value;
        for (int i = 0; i < Sim.Rows.Length; i++)
        {
            var r = Sim.Rows[i];
            bool promoted = (r.Flags & RowFlags.Promoted) != 0 || (r.Lane < 0 && r.Spot < 0);
            var e = m_RowEnt[i];
            if (e != Entity.Null && !em.Exists(e)) e = m_RowEnt[i] = Entity.Null;
            if (promoted)
            {
                if (e != Entity.Null) { em.DestroyEntity(e); m_RowEnt[i] = Entity.Null; }
                continue;
            }
            if (e == Entity.Null)
            {
                e = m_RowEnt[i] = em.Instantiate(prefab);
                em.SetComponentData(e, Key(r, i, tick, VisualAssets.CarColor(r.Id)));
                Keyframes++;
                continue;
            }
            var tr = em.GetComponentData<TrafficRow>(e);
            float sdr = tr.S0 + tr.Speed * (tick - tr.Tick0) / Lanes.TickRate;
            float err;
            if (r.Lane < 0) err = tr.Next == TrafficGraph.ParkedNext && tr.Lane == r.Spot ? 0f : float.MaxValue;
            else if (tr.Next == TrafficGraph.ParkedNext) err = float.MaxValue;
            else if (r.Lane == tr.Lane && r.Next == tr.Next) err = math.abs(sdr - r.S);
            else if (r.Lane == tr.Next) err = math.abs(sdr - g.Lanes[tr.Lane].Length - r.S);
            else err = float.MaxValue;
            bool parked = r.Lane < 0;
            if (err > DriftM || (!parked && (math.abs(tr.Speed - r.V) > DriftV || tick - tr.Key >= KeyframeTicks || r.Lane == tr.Next)))
            {
                em.SetComponentData(e, Key(r, i, tick, tr.Color));
                Keyframes++;
            }
        }
    }

    static TrafficRow Key(in Row r, int i, uint tick, byte color) => r.Lane < 0
        ? new TrafficRow { Lane = (ushort)r.Spot, Next = TrafficGraph.ParkedNext, S0 = 0, Tick0 = tick, Speed = 0, Color = color, Row = i, Key = tick }
        : new TrafficRow { Lane = (ushort)r.Lane, Next = (short)r.Next, S0 = r.S, Tick0 = tick, Speed = r.V, Color = color, Row = i, Key = tick };
}

/// Server: autopilot input for promoted traffic cars, after the input buffers are applied and before physics.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup))]
[UpdateBefore(typeof(PhysicsSystemGroup))]
public partial class AutoPilotSystem : SystemBase
{
    TrafficSystem m_Traffic;
    protected override void OnCreate() { RequireForUpdate<AutoPilot>(); }
    protected override void OnUpdate()
    {
        m_Traffic ??= World.GetExistingSystemManaged<TrafficSystem>();
        if (m_Traffic?.Promoter == null) return;
        CompleteDependency();
        m_Traffic.Promoter.Drive(1f / Lanes.TickRate);
    }
}
