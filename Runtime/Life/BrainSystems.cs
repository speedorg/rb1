using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace ViceLife
{
    static class HostCtx
    {
        public static void Fill(ref SystemState state, float t, float memTau)
        {
            var ent = state.EntityManager;
            ref var C = ref BrainHost.C;
            C.Move = state.GetComponentLookup<MoveCmd>(); C.Attack = state.GetComponentLookup<AttackCmd>(); C.Speech = state.GetComponentLookup<Speech>();
            C.Tr = state.GetComponentLookup<LocalTransform>(true); C.Hp = state.GetComponentLookup<Health>(true); C.InCar = state.GetComponentLookup<InCar>(true);
            C.Heard = state.GetComponentLookup<Heard>(true); C.Drive = state.GetComponentLookup<DriveFacts>(true); C.SlotF = state.GetComponentLookup<SlotFact>(true);
            C.Auto = state.GetComponentLookup<Autopilot>(true); C.Actor = state.GetComponentLookup<Actor>(true); C.Pid = state.GetComponentLookup<Pid>(true);
            C.Member = state.GetComponentLookup<GroupMember>(true); C.Lane = state.GetComponentLookup<LaneWalk>(); C.Route = state.GetComponentLookup<Route>();
            C.Seen = state.GetBufferLookup<Perceived>(true); C.Results = state.GetBufferLookup<ActResult>(); C.Mem = state.GetBufferLookup<MemoryRec>(true);
            var q = state.GetEntityQuery(ComponentType.ReadOnly<SimClock>());
            var w = q.GetSingletonEntity();
            C.Gossip = ent.GetBuffer<Gossip>(w); C.Dispatch = ent.GetBuffer<DispatchCall>(w); C.Heat = ent.GetBuffer<HeatRec>(w);
            C.Evidence = ent.GetBuffer<Evidence>(w); C.Areas = ent.GetBuffer<AreaCell>(w); C.Groups = ent.GetBuffer<GroupRec>(w); C.Noise = ent.GetBuffer<NoiseEvent>(w);
            C.Ids = ent.GetComponentData<IdMap>(w).Map; C.PosOf = ent.GetComponentData<SpatialGrid>(w).Pos;
            C.T = t; C.MemTau = memTau;
        }
    }

    // ------------------------------------------------------------------------------------------------ promotion (budget)
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LifeGroup))]
    [UpdateAfter(typeof(GossipLearnSystem))]
    public partial struct PromotionSystem : ISystem
    {
        float next;
        public void OnCreate(ref SystemState state) { state.RequireForUpdate<LifeConfig>(); }

        [BurstCompile(CompileSynchronously = true)]
        [WithPresent(typeof(Promoted))]
        partial struct ScoreJob : IJobEntity
        {
            [ReadOnly] public NativeArray<float3> Players; public float T, Range;
            void Execute(in LocalTransform tr, in Actor a, in BrainSlot slot, EnabledRefRO<Promoted> prom, ref Brainy b)
            {
                if (b.Brain == BrainType.None) { b.Score = -1; return; }
                if (b.Pinned != 0) { b.Score = 1e6f; return; }
                float d = 1e9f;
                for (int i = 0; i < Players.Length; i++) d = math.min(d, math.distance(Players[i], tr.Position));
                float w = a.Kind == ActorKind.Detective ? 3f : a.Kind == ActorKind.Cop ? 1.6f : a.Kind == ActorKind.Gang ? 1.3f : 1f;
                float s = d > Range * 2 ? 0 : w * Range / (Range + d);
                if (T - b.InterestT < 15 && d < Range * 2) s += 1.5f;
                if (prom.ValueRO) s *= slot.StateTag != 0 ? 2f : 1.25f;      // hysteresis; a busy brain (chasing, fleeing) holds on
                b.Score = s;
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            var cfg = SystemAPI.GetSingleton<LifeConfig>();
            var clock = SystemAPI.GetSingleton<SimClock>();
            if (clock.T < next) return;
            next = clock.T + cfg.PromoteEvery;
            long t0 = Prof.Now;
            var players = SystemAPI.QueryBuilder().WithAll<global::PlayerTag, LocalTransform>().Build().ToComponentDataArray<LocalTransform>(Allocator.TempJob);
            var pp = new NativeArray<float3>(players.Length, Allocator.TempJob);
            for (int i = 0; i < players.Length; i++) pp[i] = players[i].Position;
            new ScoreJob { Players = pp, T = clock.T, Range = cfg.PromoteRange }.ScheduleParallel();
            state.CompleteDependency();
            players.Dispose(); pp.Dispose();

            var q = SystemAPI.QueryBuilder().WithAll<Brainy, BrainSlot, Pid>().WithPresent<Promoted>().Build();
            var ents = q.ToEntityArray(Allocator.Temp);
            var bs = q.ToComponentDataArray<Brainy>(Allocator.Temp);
            var order = new NativeArray<Ranked>(ents.Length, Allocator.Temp);
            for (int i = 0; i < ents.Length; i++) order[i] = new Ranked { Score = -bs[i].Score, Index = i };
            order.Sort();
            var want = new NativeHashSet<Entity>(cfg.Budget * 2 + 1, Allocator.Temp);
            for (int i = 0; i < order.Length && want.Count < cfg.Budget; i++) if (-order[i].Score > 0.05f) want.Add(ents[order[i].Index]);

            HostCtx.Fill(ref state, clock.T, cfg.MemTau);
            var em = state.EntityManager;
            ref var prof = ref SystemAPI.GetSingletonRW<Profile>().ValueRW;
            long gc0 = System.GC.GetAllocatedBytesForCurrentThread();
            // demote first (frees slots), then promote
            for (int i = 0; i < ents.Length; i++)
            {
                var e = ents[i];
                bool on = em.IsComponentEnabled<Promoted>(e);
                if (on && !want.Contains(e))
                {
                    var slot = em.GetComponentData<BrainSlot>(e);
                    if (slot.Slot >= 0) BrainHost.Demote(slot.Slot);
                    else { em.SetComponentData(e, new MoveCmd { Mode = MoveMode.Lane }); var l = em.GetComponentData<LaneWalk>(e); l.Dir = 0; em.SetComponentData(e, l); }
                    slot.Slot = -1;
                    slot.StateTag = 0; em.SetComponentData(e, slot);
                    em.SetComponentEnabled<Promoted>(e, false);
                    prof.Demotions++;
                }
            }
            for (int i = 0; i < ents.Length; i++)
            {
                var e = ents[i];
                if (!want.Contains(e) || em.IsComponentEnabled<Promoted>(e)) continue;
                var slot = em.GetComponentData<BrainSlot>(e);
                int pid = em.GetComponentData<Pid>(e).Value;
                if (!BrainHost.Promote(e, pid, bs[i].Brain, ref slot)) continue;
                slot.Bucket = (byte)(pid % cfg.Buckets); slot.StateTag = 0;
                em.SetComponentData(e, slot);
                em.SetComponentEnabled<Promoted>(e, true);
                prof.Promotions++;
            }
            prof.PromoteGc += System.GC.GetAllocatedBytesForCurrentThread() - gc0;
            prof.PromoteMs += Prof.Ms(t0);
        }

        struct Ranked : System.IComparable<Ranked>
        {
            public float Score; public int Index;
            public int CompareTo(Ranked o) => Score != o.Score ? Score.CompareTo(o.Score) : Index.CompareTo(o.Index);
        }
    }

    // ------------------------------------------------------------------------------------------------ brain ticks (managed core)
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LifeGroup))]
    [UpdateAfter(typeof(SlotSystem))]
    public partial struct BrainTickSystem : ISystem
    {
        EntityQuery q;

        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<LifeConfig>();
            q = state.GetEntityQuery(ComponentType.ReadOnly<Promoted>(), ComponentType.ReadWrite<BrainSlot>());
        }

        public void OnUpdate(ref SystemState state)
        {
            var cfg = SystemAPI.GetSingleton<LifeConfig>();
            var clock = SystemAPI.GetSingleton<SimClock>();
            state.CompleteDependency();
            long t0 = Prof.Now;
            HostCtx.Fill(ref state, clock.T, cfg.MemTau);
            var ents = q.ToEntityArray(Allocator.Temp);
            int bucket = (int)(clock.Frame % cfg.Buckets);
            double step = clock.Dt * cfg.Buckets;
            bool gate = cfg.WakeMaxSleep > 0;
            var slots = state.GetComponentLookup<BrainSlot>(); var wakes = state.GetComponentLookup<Wake>();
            long gc0 = System.GC.GetAllocatedBytesForCurrentThread();
            int n = 0, slept = 0;
            for (int i = 0; i < ents.Length; i++)
            {
                var s = slots[ents[i]];
                if (s.Bucket != bucket || s.Slot < 0 || BrainHost.Agents[s.Slot] == null) continue;
                double dt = step;
                if (gate)
                {
                    var w = wakes[ents[i]];
                    double since = clock.T - BrainHost.LastTickT[s.Slot];
                    // the wake hash is made by PerceptionSystem in this same bucket visit (Burst, no extra pass)
                    if (s.StateTag == 0 && w.Due == 0 && BrainHost.C.Results[ents[i]].Length == 0 && since < cfg.WakeMaxSleep - 0.5 * step) { slept++; continue; }
                    w.Due = 0; wakes[ents[i]] = w;
                    // whole bucket steps, so the brain sees the time it slept; a new brain's first tick is one step
                    dt = since > cfg.WakeMaxSleep + step ? step : math.max(1, math.round(since / step)) * step;
                }
                BrainHost.LastTickT[s.Slot] = clock.T;
                s.StateTag = BrainHost.Tick(s.Slot, dt);
                slots[ents[i]] = s;
                n++;
            }
            ref var prof = ref SystemAPI.GetSingletonRW<Profile>().ValueRW;
            prof.TicksSlept += slept;
            prof.BrainGc += System.GC.GetAllocatedBytesForCurrentThread() - gc0;
            prof.BrainTicks += n;
            prof.BrainMs += Prof.Ms(t0);
        }
    }
}
