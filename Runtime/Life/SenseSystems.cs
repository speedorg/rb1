using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Transforms;

namespace ViceLife
{
    /// Server: the Life simulation (BS Brain ECS host), after the predicted simulation (characters and physics moved).
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(Unity.Netcode.PredictedSimulationSystemGroup))]
    [UpdateAfter(typeof(MeleeHitSystem))]
    public partial class LifeGroup : ComponentSystemGroup { }

    static class Prof
    {
        public static long Now => System.Diagnostics.Stopwatch.GetTimestamp();
        public static double Ms(long t0) => (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    // ------------------------------------------------------------------------------------------------ clock + grid
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LifeGroup), OrderFirst = true)]
    public partial struct GridSystem : ISystem
    {
        public void OnCreate(ref SystemState state) { state.RequireForUpdate<SpatialGrid>(); state.RequireForUpdate<SimClock>(); }

        [BurstCompile(CompileSynchronously = true)]
        partial struct Fill : IJobEntity
        {
            public NativeParallelMultiHashMap<int, GridItem>.ParallelWriter Map; public NativeParallelHashMap<Entity, float3>.ParallelWriter Pos; public float Cell;
            [ReadOnly] public ComponentLookup<Car> Cars; [ReadOnly] public ComponentLookup<CrimeFlag> Crimes; [ReadOnly] public ComponentLookup<InCar> InCars;
            void Execute(Entity e, in Pid pid, in Actor a, in LocalTransform tr, in Vel v)
            {
                var it = new GridItem { E = e, Pid = pid.Value, Pos = tr.Position, Vel = v.Value, Kind = a.Kind, Faction = a.Faction, Armed = a.Armed, CrimeT = -1e9f };
                if (Crimes.HasComponent(e)) it.CrimeT = Crimes[e].LastT;
                if (Cars.HasComponent(e)) it.Siren = Cars[e].Siren;
                if (InCars.HasComponent(e)) it.Car = InCars[e].Car;
                Map.Add(Key(tr.Position, Cell), it); Pos.TryAdd(e, tr.Position);
            }
        }
        public static int Key(float3 p, float cell) => Key((int)math.floor(p.x / cell), (int)math.floor(p.z / cell));
        public static int Key(int x, int z) => (x + 4096) * 8192 + (z + 4096);

        public void OnUpdate(ref SystemState state)
        {
            long t0 = Prof.Now;
            // the clock is LifeBootSystem's (server ticks)
            ref var g = ref SystemAPI.GetSingletonRW<SpatialGrid>().ValueRW;
            state.CompleteDependency();
            g.Map.Clear(); g.Pos.Clear();
            int n = SystemAPI.QueryBuilder().WithAll<Pid, Actor, LocalTransform, Vel>().Build().CalculateEntityCount();
            if (g.Map.Capacity < n) g.Map.Capacity = n * 2;
            if (g.Pos.Capacity < n) g.Pos.Capacity = n * 2;
            new Fill { Map = g.Map.AsParallelWriter(), Pos = g.Pos.AsParallelWriter(), Cell = g.Cell, Cars = SystemAPI.GetComponentLookup<Car>(true),
                Crimes = SystemAPI.GetComponentLookup<CrimeFlag>(true), InCars = SystemAPI.GetComponentLookup<InCar>(true) }.ScheduleParallel();
            state.CompleteDependency();
            SystemAPI.GetSingletonRW<Profile>().ValueRW.GridMs += Prof.Ms(t0);
        }
    }

    // ------------------------------------------------------------------------------------------------ hearing (all NPCs)
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LifeGroup))]
    [UpdateAfter(typeof(GridSystem))]
    public partial struct HearingSystem : ISystem
    {
        public void OnCreate(ref SystemState state) => state.RequireForUpdate<NoiseEvent>();

        [BurstCompile(CompileSynchronously = true)]
        partial struct HearJob : IJobEntity
        {
            [ReadOnly] public NativeArray<NoiseEvent> Ev; public float T;
            void Execute(in LocalTransform tr, in Pid pid, ref Heard h, ref Brainy b)
            {
                for (int i = 0; i < Ev.Length; i++)
                {
                    var e = Ev[i];
                    if (e.T <= h.T || e.SourcePid == pid.Value) continue;
                    if (math.distancesq(e.Pos, tr.Position) > e.Radius * e.Radius) continue;
                    if (e.Kind == NoiseKind.Siren) continue;          // sirens are seen by drivers (DriveFacts), not feared
                    h.Pos = e.Pos; h.T = e.T; h.Kind = (byte)e.Kind; h.SourcePid = e.SourcePid;
                    if (e.Kind == NoiseKind.Gunshot || e.Kind == NoiseKind.Fight || e.Kind == NoiseKind.Scream) b.InterestT = T;
                }
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            long t0 = Prof.Now;
            float t = SystemAPI.GetSingleton<SimClock>().T;
            var noise = SystemAPI.GetSingletonBuffer<NoiseEvent>();
            for (int i = noise.Length - 1; i >= 0; i--) if (t - noise[i].T > 1.5f) noise.RemoveAt(i);   // noises last 1.5 s (spike rule)
            var ev = noise.ToNativeArray(Allocator.TempJob);
            if (ev.Length > 0) new HearJob { Ev = ev, T = t }.ScheduleParallel();
            state.CompleteDependency();
            ev.Dispose();
            SystemAPI.GetSingletonRW<Profile>().ValueRW.HearingMs += Prof.Ms(t0);
        }
    }

    // ------------------------------------------------------------------------------------------------ gossip -> memory (all NPCs, 1 Hz)
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LifeGroup))]
    [UpdateAfter(typeof(HearingSystem))]
    public partial struct GossipLearnSystem : ISystem
    {
        float next;
        public void OnCreate(ref SystemState state) => state.RequireForUpdate<Gossip>();

        [BurstCompile(CompileSynchronously = true)]
        partial struct LearnJob : IJobEntity
        {
            [ReadOnly] public NativeArray<Gossip> G; public float T;
            void Execute(in Pid pid, in Actor a, ref MemoryCursor cur, ref DynamicBuffer<MemoryRec> mem)
            {
                float seen = cur.GossipSeenT;
                for (int i = 0; i < G.Length; i++)
                {
                    var g = G[i];
                    if (g.When <= cur.GossipSeenT || g.District != a.District || g.Teller == pid.Value) continue;
                    Memory.Write(ref mem, ref cur, g.Who, MemWhat.Gossip, g.Where, g.When, g.Strength * 0.5f);
                    seen = math.max(seen, g.When);
                }
                cur.GossipSeenT = seen;
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            float t = SystemAPI.GetSingleton<SimClock>().T;
            if (t < next) return;
            next = t + 1f;
            long t0 = Prof.Now;
            var g = SystemAPI.GetSingletonBuffer<Gossip>(true).ToNativeArray(Allocator.TempJob);
            if (g.Length > 0) new LearnJob { G = g, T = t }.ScheduleParallel();
            state.CompleteDependency();
            g.Dispose();
            SystemAPI.GetSingletonRW<Profile>().ValueRW.DataMs += Prof.Ms(t0);
        }
    }

    public static class Memory
    {
        /// Update the record (who, what) or overwrite the ring's oldest slot.
        public static void Write(ref DynamicBuffer<MemoryRec> mem, ref MemoryCursor cur, int who, MemWhat what, float3 where, float when, float strength)
        {
            for (int i = 0; i < mem.Length; i++)
            {
                var r = mem[i];
                if (r.Who != who || r.What != what) continue;
                if (when >= r.When) { r.Where = where; r.When = when; r.Strength = math.max(strength, r.Strength * 0.5f); mem[i] = r; }
                return;
            }
            var rec = new MemoryRec { Who = who, What = what, Where = where, When = when, Strength = strength };
            if (mem.Length < 8) { mem.Add(rec); return; }
            mem[cur.Next] = rec; cur.Next = (byte)((cur.Next + 1) % 8);
        }

        public static float Known(in DynamicBuffer<MemoryRec> mem, int who, float t, float tau)
        {
            float k = 0;
            for (int i = 0; i < mem.Length; i++)
            {
                var r = mem[i];
                if (r.Who != who || r.What == MemWhat.None) continue;
                k = math.max(k, r.Strength * math.exp(-(t - r.When) / tau));
            }
            return k;
        }
    }

    // ------------------------------------------------------------------------------------------------ perception (promoted, due this frame)
    public struct Witness { public int Offender; public int Witness_; public byte Cop; public float3 Pos; public float CrimeT; public byte What; }

    /// Event-driven ticks (DECISIONS 15): a hash of every fact an idle brain's enter conditions read, quantized. Seen entries
    /// count only when salient (crime, wanted, hostile, siren, known), order-independent, with 5 m distance bands. World facts
    /// (gossip, dispatch, heat, case areas) come in as one world hash.
    public static class WakeSig
    {
        public static uint Mix(uint h, uint v) { h ^= v * 0x9E3779B1u; return (h << 13 | h >> 19) * 5 + 0xE6546B64u; }
        public static uint Q(float v, float step) => (uint)(int)math.floor(v / step);
        public static uint Seen(in Perceived p)
        {
            if (p.Crime <= 0 && p.Wanted <= 0 && p.Hostile == 0 && p.Siren == 0 && p.Known < 0.05f) return 0;
            uint x = Mix(Mix(Mix((uint)p.Pid, p.Los), Q(p.Dist, 5)), Q(p.Known, 0.1f));
            return Mix(Mix(x, (uint)(p.Crime > 0 ? 1 : 0) | (uint)p.Hostile << 1 | (uint)p.Siren << 2), Q(p.Wanted, 1));
        }
        public static uint World(DynamicBuffer<Gossip> gossip, DynamicBuffer<DispatchCall> dispatch, NativeArray<HeatRec> heat, DynamicBuffer<AreaCell> areas)
        {
            uint h = 1; float g = -1e9f, d = -1e9f;
            for (int i = 0; i < gossip.Length; i++) g = math.max(g, gossip[i].When);
            for (int i = 0; i < dispatch.Length; i++) d = math.max(d, dispatch[i].T);
            h = Mix(Mix(h, math.asuint(g)), math.asuint(d));
            for (int i = 0; i < heat.Length; i++) h = Mix(Mix(h, (uint)heat[i].Offender), Q(heat[i].Stars, 1));
            for (int i = 0; i < areas.Length; i++) h = Mix(Mix(h, (uint)areas[i].Id), Q(areas[i].P, 0.05f));
            return h;
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]

    [UpdateInGroup(typeof(LifeGroup))]
    [UpdateAfter(typeof(PromotionSystem))]
    public partial struct PerceptionSystem : ISystem
    {
        NativeQueue<Witness> witnesses; NativeQueue<int> rays, hits;
        // Line-of-sight cache, shared by both ends of a pair (keyed by the two pids): A is the lower pid's eye, B the higher's.
        public struct Los { public float3 A, B; public float T; public byte Seen; }
        public struct LosWrite { public ulong Key; public Los V; }
        NativeParallelHashMap<ulong, Los> los; NativeQueue<LosWrite> losWrites;
        const int LosCap = 1 << 15;
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<PhysicsWorldSingleton>(); state.RequireForUpdate<SpatialGrid>();
            witnesses = new NativeQueue<Witness>(Allocator.Persistent); rays = new NativeQueue<int>(Allocator.Persistent);
            hits = new NativeQueue<int>(Allocator.Persistent);
            los = new NativeParallelHashMap<ulong, Los>(LosCap, Allocator.Persistent); losWrites = new NativeQueue<LosWrite>(Allocator.Persistent);
        }
        public void OnDestroy(ref SystemState state) { witnesses.Dispose(); rays.Dispose(); hits.Dispose(); los.Dispose(); losWrites.Dispose(); }

        [BurstCompile(CompileSynchronously = true)]
        struct LosApplyJob : IJob
        {
            public NativeParallelHashMap<ulong, Los> Map; public NativeQueue<LosWrite> Q;
            public void Execute()
            {
                if (Map.Count() > LosCap / 2) Map.Clear();   // entries live < 1 s: dropping them all is a cheap prune
                while (Q.TryDequeue(out var w)) Map[w.Key] = w.V;
            }
        }

        public const uint BuildingLayer = Layers.Static;

        [BurstCompile(CompileSynchronously = true)]
        [WithAll(typeof(Promoted))]
        partial struct PerceiveJob : IJobEntity
        {
            [ReadOnly] public NativeParallelMultiHashMap<int, GridItem> Map; public float Cell;
            [ReadOnly] public CollisionWorld World;
            [ReadOnly] public NativeArray<HeatRec> Heat; [ReadOnly] public NativeArray<Evidence> Ev;
            public float T, Range, CosHalfFov, CrimeWindow, MemTau, EvTau; public uint Frame; public byte Buckets;
            public NativeQueue<Witness>.ParallelWriter Witnesses; public NativeQueue<int>.ParallelWriter Rays, Hits;
            [ReadOnly] public NativeParallelHashMap<ulong, Los> Cache; public NativeQueue<LosWrite>.ParallelWriter CacheW;
            public float CacheS, TolSq;
            [ReadOnly] public ComponentLookup<Autopilot> Auto; public uint WorldSig; public byte Gate;

            void Execute(Entity self, in Pid pid, in Actor me, in LocalTransform tr, in BrainSlot slot, in InCar inCar,
                ref DynamicBuffer<Perceived> seen, ref DynamicBuffer<MemoryRec> mem, ref MemoryCursor cur, ref Heard heard, ref DriveFacts drive,
                in Health hp, in SlotFact sf, ref Wake wake)
            {
                if (slot.Bucket != Frame % Buckets) return;
                seen.Clear();
                float3 p = tr.Position; float3 fwd = math.mul(tr.Rotation, new float3(0, 0, 1));
                bool driving = inCar.Car != Entity.Null;
                float range = driving ? Range * 1.4f : Range;
                int r = (int)math.ceil(range / Cell);
                int cx = (int)math.floor(p.x / Cell), cz = (int)math.floor(p.z / Cell);
                var cand = new FixedList4096Bytes<GridItem>();
                var cdist = new FixedList512Bytes<float>();
                byte siren = 0, blocked = 0; float sirenDist = 1e9f;
                for (int x = cx - r; x <= cx + r; x++)
                    for (int z = cz - r; z <= cz + r; z++)
                    {
                        if (!Map.TryGetFirstValue(GridSystem.Key(x, z), out var it, out var iter)) continue;
                        do
                        {
                            if (it.E == self || it.E == inCar.Car || (it.Car != Entity.Null && it.Car == inCar.Car)) continue;
                            float d = math.distance(it.Pos, p);
                            if (d > range) continue;
                            if (driving)
                            {
                                if (it.Kind == ActorKind.Car && it.Siren != 0 && d < 35) { siren = 1; sirenDist = math.min(sirenDist, d); }
                                var dir = (it.Pos - p) / math.max(d, 0.01f);
                                if (d < 10 && math.dot(dir, fwd) > 0.94f && it.Car == Entity.Null) blocked = 1;
                                if (d < 9 && math.dot(dir, fwd) > 0.97f && it.Kind == ActorKind.Car) blocked = 1;
                            }
                            else if (it.Kind == ActorKind.Car && d < 9 && math.length(it.Vel) > 5)
                            {
                                // a car coming at me: the pedestrian's "car" scare
                                var to = p - it.Pos; float ttc = math.dot(to, it.Vel) / math.lengthsq(it.Vel);
                                if (ttc > 0 && ttc < 1.5f && math.length(it.Pos + it.Vel * ttc - p) < 2.5f) { heard.CarT = T; heard.CarPos = it.Pos; }
                            }
                            // keep the 24 nearest
                            if (cand.Length < 24) { cand.Add(it); cdist.Add(d); }
                            else
                            {
                                int far = 0; for (int k = 1; k < cdist.Length; k++) if (cdist[k] > cdist[far]) far = k;
                                if (d < cdist[far]) { cand[far] = it; cdist[far] = d; }
                            }
                        } while (Map.TryGetNextValue(out it, ref iter));
                    }
                drive.Siren = siren; drive.Blocked = blocked; drive.SirenDist = sirenDist;

                int nRays = 0, nHits = 0; uint acc = 0;
                float3 eye = p + new float3(0, 1.6f, 0);
                for (int k = 0; k < cand.Length; k++)
                {
                    var it = cand[k]; float d = cdist[k];
                    var dir = (it.Pos - p) / math.max(d, 0.01f);
                    bool inFov = d < 6 || math.dot(dir, fwd) >= CosHalfFov || driving;
                    byte los = 0;
                    if (inFov)
                    {
                        bool lowMe = pid.Value < it.Pid;
                        ulong key = lowMe ? (ulong)(uint)pid.Value << 32 | (uint)it.Pid : (ulong)(uint)it.Pid << 32 | (uint)pid.Value;
                        float3 a = lowMe ? p : it.Pos, b = lowMe ? it.Pos : p;
                        if (CacheS > 0 && Cache.TryGetValue(key, out var c) && T - c.T <= CacheS
                            && math.distancesq(c.A, a) <= TolSq && math.distancesq(c.B, b) <= TolSq) { los = c.Seen; nHits++; }
                        else
                        {
                            nRays++;
                            var ray = new RaycastInput
                            {
                                Start = eye, End = it.Pos + new float3(0, 1.6f, 0),
                                Filter = new CollisionFilter { BelongsTo = ~0u, CollidesWith = BuildingLayer },
                            };
                            los = World.CastRay(ray) ? (byte)0 : (byte)1;
                            if (CacheS > 0) CacheW.Enqueue(new LosWrite { Key = key, V = new Los { A = a, B = b, T = T, Seen = los } });
                        }
                    }
                    var pe = new Perceived { E = it.E, Pid = it.Pid, Kind = it.Kind, Dist = d, Los = los, Speed = math.length(it.Vel),
                        Cop = (byte)(it.Faction == 1 ? 1 : 0), Siren = it.Siren };
                    bool crimeNow = T - it.CrimeT <= CrimeWindow;
                    if (los != 0 && crimeNow)
                    {
                        pe.Crime = 1;
                        Memory.Write(ref mem, ref cur, it.Pid, MemWhat.Crime, it.Pos, T, 1f);
                        Witnesses.Enqueue(new Witness { Offender = it.Pid, Witness_ = pid.Value, Cop = (byte)(me.Faction == 1 ? 1 : 0), Pos = it.Pos, CrimeT = it.CrimeT });
                    }
                    for (int h = 0; h < Heat.Length; h++) if (Heat[h].Offender == it.Pid) { pe.Wanted = Heat[h].Stars; break; }
                    if (los != 0 && pe.Wanted > 0 && me.Faction == 1)
                    {
                        Memory.Write(ref mem, ref cur, it.Pid, MemWhat.Sighting, it.Pos, T, 1f);
                        Witnesses.Enqueue(new Witness { Offender = it.Pid, Witness_ = pid.Value, Cop = 1, Pos = it.Pos, CrimeT = -1, What = 1 });
                    }
                    pe.Known = Memory.Known(mem, it.Pid, T, MemTau);
                    if (me.Kind == ActorKind.Detective)
                    {
                        float w = 0;
                        for (int q = 0; q < Ev.Length; q++) if (Ev[q].Suspect == it.Pid) w += Ev[q].Wid * math.exp(-(T - Ev[q].T) / EvTau);
                        pe.Known = math.max(pe.Known, math.min(1f, w * 0.25f));
                    }
                    pe.Hostile = (byte)((me.Kind == ActorKind.Gang && it.Faction == 3) || (me.Faction == 1 && pe.Wanted > 0) ? 1 : 0);
                    seen.Add(pe);
                    acc += WakeSig.Seen(pe);
                }
                Rays.Enqueue(nRays); Hits.Enqueue(nHits);
                if (Gate == 0) return;
                uint sig = WakeSig.Mix(WorldSig, math.asuint(heard.T)); sig = WakeSig.Mix(sig, math.asuint(heard.CarT));
                sig = WakeSig.Mix(sig, WakeSig.Q(hp.Hp, 10)); sig = WakeSig.Mix(sig, (uint)inCar.Car.Index); sig = WakeSig.Mix(sig, (uint)inCar.Owned.Index);
                sig = WakeSig.Mix(sig, drive.Siren | (uint)drive.Blocked << 1); sig = WakeSig.Mix(sig, (uint)sf.TargetPid); sig = WakeSig.Mix(sig, sf.MyTurn);
                sig = WakeSig.Mix(sig, acc);
                float newest = -1e9f; for (int i = 0; i < mem.Length; i++) newest = math.max(newest, mem[i].When);
                sig = WakeSig.Mix(sig, math.asuint(newest));
                if (Auto.HasComponent(self)) { var ap = Auto[self]; sig = WakeSig.Mix(WakeSig.Mix(WakeSig.Mix(sig, ap.On), WakeSig.Q(ap.Dest.x, 1)), WakeSig.Q(ap.Dest.z, 1)); }
                if (sig != wake.Sig) wake.Due = 1;
                wake.Sig = sig;
            }
        }

        [BurstCompile(CompileSynchronously = true)]
        struct HeatJob : IJob
        {
            public NativeQueue<Witness> Q; public DynamicBuffer<HeatRec> Heat; public DynamicBuffer<Evidence> Ev;
            public float T, Dt;
            public void Execute()
            {
                while (Q.TryDequeue(out var w))
                {
                    int h = -1;
                    for (int i = 0; i < Heat.Length; i++) if (Heat[i].Offender == w.Offender) { h = i; break; }
                    if (h < 0) { Heat.Add(new HeatRec { Offender = w.Offender, CopSeenT = -1e9f, LastCrimeT = -1e9f }); h = Heat.Length - 1; }
                    var r = Heat[h];
                    if (w.What == 0 && w.CrimeT > r.LastCrimeT) { r.Heat += 2; r.LastCrimeT = w.CrimeT; Ev.Add(new Evidence { Suspect = w.Offender, Pos = w.Pos, T = T, W = 1, Wid = 1, Kind = 0 }); }
                    if (w.Cop != 0) { r.CopSeenT = T; r.LastKnown = w.Pos; }
                    if (w.What == 1 && (Ev.Length == 0 || T - Ev[Ev.Length - 1].T > 1f)) Ev.Add(new Evidence { Suspect = w.Offender, Pos = w.Pos, T = T, W = 0.5f, Wid = 0.5f, Kind = 1 });
                    r.LastKnown = w.Pos;
                    Heat[h] = r;
                }
                for (int i = 0; i < Heat.Length; i++)
                {
                    var r = Heat[i];
                    if (T - r.CopSeenT > HeatTune.CoolS && T - r.LastCrimeT > HeatTune.CoolS) r.Heat = math.max(0, r.Heat - HeatTune.DecayPerS * Dt);
                    r.Stars = r.Heat >= 20 ? 5 : r.Heat >= 12 ? 4 : r.Heat >= 7 ? 3 : r.Heat >= 4 ? 2 : r.Heat >= 1 ? 1 : 0;
                    Heat[i] = r;
                }
                while (Ev.Length > 256) Ev.RemoveAt(0);
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            long t0 = Prof.Now;
            var cfg = SystemAPI.GetSingleton<LifeConfig>();
            var clock = SystemAPI.GetSingleton<SimClock>();
            var grid = SystemAPI.GetSingleton<SpatialGrid>();
            var pw = SystemAPI.GetSingleton<PhysicsWorldSingleton>();
            var heat = SystemAPI.GetSingletonBuffer<HeatRec>(true).ToNativeArray(Allocator.TempJob);
            var ev = SystemAPI.GetSingletonBuffer<Evidence>(true).ToNativeArray(Allocator.TempJob);
            new PerceiveJob
            {
                Map = grid.Map, Cell = grid.Cell, World = pw.CollisionWorld, Heat = heat, Ev = ev, T = clock.T, Range = cfg.PerceiveRange,
                CosHalfFov = math.cos(math.radians(cfg.Fov * 0.5f)), CrimeWindow = cfg.CrimeWindow, MemTau = cfg.MemTau, EvTau = cfg.EvidenceTau,
                Frame = clock.Frame, Buckets = cfg.Buckets, Witnesses = witnesses.AsParallelWriter(), Rays = rays.AsParallelWriter(),
                Hits = hits.AsParallelWriter(), Cache = los, CacheW = losWrites.AsParallelWriter(), CacheS = cfg.LosCacheS, TolSq = cfg.LosTol * cfg.LosTol,
                Auto = SystemAPI.GetComponentLookup<Autopilot>(true), Gate = (byte)(cfg.WakeMaxSleep > 0 ? 1 : 0),
                WorldSig = cfg.WakeMaxSleep > 0 ? WakeSig.World(SystemAPI.GetSingletonBuffer<Gossip>(true), SystemAPI.GetSingletonBuffer<DispatchCall>(true), heat, SystemAPI.GetSingletonBuffer<AreaCell>(true)) : 0,
            }.ScheduleParallel();
            state.CompleteDependency();
            heat.Dispose(); ev.Dispose();
            if (cfg.LosCacheS > 0) new LosApplyJob { Map = los, Q = losWrites }.Run();
            long n = 0; while (rays.TryDequeue(out int k)) n += k;
            long nh = 0; while (hits.TryDequeue(out int k)) nh += k;
            ref var prof = ref SystemAPI.GetSingletonRW<Profile>().ValueRW;
            prof.Raycasts += n; prof.LosHits += nh;
            prof.PerceptionMs += Prof.Ms(t0);
            long t1 = Prof.Now;
            new HeatJob { Q = witnesses, Heat = SystemAPI.GetSingletonBuffer<HeatRec>(), Ev = SystemAPI.GetSingletonBuffer<Evidence>(), T = clock.T, Dt = clock.Dt }.Run();
            SystemAPI.GetSingletonRW<Profile>().ValueRW.DataMs += Prof.Ms(t1);
        }
    }

    public static class HeatTune { public const float CoolS = 20, DecayPerS = 0.25f; }

    // ------------------------------------------------------------------------------------------------ case file -> search areas (2 Hz)
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LifeGroup))]
    [UpdateAfter(typeof(PerceptionSystem))]
    public partial struct CaseAreaSystem : ISystem
    {
        float next;
        public void OnCreate(ref SystemState state) => state.RequireForUpdate<AreaCell>();

        [BurstCompile(CompileSynchronously = true)]
        struct AreaJob : IJob
        {
            [ReadOnly] public NativeArray<Evidence> Ev; public DynamicBuffer<AreaCell> Out; public float T, Tau; public int N;
            public void Execute()
            {
                Out.Clear();
                const float cell = 30f; int side = (int)math.ceil(Town.Extent / cell) + 1;
                var acc = new NativeHashMap<int, float>(64, Allocator.Temp);
                for (int i = 0; i < Ev.Length; i++)
                {
                    float w = Ev[i].W * math.exp(-(T - Ev[i].T) / Tau);
                    if (w < 0.01f) continue;
                    int cx = (int)math.floor((Ev[i].Pos.x - Town.Min) / cell), cz = (int)math.floor((Ev[i].Pos.z - Town.Min) / cell);
                    int id = cx * side + cz;
                    acc.TryGetValue(id, out float a); acc[id] = a + w;
                }
                float total = 0;
                foreach (var kv in acc) total += kv.Value;
                foreach (var kv in acc)
                {
                    int cx = kv.Key / side, cz = kv.Key % side;
                    var c = new float3(cx * cell + Town.Min + cell * 0.5f, 0, cz * cell + Town.Min + cell * 0.5f);
                    if (Town.InBuilding(c, N, 1f)) c = Town.SnapStreet(c, N, out _, out _);
                    Out.Add(new AreaCell { Id = 900000 + kv.Key, Center = c, P = kv.Value / math.max(total, 1e-3f) });
                }
                // ids ascending (the brain list rule)
                for (int i = 1; i < Out.Length; i++) for (int j = i; j > 0 && Out[j].Id < Out[j - 1].Id; j--) { var s = Out[j]; Out[j] = Out[j - 1]; Out[j - 1] = s; }
                while (Out.Length > 32) Out.RemoveAt(Out.Length - 1);
                acc.Dispose();
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            var clock = SystemAPI.GetSingleton<SimClock>();
            if (clock.T < next) return;
            next = clock.T + 0.5f;
            long t0 = Prof.Now;
            var ev = SystemAPI.GetSingletonBuffer<Evidence>(true).ToNativeArray(Allocator.TempJob);
            new AreaJob { Ev = ev, Out = SystemAPI.GetSingletonBuffer<AreaCell>(), T = clock.T, Tau = SystemAPI.GetSingleton<LifeConfig>().EvidenceTau, N = Town.N }.Run();
            ev.Dispose();
            SystemAPI.GetSingletonRW<Profile>().ValueRW.DataMs += Prof.Ms(t0);
        }
    }

    // ------------------------------------------------------------------------------------------------ group slots (gang)
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LifeGroup))]
    [UpdateAfter(typeof(CaseAreaSystem))]
    public partial struct SlotSystem : ISystem
    {
        public void OnCreate(ref SystemState state) => state.RequireForUpdate<GroupRec>();

        [BurstCompile(CompileSynchronously = true)]
        partial struct SlotJob : IJobEntity
        {
            [ReadOnly] public NativeArray<GroupRec> Groups; [ReadOnly] public ComponentLookup<LocalTransform> Tr; public int Tokens;
            void Execute(in GroupMember m, ref SlotFact f)
            {
                f.Target = Entity.Null; f.TargetPid = 0; f.MyTurn = 0;
                for (int i = 0; i < Groups.Length; i++)
                {
                    var g = Groups[i];
                    if (g.Group != m.Group || g.Target == Entity.Null || !Tr.HasComponent(g.Target)) continue;
                    var c = Tr[g.Target].Position;
                    int k = ((m.Index - g.TurnBase) % g.Count + g.Count) % g.Count;   // rotating order: the first Tokens attack
                    bool turn = k < Tokens;
                    float ring = turn ? GroupTune.InnerR : GroupTune.OuterR;
                    int nRing = turn ? Tokens : math.max(1, g.Count - Tokens);
                    int idx = turn ? k : k - Tokens;
                    float ang = idx * 2 * math.PI / nRing + (turn ? 0 : math.PI / nRing) + m.Group;
                    f.Slot = c + new float3(math.sin(ang), 0, math.cos(ang)) * ring;
                    f.MyTurn = (byte)(turn ? 1 : 0); f.Target = g.Target; f.TargetPid = g.TargetPid;
                }
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            long t0 = Prof.Now;
            float t = SystemAPI.GetSingleton<SimClock>().T;
            var buf = SystemAPI.GetSingletonBuffer<GroupRec>();
            var posOf = SystemAPI.GetSingleton<SpatialGrid>().Pos;
            for (int i = 0; i < buf.Length; i++)
            {
                var g = buf[i];
                if (g.Target != Entity.Null && t - g.TurnT > GroupTune.TurnS) { g.TurnT = t; g.TurnBase += GroupTune.Tokens; buf[i] = g; }
                // give up: the target got away from every member (or is gone)
                if (g.Target != Entity.Null)
                {
                    bool near = false;
                    if (posOf.TryGetValue(g.Target, out var tp))
                        foreach (var (m, tr) in SystemAPI.Query<RefRO<GroupMember>, RefRO<LocalTransform>>())
                            if (m.ValueRO.Group == g.Group && math.distance(tr.ValueRO.Position, tp) < GroupTune.GiveUpM) { near = true; break; }
                    if (!near) { g.Target = Entity.Null; g.TargetPid = 0; buf[i] = g; }
                }
            }
            var arr = buf.ToNativeArray(Allocator.TempJob);
            new SlotJob { Groups = arr, Tr = SystemAPI.GetComponentLookup<LocalTransform>(true), Tokens = GroupTune.Tokens }.ScheduleParallel();
            state.CompleteDependency();
            arr.Dispose();
            SystemAPI.GetSingletonRW<Profile>().ValueRW.DataMs += Prof.Ms(t0);
        }
    }

    public static class GroupTune { public const int Tokens = 2; public const float InnerR = 1.2f, OuterR = 3.5f, TurnS = 3f, GiveUpM = 45f; }
}
