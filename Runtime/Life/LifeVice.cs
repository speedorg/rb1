using System.Collections.Generic;
using System.IO;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================================================
// Vice glue for the BS Brain ECS host (EcsBrainSpike, ViceLife namespace). Server only.
// Facts: Vice bodies (players, full pedestrians, Life NPCs, cars) get Life components (Pid, Actor, Vel, ...).
// Actions: MoveCmd -> the character controller (LifeMoveSystem), AttackCmd -> the Vice melee through a server CharInput
// (LifeAttackSystem), the Driver brain's Drive -> the promoted car's AutoPilot order (Promoter), melee hits -> crimes.
// =====================================================================================================================
namespace ViceLife
{
    public static class LifeKinds
    {
        // PedWalker.Look for Life NPCs (clients may tint by it); ambient pedestrians use 0..7
        public const byte LookCop = 20, LookDetective = 21, LookGang = 22;
    }

    /// Server: creates the Life world singletons and the town's NPCs, attaches Life data to Vice bodies, keeps the
    /// clock, velocities, health and districts current, and drops brains whose body is gone.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LifeGroup), OrderFirst = true)]
    [UpdateBefore(typeof(GridSystem))]
    public partial class LifeBootSystem : SystemBase
    {
        public static bool Active => ViceArgs.Life > 0;
        Entity m_Single;
        uint m_LastTick;
        bool m_Spawned;
        readonly Dictionary<Entity, Entity> m_DriverOf = new();   // car -> driver
        [AutoStaticsCleanup]
        public static Entity Cop, Detective;
        [AutoStaticsCleanup]
        public static readonly List<Entity> Gang = new();
        [AutoStaticsCleanup]
        public static int Drivers;

        protected override void OnCreate()
        {
            if (!Active) { Enabled = false; return; }
            RequireForUpdate<GameReady>(); RequireForUpdate<GamePrefabs>(); RequireForUpdate<MeleeConfig>();
        }

        protected override void OnDestroy()
        {
            if (m_Single == Entity.Null || !EntityManager.Exists(m_Single)) return;
            var g = EntityManager.GetComponentData<SpatialGrid>(m_Single); g.Map.Dispose(); g.Pos.Dispose();
            EntityManager.GetComponentData<IdMap>(m_Single).Map.Dispose();
            for (int s = 0; s < BrainHost.MaxSlots; s++) BrainHost.Agents[s] = null;
            MeleeHitSystem.Record = false; MeleeHitSystem.Recent.Clear();
        }

        void Init()
        {
            var em = EntityManager;
            var cfg = LifeConfig.Default; cfg.Budget = ViceArgs.Life;
            var s = em.CreateEntity();
            em.SetName(s, "LifeWorld");
            em.AddComponentData(s, new SimClock());
            em.AddComponentData(s, cfg);
            em.AddComponentData(s, new SpatialGrid
            {
                Map = new NativeParallelMultiHashMap<int, GridItem>(8192, Allocator.Persistent),
                Pos = new NativeParallelHashMap<Entity, float3>(8192, Allocator.Persistent), Cell = 10f,
            });
            em.AddComponentData(s, new IdMap { Map = new NativeParallelHashMap<int, Entity>(8192, Allocator.Persistent) });
            em.AddComponentData(s, new Profile());
            em.AddBuffer<NoiseEvent>(s); em.AddBuffer<Gossip>(s); em.AddBuffer<HeatRec>(s); em.AddBuffer<Evidence>(s);
            em.AddBuffer<AreaCell>(s); em.AddBuffer<DispatchCall>(s); em.AddBuffer<GroupRec>(s);
            m_Single = s;
            BrainHost.Load(Path.Combine(Application.streamingAssetsPath, "brains"));
            MeleeHitSystem.Record = true; MeleeHitSystem.Recent.Clear();
            Gang.Clear(); Cop = Detective = Entity.Null; Drivers = 0;
            LifeAttackSystem.Presses = LifeAttackSystem.Acks = LifeAttackSystem.Landed = 0;
            LifeOutSystem.Crimes = LifeOutSystem.DriveOrders = LifeOutSystem.DriveAcks = LifeOutSystem.GroupLanded = LifeOutSystem.PlayerLanded = 0;
        }

        protected override void OnUpdate()
        {
            if (m_Single == Entity.Null) Init();
            CompleteDependency();   // main-thread lookups below
            var em = EntityManager;
            var nt = SystemAPI.GetSingleton<NetworkTime>();
            if (!nt.ServerTick.IsValid) return;
            uint tick = nt.ServerTick.TickIndexForValidTick;
            var clock = em.GetComponentData<SimClock>(m_Single);
            uint dTicks = m_LastTick == 0 ? 1 : math.clamp(tick - m_LastTick, 1, 10);
            m_LastTick = tick;
            clock.Dt = dTicks / 60f; clock.T = tick / 60f; clock.Frame++;
            em.SetComponentData(m_Single, clock);
            var ids = em.GetComponentData<IdMap>(m_Single).Map;

            if (!m_Spawned) { m_Spawned = true; SpawnTownNpcs(tick); }
            Attach(ids);
            Drive(ids);
            Sync();

            // ids whose entity is gone (despawned rows, disconnected players): drop them every second
            if ((clock.Frame & 63) == 0)
            {
                using var keys = ids.GetKeyArray(Allocator.Temp);
                foreach (var k in keys) if (ids.TryGetValue(k, out var ent) && !em.Exists(ent)) ids.Remove(k);
            }

            // brains whose body is gone (pedestrian demoted to a row, car demoted): free the slot
            bool any = false;
            for (int s = 0; s < BrainHost.MaxSlots; s++) if (BrainHost.Agents[s] != null && !em.Exists(BrainHost.SlotEntity[s])) { any = true; break; }
            if (any)
            {
                HostCtx.Fill(ref CheckedStateRef, clock.T, em.GetComponentData<LifeConfig>(m_Single).MemTau);
                for (int s = 0; s < BrainHost.MaxSlots; s++)
                    if (BrainHost.Agents[s] != null && !em.Exists(BrainHost.SlotEntity[s])) BrainHost.Demote(s);
            }
        }

        // ------------------------------------------------------------------ bodies -> Life data
        [AutoStaticsCleanup]
        static ComponentTypeSet s_Human1 = new(new ComponentType[]
        {
            typeof(Pid), typeof(Actor), typeof(Vel), typeof(Health), typeof(CrimeFlag), typeof(Brainy), typeof(BrainSlot), typeof(Wake),
            typeof(Promoted), typeof(Perceived), typeof(Heard), typeof(MemoryRec), typeof(MemoryCursor), typeof(MoveCmd),
        });
        [AutoStaticsCleanup]
        static ComponentTypeSet s_Human2 = new(new ComponentType[]
        {
            typeof(AttackCmd), typeof(ActResult), typeof(Speech), typeof(LaneWalk), typeof(RoutePt), typeof(Route), typeof(InCar),
            typeof(DriveFacts), typeof(SlotFact), typeof(LifeSteer),
        });

        /// Life data on a body: a person (pedestrian, NPC, driver) with a brain type.
        public static void MakeHuman(EntityManager em, Entity e, int pid, ActorKind kind, BrainType brain, byte faction, NativeParallelHashMap<int, Entity> ids, bool pinned = false)
        {
            em.AddComponent(e, s_Human1); em.AddComponent(e, s_Human2);
            em.SetComponentData(e, new Pid { Value = pid });
            em.SetComponentData(e, new Actor { Kind = kind, Faction = faction, Armed = (byte)(kind == ActorKind.Cop || kind == ActorKind.Gang ? 1 : 0) });
            em.SetComponentData(e, new Health { Hp = 100, Max = 100 });
            em.SetComponentData(e, new CrimeFlag { LastT = -1e9f });
            em.SetComponentData(e, new Brainy { Brain = brain, Pinned = (byte)(pinned ? 1 : 0), InterestT = -1e9f });
            em.SetComponentData(e, new BrainSlot { Slot = -1 });
            em.SetComponentEnabled<Promoted>(e, false);
            em.SetComponentData(e, new Heard { T = -1e9f, CarT = -1e9f });
            em.SetComponentData(e, new MemoryCursor { GossipSeenT = -1e9f });
            em.SetComponentData(e, new MoveCmd { Mode = MoveMode.Lane });
            em.SetComponentEnabled<LifeSteer>(e, false);
            ids[pid] = e;
        }

        void Attach(NativeParallelHashMap<int, Entity> ids)
        {
            var em = EntityManager;
            // players: a fresh world-local id per player entity (connection ids are reused after a reconnect)
            var players = SystemAPI.QueryBuilder().WithAll<PlayerTag, GhostOwner>().WithNone<Pid>().Build().ToEntityArray(Allocator.Temp);
            foreach (var e in players)
            {
                int pid = PedSystem.NextPid++;
                em.AddComponentData(e, new Pid { Value = pid });
                em.AddComponentData(e, new Actor { Kind = ActorKind.Player, Faction = 3 });
                em.AddComponentData(e, new Vel()); em.AddComponentData(e, new CrimeFlag { LastT = -1e9f });
                ids[pid] = e;
            }
            // full pedestrians (promoted from rows): witnesses with a Ped brain when in budget
            var peds = SystemAPI.QueryBuilder().WithAll<PedWalker>().WithNone<Pid>().Build().ToEntityArray(Allocator.Temp);
            foreach (var e in peds)
            {
                var w = em.GetComponentData<PedWalker>(e);
                int pid = w.Pid != 0 ? w.Pid : PedSystem.NextPid++;
                MakeHuman(em, e, pid, ActorKind.Ped, BrainType.Ped, 0, ids);
            }
            // cars (player and promoted traffic): seen by perception (scares, blocked)
            var cars = SystemAPI.QueryBuilder().WithAll<ViceCar>().WithNone<Pid>().Build().ToEntityArray(Allocator.Temp);
            foreach (var e in cars)
            {
                int pid = PedSystem.NextPid++;   // one id counter for everything (rows reuse indices)
                em.AddComponentData(e, new Pid { Value = pid });
                em.AddComponentData(e, new Actor { Kind = ActorKind.Car });
                em.AddComponentData(e, new Vel());
                ids[pid] = e;
            }
        }

        // ------------------------------------------------------------------ NPC drivers on promoted cars
        void Drive(NativeParallelHashMap<int, Entity> ids)
        {
            var em = EntityManager;
            // gone cars or cars a player took: the driver goes
            var drop = new List<Entity>();
            foreach (var kv in m_DriverOf) if (!em.Exists(kv.Key) || !em.HasComponent<AutoPilot>(kv.Key)) drop.Add(kv.Key);
            foreach (var car in drop)
            {
                var d = m_DriverOf[car]; m_DriverOf.Remove(car);
                if (em.Exists(d)) { ids.Remove(em.GetComponentData<Pid>(d).Value); em.DestroyEntity(d); }
            }
            var autos = SystemAPI.QueryBuilder().WithAll<AutoPilot, LocalTransform>().Build().ToEntityArray(Allocator.Temp);
            foreach (var car in autos)
            {
                if (m_DriverOf.ContainsKey(car)) continue;
                var d = em.CreateEntity();
                em.SetName(d, "LifeDriver");
                var xf = em.GetComponentData<LocalTransform>(car);
                em.AddComponentData(d, xf);
                MakeHuman(em, d, PedSystem.NextPid++, ActorKind.Driver, BrainType.Driver, 0, ids);
                em.AddComponentData(d, new DriverOf { Car = car, Row = em.GetComponentData<AutoPilot>(car).Row });
                em.SetComponentData(d, new InCar { Car = car, Owned = car });
                em.SetComponentData(d, new MoveCmd { Mode = MoveMode.Drive, Drive = DriveMode.Lanes });
                m_DriverOf[car] = d;
            }
            Drivers = m_DriverOf.Count;
        }

        // ------------------------------------------------------------------ per update: velocity, health, district, driver pose
        void Sync()
        {
            var xfs = SystemAPI.GetComponentLookup<LocalTransform>();
            var pv = SystemAPI.GetComponentLookup<PhysicsVelocity>(true);
            foreach (var (v, a, xf, e) in SystemAPI.Query<RefRW<Vel>, RefRW<Actor>, RefRO<LocalTransform>>().WithEntityAccess())
            {
                if (pv.HasComponent(e)) v.ValueRW.Value = pv[e].Linear;
                a.ValueRW.District = Town.District(xf.ValueRO.Position);
            }
            foreach (var (v, kb) in SystemAPI.Query<RefRW<Vel>, RefRO<KinematicCharacterBody>>()) v.ValueRW.Value = kb.ValueRO.RelativeVelocity;
            foreach (var (h, b) in SystemAPI.Query<RefRW<Health>, RefRO<MeleeBody>>()) h.ValueRW.Hp = b.ValueRO.Health;
            foreach (var (d, v, e) in SystemAPI.Query<RefRO<DriverOf>, RefRW<Vel>>().WithEntityAccess())
            {
                if (!xfs.HasComponent(d.ValueRO.Car)) continue;
                xfs[e] = xfs[d.ValueRO.Car];
                if (pv.HasComponent(d.ValueRO.Car)) v.ValueRW.Value = pv[d.ValueRO.Car].Linear;
            }
        }

        // ------------------------------------------------------------------ the town's NPCs: a beat cop, a detective, a gang of 5
        void SpawnTownNpcs(uint tick)
        {
            var em = EntityManager;
            var prefabs = SystemAPI.GetSingleton<GamePrefabs>();
            var ids = em.GetComponentData<IdMap>(m_Single).Map;
            // blocks: spawn block (2,3) has the players; the cop walks it, the gang hangs out one block east, the detective two south
            // the cop walks the spawn street (24 m down the pavement, toward the player), the gang hangs out on the next avenue east, the detective works from the block south
            Cop = Npc(em, prefabs.PedFull, ids, LabPropsSystem.Mini ? MiniCop : CopSpot, ActorKind.Cop, BrainType.Cop, 1, LifeKinds.LookCop, tick, false);
            Detective = Npc(em, prefabs.PedFull, ids, LabPropsSystem.Mini ? MiniDetective : DetectiveSpot, ActorKind.Detective, BrainType.Detective, 1, LifeKinds.LookDetective, tick, true);
            var members = new Entity[5];
            for (int i = 0; i < 5; i++)
            {
                members[i] = Npc(em, prefabs.PedFull, ids, (LabPropsSystem.Mini ? MiniGang : GangSpot) + new float3(0, 0, i * 1.6f), ActorKind.Gang, BrainType.Gang, 2, LifeKinds.LookGang, tick, false);
                Gang.Add(members[i]);
            }
            em.GetBuffer<GroupRec>(m_Single).Add(new GroupRec { Group = 1, Count = members.Length });
            for (int i = 0; i < members.Length; i++) em.AddComponentData(members[i], new GroupMember { Group = 1, Index = i });
        }

        public static readonly float3 CopSpot = new(10f, 0f, 6f), GangSpot = new(160f, 0f, 40f), DetectiveSpot = new(10f, 0f, -120f);
        // MiniCity: the same roles on the two blocks inside its crop (the east sidewalks of blocks (375, 375) and (375, 225))
        public static readonly float3 MiniCop = new(440f, 0f, 380f), MiniGang = new(440f, 0f, 262f), MiniDetective = new(440f, 0f, 320f);

        /// A Life NPC body on the nearest pedestrian ring spot to `at` (town NPCs, dispatched police).
        public static Entity Npc(EntityManager em, Entity prefab, NativeParallelHashMap<int, Entity> ids, float3 at, ActorKind kind, BrainType brain, byte faction, byte look, uint tick, bool pinned)
        {
            int block = Lanes.BlockOf(at);
            float s = Lanes.Project(block, at, Lanes.PedOffset, Lanes.PedCorner);
            Lanes.PedPose(block, s, out var p, out var f);
            var e = em.Instantiate(prefab);
            em.SetComponentData(e, LocalTransform.FromPositionRotation(p + new float3(0, 0.3f, 0), quaternion.LookRotationSafe(f, math.up())));
            int pid = PedSystem.NextPid++;
            em.SetComponentData(e, new PedWalker { Block = (ushort)block, Dir = 1, Look = look, S = s, Speed = 1.3f, Pid = pid });
            MakeHuman(em, e, pid, kind, brain, faction, ids, pinned);
            em.AddComponentData(e, new LifeNpc { Kind = kind });
            em.SetComponentEnabled<LifeSteer>(e, true);
            var c = em.GetComponentData<ThirdPersonCharacterComponent>(e); c.SprintMaxSpeed = 4.5f; em.SetComponentData(e, c);   // NPCs run like the player
            if (kind == ActorKind.Gang || kind == ActorKind.Cop)
                em.AddComponentData(e, new CharInput());   // server-only input: LifeAttackSystem presses attack, the Vice melee does the rest
            return e;
        }
    }

    /// Server: MoveCmd -> character MoveVector for Life-steered bodies (promoted brains, Life NPCs, panicking pedestrians).
    /// Unsteered pedestrians are walked by PedSystem. Acks finished moves through ActResult.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PedSystem))]
    [UpdateBefore(typeof(PredictedSimulationSystemGroup))]
    public partial class LifeMoveSystem : SystemBase
    {
        protected override void OnCreate() { if (!LifeBootSystem.Active) Enabled = false; RequireForUpdate<SimClock>(); }

        protected override void OnUpdate()
        {
            CompleteDependency();   // main-thread lookups (character jobs write ThirdPersonCharacterControl)
            var em = EntityManager;
            var clock = SystemAPI.GetSingleton<SimClock>();
            float dt = 1f / 60f, T = clock.T;
            var xfs = SystemAPI.GetComponentLookup<LocalTransform>(true);
            var npcs = SystemAPI.GetComponentLookup<LifeNpc>(true);
            var atk = SystemAPI.GetComponentLookup<AttackCmd>(true);
            var cmds = SystemAPI.GetComponentLookup<MoveCmd>(); var lws = SystemAPI.GetComponentLookup<LaneWalk>(); var routes = SystemAPI.GetComponentLookup<Route>();
            var ptsL = SystemAPI.GetBufferLookup<RoutePt>(); var resL = SystemAPI.GetBufferLookup<ActResult>(); var ctls = SystemAPI.GetComponentLookup<ThirdPersonCharacterControl>();
            var rcs = SystemAPI.GetComponentLookup<RagdollCharacter>(true); var heards = SystemAPI.GetComponentLookup<Heard>(true); var pids = SystemAPI.GetComponentLookup<Pid>(true);
            var walkers = SystemAPI.GetComponentLookup<PedWalker>(true);
            var ents = SystemAPI.QueryBuilder().WithAll<MoveCmd, LaneWalk, ThirdPersonCharacterControl, RagdollCharacter, PedWalker>().WithPresent<Promoted, LifeSteer>().Build().ToEntityArray(Allocator.Temp);
            foreach (var e in ents)
            {
                var cmdR = cmds.GetRefRW(e); var lw = lws.GetRefRW(e); var route = routes.GetRefRW(e); var pts = ptsL[e]; var res = resL[e];
                var ctl = ctls.GetRefRW(e); var xf = xfs.GetRefRO(e); var rc = rcs.GetRefRO(e); var heard = heards.GetRefRO(e); var pid = pids.GetRefRO(e); var walker = walkers.GetRefRO(e);
                ref var cmd = ref cmdR.ValueRW;
                ref var c = ref ctl.ValueRW;
                bool prom = em.IsComponentEnabled<Promoted>(e);
                bool npc = npcs.HasComponent(e);
                var h = heard.ValueRO;
                bool scared = !prom && T - h.T < 8 && h.Kind != (byte)NoiseKind.None && h.Kind != (byte)NoiseKind.Siren && math.distance(h.Pos, xf.ValueRO.Position) < 45;
                bool steer = prom || npc || scared;
                if (em.IsComponentEnabled<LifeSteer>(e) != steer)
                {
                    em.SetComponentEnabled<LifeSteer>(e, steer);
                    if (!steer) { c.Sprint = false; continue; }   // back to PedSystem (it re-projects onto the ring)
                    lw.ValueRW.Dir = 0;
                }
                if (!steer) continue;
                if (c.Knocked != 0 || rc.ValueRO.Knocked != 0) { c.MoveVector = 0; lw.ValueRW.Dir = 0; continue; }
                var mode = prom ? cmd.Mode : (scared ? MoveMode.Panic : MoveMode.Lane);
                float3 p = xf.ValueRO.Position;
                bool run = cmd.Run != 0 && prom;
                float3 want = p; bool moving = true;
                var a = atk.HasComponent(e) ? atk[e] : default;
                if (a.Inv != 0 && xfs.HasComponent(a.Target))
                {
                    // attacking: close to striking distance (the melee lunge covers the rest)
                    var tp = xfs[a.Target].Position;
                    if (math.distance(tp.xz, p.xz) > 1.3f) { want = tp; run = true; } else moving = false;
                }
                else switch (mode)
                {
                    case MoveMode.Lane:
                    case MoveMode.Panic:
                    {
                        ref var l = ref lw.ValueRW;
                        if (l.Dir == 0)
                        {
                            l.Block = Lanes.BlockOf(p); l.S = Lanes.Project(l.Block, p, Lanes.PedOffset, Lanes.PedCorner);
                            l.Dir = walker.ValueRO.Dir != 0 ? walker.ValueRO.Dir : ((pid.ValueRO.Value & 1) == 0 ? 1 : -1);
                        }
                        float speed = run || mode == MoveMode.Panic ? 3f : walker.ValueRO.Speed > 0 ? walker.ValueRO.Speed : 1.3f;
                        if (mode == MoveMode.Panic)
                        {
                            run = true;
                            Lanes.PedPose(l.Block, l.S + l.Dir * 3, out var ahead, out _);
                            if (math.distancesq(ahead, h.Pos) < math.distancesq(p, h.Pos)) l.Dir = -l.Dir;
                        }
                        Lanes.PedPose(l.Block, l.S, out var onLane, out _);
                        if (math.distance(onLane.xz, p.xz) < 2.5f) l.S += l.Dir * speed * dt;
                        Lanes.PedPose(l.Block, l.S + l.Dir * 1.5f, out want, out _);
                        break;
                    }
                    case MoveMode.Point:
                    case MoveMode.Enter:
                    {
                        float3 goal = cmd.Point;
                        if (cmd.Target != Entity.Null) { if (!xfs.HasComponent(cmd.Target)) { Finish(ref cmd, res, false); moving = false; break; } goal = xfs[cmd.Target].Position; }
                        float stop = math.max(cmd.Stop, 0.3f);
                        if (math.distance(goal.xz, p.xz) <= stop) { Finish(ref cmd, res, mode == MoveMode.Point); moving = false; break; }
                        ref var r = ref route.ValueRW;
                        if (r.Valid == 0 || math.distance(r.Goal.xz, goal.xz) > 2f) { Town.Plan(p, goal, Town.N, ref pts); r.Goal = goal; r.Index = 0; r.Valid = 1; }
                        want = Follow(p, ref r, pts, goal);
                        break;
                    }
                    case MoveMode.Flee:
                    {
                        float3 threat = cmd.Point;
                        if (cmd.Target != Entity.Null && xfs.HasComponent(cmd.Target)) threat = xfs[cmd.Target].Position;
                        cmd.Point = threat; run = true;
                        if (math.distance(threat.xz, p.xz) >= cmd.Dist) { Finish(ref cmd, res, true); moving = false; break; }
                        ref var r = ref route.ValueRW;
                        if (r.Valid == 0 || r.Index >= pts.Length || math.distance(p.xz, r.Goal.xz) < 3f)
                        {
                            var goal = Town.FleePoint(p, threat, cmd.Dist + 12f, Town.N);
                            Town.Plan(p, goal, Town.N, ref pts); r.Goal = goal; r.Index = 0; r.Valid = 1;
                        }
                        want = Follow(p, ref r, pts, r.Goal);
                        break;
                    }
                    default: moving = false; break;   // Stop, Drive (no car body), unknown
                }
                var d = want - p; d.y = 0; float len = math.length(d);
                c.MoveVector = moving && len > 0.05f ? d / len * math.saturate(len) : 0;
                c.Sprint = run;
                c.Jump = false;
            }
        }

        static float3 Follow(float3 p, ref Route route, DynamicBuffer<RoutePt> pts, float3 goal)
        {
            while (route.Index < pts.Length - 1 && math.distance(p.xz, pts[route.Index].P.xz) < 1.5f) route.Index++;
            return route.Index < pts.Length ? pts[route.Index].P : goal;
        }

        static void Finish(ref MoveCmd cmd, DynamicBuffer<ActResult> res, bool ok)
        {
            if (cmd.Inv != 0) res.Add(new ActResult { Inv = cmd.Inv, Ok = (byte)(ok ? 1 : 0) });
            cmd.Inv = 0; cmd.Mode = MoveMode.Stop;
        }
    }

    /// Server, every predicted tick before the melee: a Life NPC's AttackCmd presses the Vice melee attack (one-tick
    /// input event) once it is close and free; acks when the move is over (ok = it connected).
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup))]
    [UpdateAfter(typeof(PlayerControlSystem))]
    [UpdateBefore(typeof(MeleeControlSystem))]
    public partial class LifeAttackSystem : SystemBase
    {
        [AutoStaticsCleanup]
        public static int Presses, Acks, Landed;
        protected override void OnCreate() { if (!LifeBootSystem.Active) Enabled = false; RequireForUpdate<SimClock>(); }

        protected override void OnUpdate()
        {
            var nt = SystemAPI.GetSingleton<NetworkTime>();
            if (!nt.ServerTick.IsValid) return;
            uint tick = nt.ServerTick.TickIndexForValidTick;
            CompleteDependency();
            var xfs = SystemAPI.GetComponentLookup<LocalTransform>();
            var slots = SystemAPI.GetComponentLookup<SlotFact>(true);
            var members = SystemAPI.GetComponentLookup<GroupMember>(true);
            foreach (var (cmdR, inp, act, res, ctl, e) in SystemAPI.Query<RefRW<AttackCmd>, RefRW<CharInput>, RefRO<MeleeActor>, DynamicBuffer<ActResult>, RefRO<ThirdPersonCharacterControl>>().WithEntityAccess())
            {
                ref var cmd = ref cmdR.ValueRW;
                var ci = new CharInput { Sprint = (byte)(ctl.ValueRO.Sprint ? 1 : 0) };
                if (cmd.Inv != 0)
                {
                    bool ok = xfs.HasComponent(cmd.Target);
                    float3 me = xfs[e].Position, tp = ok ? xfs[cmd.Target].Position : me;
                    float dist = math.distance(me.xz, tp.xz);
                    if (cmd.Pressed == 0)
                    {
                        bool turnGone = members.HasComponent(e) && slots.HasComponent(e) && slots[e].MyTurn == 0;
                        if (!ok || dist > 3.5f || turnGone || ctl.ValueRO.Knocked != 0) Ack(ref cmd, res, false);
                        else if (act.ValueRO.Move == 0 && dist < 2.2f && (cmd.Windup -= 1f / 60f) <= 0f)
                        {
                            var to = tp - me; to.y = 0;
                            var x = xfs[e]; x.Rotation = quaternion.LookRotationSafe(math.normalizesafe(to, math.forward(x.Rotation)), math.up()); xfs[e] = x;
                            ci.Attack.Set();
                            cmd.Pressed = 1; cmd.PressTick = tick; Presses++;
                        }
                    }
                    else if ((tick - cmd.PressTick > 3 && act.ValueRO.Move == 0) || tick - cmd.PressTick > 120) Ack(ref cmd, res, cmd.Hit != 0);
                }
                inp.ValueRW = ci;
            }
        }

        static void Ack(ref AttackCmd cmd, DynamicBuffer<ActResult> res, bool ok)
        {
            res.Add(new ActResult { Inv = cmd.Inv, Ok = (byte)(ok ? 1 : 0) });
            Acks++; if (ok) Landed++;
            cmd = default;
        }
    }

    /// Server, after the brain ticks: Driver brain commands -> the car's AutoPilot order (Promoter drives it); acks
    /// finished drives. Melee hits -> crimes (non-police attacker), fight noise, attack acks. Heat -> players' stars.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LifeGroup), OrderLast = true)]
    public partial class LifeOutSystem : SystemBase
    {
        [AutoStaticsCleanup]
        public static int Crimes, DriveOrders, DriveAcks, GroupLanded, PlayerLanded;   // PlayerLanded: melee hits a player landed
        protected override void OnCreate() { if (!LifeBootSystem.Active) Enabled = false; RequireForUpdate<SimClock>(); }

        protected override void OnUpdate()
        {
            CompleteDependency();
            var em = EntityManager;
            var clock = SystemAPI.GetSingleton<SimClock>();
            var pv = SystemAPI.GetComponentLookup<PhysicsVelocity>(true);
            var xfs = SystemAPI.GetComponentLookup<LocalTransform>(true);
            var aps = SystemAPI.GetComponentLookup<AutoPilot>();

            // ---- drivers
            foreach (var (drv, cmdR, res, e) in SystemAPI.Query<RefRO<DriverOf>, RefRW<MoveCmd>, DynamicBuffer<ActResult>>().WithPresent<Promoted>().WithEntityAccess())
            {
                var car = drv.ValueRO.Car;
                if (!aps.HasComponent(car)) continue;
                ref var cmd = ref cmdR.ValueRW;
                var ap = aps[car];
                bool brain = SystemAPI.IsComponentEnabled<Promoted>(e) && cmd.Mode == MoveMode.Drive;
                byte order = brain ? (byte)cmd.Drive : (byte)0;
                float3 goal = cmd.Point;
                if (cmd.Target != Entity.Null && xfs.HasComponent(cmd.Target)) goal = xfs[cmd.Target].Position;
                if (order != ap.Order && order != 0) DriveOrders++;
                ap.Order = order; ap.Goal = goal; ap.Fast = cmd.Run;
                aps[car] = ap;
                if (!brain || cmd.Inv == 0) continue;
                float3 cp = xfs[car].Position; float speed = pv.HasComponent(car) ? math.length(pv[car].Linear) : 0;
                bool done = cmd.Drive switch
                {
                    DriveMode.Stop => speed < 0.3f,
                    DriveMode.PullOver => speed < 0.3f,
                    DriveMode.To => math.distance(cp.xz, goal.xz) < 12f && speed < 0.6f,
                    DriveMode.Flee => math.distance(cp.xz, goal.xz) > math.max(cmd.Dist, 60f),
                    _ => false,
                };
                if (done) { res.Add(new ActResult { Inv = cmd.Inv, Ok = 1 }); cmd.Inv = 0; cmd.Drive = DriveMode.Stop; DriveAcks++; }
            }

            // ---- melee hits -> crimes, noise, acks
            var rec = MeleeHitSystem.Recent;
            if (rec.Count > 0)
            {
                var noise = SystemAPI.GetSingletonBuffer<NoiseEvent>();
                foreach (var (att, vic, result) in rec)
                {
                    if (!em.Exists(att) || !em.HasComponent<LocalTransform>(att)) continue;
                    var ap = em.GetComponentData<LocalTransform>(att).Position;
                    bool police = em.HasComponent<Actor>(att) && em.GetComponentData<Actor>(att).Faction == 1;
                    bool landed = result == MeleeResult.Hit || result == MeleeResult.GuardBreak;
                    if (landed && em.HasComponent<GroupMember>(att)) GroupLanded++;
                    if (landed && em.HasComponent<PlayerTag>(att)) PlayerLanded++;
                    if (!police && em.HasComponent<CrimeFlag>(att)) { em.SetComponentData(att, new CrimeFlag { LastT = clock.T, What = 2 }); Crimes++; }
                    if (police && landed && em.Exists(vic)) GameLoopRules.PoliceHit(em, vic, SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick);   // GTA busted
                    int src = em.HasComponent<Pid>(att) ? em.GetComponentData<Pid>(att).Value : 0;
                    noise.Add(new NoiseEvent { Pos = ap, Radius = 18, T = clock.T, Kind = NoiseKind.Fight, SourcePid = src });
                    if (em.HasComponent<AttackCmd>(att))
                    {
                        var a = em.GetComponentData<AttackCmd>(att);
                        if (a.Inv != 0 && a.Target == vic && landed) { a.Hit = 1; em.SetComponentData(att, a); }
                    }
                    if (em.Exists(vic) && em.HasComponent<Brainy>(vic)) { var b = em.GetComponentData<Brainy>(vic); b.InterestT = clock.T; em.SetComponentData(vic, b); }
                }
                rec.Clear();
            }

            // ---- stars for the HUD
            var heat = SystemAPI.GetSingletonBuffer<HeatRec>(true);
            foreach (var (w, pid) in SystemAPI.Query<RefRW<Wanted>, RefRO<Pid>>())
            {
                byte s = 0;
                for (int i = 0; i < heat.Length; i++) if (heat[i].Offender == pid.ValueRO.Value) { s = (byte)math.clamp((int)heat[i].Stars, 0, 5); break; }
                if (w.ValueRO.Stars != s) w.ValueRW.Stars = s;
            }
        }

        /// A crime by `offender` right now (scenarios, console): crime flag and a noise of `kind` around it.
        public static void Commit(EntityManager em, Entity offender, NoiseKind kind, float radius)
        {
            using var q = em.CreateEntityQuery(typeof(SimClock));
            var single = q.GetSingletonEntity();
            float t = em.GetComponentData<SimClock>(single).T;
            em.SetComponentData(offender, new CrimeFlag { LastT = t, What = 1 });
            em.GetBuffer<NoiseEvent>(single).Add(new NoiseEvent { Pos = em.GetComponentData<LocalTransform>(offender).Position, Radius = radius, T = t, Kind = kind,
                SourcePid = em.GetComponentData<Pid>(offender).Value });
            Crimes++;
        }
    }
}
