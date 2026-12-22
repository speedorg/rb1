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

/// Builds the code-made ghost prefabs (identical in every world: the ghost type hash must match), the ragdoll pool,
/// part pool and singletons; spawns players when connections go in game.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(InitializationSystemGroup))]
public partial class GameSetupSystem : SystemBase
{
    double m_ConnectSince = -1;

    // on the west sidewalk of the town block north-east of the centre junction; cars parked on the slab beside it
    // MiniCity (LabPropsSystem.Mini): on the grass east of the town's edge avenue, cars on its shoulder (LabPropsSystem.MiniAt)
    public static float3 SpawnPos(int id) => LabPropsSystem.Mini ? LabPropsSystem.MiniAt + new float3(-3f, 0.45f, -20f + 3f * (id % 10))
        : new float3(10f, 0.45f, 20f + 3f * (id % 10));
    public static float3 CarSpawnPos(int id) => LabPropsSystem.Mini ? LabPropsSystem.MiniAt + new float3(-10f, Lanes.CarRide + 0.25f, -22f + 7f * (id % 5))
        : new float3(13.2f, Lanes.CarRide + 0.25f, 22f + 7f * (id % 5));

    /// Invisible walls around the 2 km city: the bots (and players) used to drive off the edge and fall forever.
    void CityWalls()
    {
        float h = ViceArgs.Lab > 0 ? ViceArgs.Lab : CityLayout.Half + 5f, t = 5f, y = 25f;
        float3 o = ViceArgs.Lab > 0 ? new float3(CityLayout.LabAt.x, 0, CityLayout.LabAt.y) : 0;
        var em = EntityManager;
        foreach (var (c0, ext) in new[] { (new float3(h, y, 0), new float3(t, y, h + t)), (new float3(-h, y, 0), new float3(t, y, h + t)),
                                         (new float3(0, y, h), new float3(h + t, y, t)), (new float3(0, y, -h), new float3(h + t, y, t)) })
        {
            var c = c0 + o;
            var e = RagdollFactory.CreateStaticBox(em, c, ext, quaternion.identity);
            em.AddComponentData(e, new LocalToWorld { Value = float4x4.Translate(c) });
        }
    }

    protected override void OnUpdate()
    {
        if (!SystemAPI.HasSingleton<GamePrefabs>()) { Setup(); CityWalls(); }
        var em = EntityManager;
        bool server = World.IsServer(), client = World.IsClient();

        if (server)
        {
            if (!SystemAPI.HasSingleton<GameReady>())
            {
                var stream = World.GetExistingSystemManaged<CityStreamingSystem>();
                bool cityMissing = !SystemAPI.TryGetSingletonBuffer<CellSceneEntry>(out _, true) && SystemAPI.Time.ElapsedTime > 20;
                if ((stream != null && stream.AllCollisionLoaded) || cityMissing)
                {
                    uint tick = SystemAPI.TryGetSingleton<NetworkTime>(out var nt0) && nt0.ServerTick.IsValid ? nt0.ServerTick.TickIndexForValidTick : 0;
                    em.CreateSingleton(new GameReady { Tick = tick });
                    if (cityMissing) Debug.LogWarning("[Vice] no city index loaded: run ViceSetup.BuildAll() (flat ground fallback)");
                    EventLog.Write(World, tick, Entity.Null, "server_ready", cityMissing ? "no city" : "collision loaded");
                    if (cityMissing) RagdollFactory.CreateStaticBox(em, new float3(0, -0.5f, 0), new float3(1000, 0.5f, 1000), quaternion.identity);
                }
                return;
            }
            // connections go in game once the city is loaded
            var nq = SystemAPI.QueryBuilder().WithAll<NetworkId>().WithNone<NetworkStreamInGame>().Build();
            if (!nq.IsEmpty) em.AddComponent<NetworkStreamInGame>(nq);
            SpawnPlayers();
        }
        else if (client)
        {
            // client: in game once the collision under the spawn point is streamed in (or after 10 s)
            var q = SystemAPI.QueryBuilder().WithAll<NetworkId>().WithNone<NetworkStreamInGame>().Build();
            if (!q.IsEmpty)
            {
                if (m_ConnectSince < 0) m_ConnectSince = SystemAPI.Time.ElapsedTime;
                bool ready = CityStreamingSystem.IsCollisionReady(World, SpawnPos(0)) || SystemAPI.Time.ElapsedTime - m_ConnectSince > 10;
                if (ready) em.AddComponent<NetworkStreamInGame>(q);
            }
        }
    }

    void SpawnPlayers()
    {
        var em = EntityManager;
        var prefabs = SystemAPI.GetSingleton<GamePrefabs>();
        uint tick = SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick;
        var ecb = new EntityCommandBuffer(Allocator.Temp);
        var pending = new NativeList<(int id, Entity conn)>(Allocator.Temp);
        foreach (var (id, conn) in SystemAPI.Query<RefRO<NetworkId>>().WithAll<NetworkStreamInGame>().WithNone<PlayerLink>().WithEntityAccess())
            pending.Add((id.ValueRO.Value, conn));
        foreach (var (nid, conn) in pending)
        {
            var p = em.Instantiate(prefabs.Player);
            em.SetComponentData(p, LocalTransform.FromPositionRotation(SpawnPos(nid), quaternion.RotateY(-math.PI / 2)));
            em.SetComponentData(p, new GhostOwner { NetworkId = nid });
            var c = em.Instantiate(prefabs.UseRccSedanForPlayerCars ? prefabs.RccSedan : prefabs.Car);
            em.SetComponentData(c, LocalTransform.FromPositionRotation(CarSpawnPos(nid), quaternion.identity));
            em.SetComponentData(c, new GhostOwner { NetworkId = nid });
            em.SetComponentData(c, new ViceCar { Kind = 0, Color = (byte)(nid % 4) });
            ecb.AppendToBuffer(conn, new LinkedEntityGroup { Value = p });
            ecb.AppendToBuffer(conn, new LinkedEntityGroup { Value = c });
            ecb.AddComponent(conn, new PlayerLink { Player = p, Car = c });
            EventLog.Write(World, tick, p, "spawn_player", "connection " + nid);
        }
        ecb.Playback(em);
    }

    void Setup()
    {
        var em = EntityManager;
        bool server = World.IsServer(), client = World.IsClient();
        var t = RagdollTuning.Default;
        t.PoolSize = client ? 16 : 0;     // rigs only where something is shown
        TuningStore.Load(ref t);
        RagdollFactory.SetupWorld(em, t, false);
        if (client) PartSpawnSystem.CreatePool(em, 6, 12f);
        em.CreateSingleton(new AntiTunnelConfig { Enabled = 1, MinTravel = 0.5f });
        var gt = GameTuning.Default;
        TuningStore.Load(ref gt);
        if (ViceArgs.Lab > 0) { gt.PedFullRadius = math.max(gt.PedFullRadius, ViceArgs.Lab * 1.5f); gt.PedRowRadius = gt.PedFullRadius + 20f; }   // lab: every ped can be shot
        em.CreateSingleton(gt);
        var vh = VehicleHandling.ArcadeSedan;
        TuningStore.Load(ref vh);
        var sv = em.CreateEntity();
        em.AddBuffer<StreamViewer>(sv);
        em.SetName(sv, "StreamViewers");

        em.CreateSingleton(new LaneGraphRef { Value = TrafficGraph.Blob });
        var melee = MeleeTable.Shared;
        em.CreateSingleton(new MeleeConfig { Blob = melee });
        // lag compensation for melee hits: short server history, none on clients
        if (server && ViceArgs.LagComp) em.CreateSingleton(new LagCompensationConfig { ServerHistorySize = 16, ClientHistorySize = 0 });

        var prefabs = new GamePrefabs
        {
            Player = MakePlayer(em, server),
            Car = MakeCar(em, vh, "Car"),
            RccSedan = MakeCar(em, VehicleHandling.RccSedan, "RccSedan"),
            TrafficRow = MakeRow<TrafficRow>(em, "TrafficRow"),
            PedRow = MakeRow<PedRow>(em, "PedRow"),
            PedFull = MakePed(em, server),
            Crate = MakeCrate(em),
            CashPickup = MakeCashPickup(em),
            WeaponPickup = AmmoRules.MakePrefab(em),
            Bike = MakeVehicle(em, VehicleRows.Bike, VehicleType.Bike, "Bike"),
            Boat = MakeVehicle(em, VehicleRows.Boat, VehicleType.Boat, "Boat"),
            Shop = ShopRules.MakePrefab(em),
        };
        em.CreateSingleton(prefabs);
#if UNITY_EDITOR || NETCODE_DEBUG // netcode's metrics types exist only there
        if (client)
        {
            var mon = em.CreateEntity(typeof(GhostMetricsMonitor), typeof(SnapshotMetrics), typeof(NetworkMetrics));
            em.AddBuffer<GhostMetrics>(mon);
        }
#endif
    }

    static Entity MakePlayer(EntityManager em, bool server)
    {
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.Identity);
        em.AddComponentData(e, new RagdollTrigger());
        RagdollFactory.AddCharacter(em, e, server ? RagdollAuthority.Server : RagdollAuthority.Remote, true);
        em.AddComponentData(e, new CharInput());
        em.AddBuffer<InputBufferData<CharInput>>(e);
        em.AddComponent<PlayerTag>(e);
        em.AddComponentData(e, new PlayerSeat());
        em.AddComponentData(e, new GhostOwner());
        em.AddComponent<GhostOwnerIsLocal>(e);                         // code-built prefabs must add it or AutoCommandTarget never fires
        em.AddComponentData(e, new AutoCommandTarget { Enabled = true }); // default is disabled
        AddMeleeBody(em, e);
        em.AddComponentData(e, new MeleeActor());
        em.AddBuffer<MeleeHitList>(e);
        em.AddComponentData(e, new Wanted());
        em.AddComponentData(e, new Cash());                            // game loop (GameLoop.cs): money, mission, busted
        em.AddComponentData(e, new MissionState());
        em.AddComponentData(e, new PackageState());                    // hidden packages collected (Packages.cs)
        em.AddComponentData(e, new SprayState());                      // spray garage stop timer and last result (Spray.cs, #23)
        em.AddComponentData(e, new PlayerFate());
        em.AddComponentData(e, new Dissonance.Integrations.NetcodeForEntities.VoiceRouting());   // voice rooms (proximity bucket, phone, radio)
        em.AddComponentData(e, new CommandDataInterpolationDelay());   // lag compensation needs the client's delay
        em.AddComponentData(e, new Gun());
        em.AddComponentData(e, new GunServer());
        em.AddComponentData(e, new GunFx());
        em.AddBuffer<AbilityTrace>(e);                                 // ability trace ring (not replicated; server and owner each keep their own)
        em.AddComponentData(e, new AbilityTraceHead());
        var cc = em.GetComponentData<ThirdPersonCharacterComponent>(e);
        cc.Agile = 1;
        if (ViceArgs.Lab > 0) { cc.GroundMaxSpeed = MoveSpeeds.LabWalk; cc.SprintMaxSpeed = MoveSpeeds.LabSprint; }            // the UCC run clip's root speed (5.54 m/s); sprint plays it faster
        // feel pass (Unreal CharacterMovement defaults): step up 0.45 m (MaxStepHeight 45 cm), walkable to ~50 deg (44.8 there,
        // 60 in KCC; city ramps and curbs), the step probe as wide as the capsule. Players only: peds skip the extra casts.
        cc.StepAndSlopeHandling.StepHandling = true; cc.StepAndSlopeHandling.MaxStepHeight = 0.45f;
        cc.StepAndSlopeHandling.CharacterWidthForStepGroundingCheck = 0.6f;
        cc.StepAndSlopeHandling.HasMaxDownwardSlopeChangeAngle = true; cc.StepAndSlopeHandling.MaxDownwardSlopeChangeAngle = 60f;   // run off a ledge top, not glued down it
        em.SetComponentData(e, cc);
        var kp = em.GetComponentData<KinematicCharacterProperties>(e);
        kp.MaxGroundedSlopeDotProduct = MathUtilities.AngleRadiansToDotRatio(math.radians(50f));
        em.SetComponentData(e, kp);
        GhostPrefabCreation.ConvertToGhostPrefab(em, e, new GhostPrefabCreation.Config
        {
            Name = "Player", Importance = 200, SupportedGhostModes = GhostModeMask.All,
            DefaultGhostMode = GhostMode.OwnerPredicted, OptimizationMode = GhostOptimizationMode.Dynamic,
        });
        return e;
    }

    static Entity MakeCar(EntityManager em, in VehicleHandling h, string name)
    {
        var e = VehicleFactory.CreateCar(em, VehicleBackend.Own, new float3(0, -100, 0), quaternion.identity, h);
        em.AddComponentData(e, new GhostOwner());
        em.AddComponent<GhostOwnerIsLocal>(e);
        em.AddComponentData(e, new AutoCommandTarget { Enabled = true });
        em.AddBuffer<InputBufferData<VehicleInput>>(e);
        em.AddComponentData(e, new ViceCar());
        em.AddComponentData(e, new DamageNet());
        em.AddComponentData(e, new CarRadioState());   // the car's radio station (#41), replicated
        GhostPrefabCreation.ConvertToGhostPrefab(em, e, new GhostPrefabCreation.Config
        {
            Name = name, Importance = 150, SupportedGhostModes = GhostModeMask.All,
            DefaultGhostMode = GhostMode.OwnerPredicted, OptimizationMode = GhostOptimizationMode.Dynamic,
        });
        return e;
    }

    /// Bike / boat ghost: the car's prefab recipe (owner-predicted, input buffer, ViceCar seat bookkeeping) with the type's
    /// row, its kind and its extra handling (BikeHandling / BoatHandling).
    static Entity MakeVehicle(EntityManager em, in VehicleHandling h, byte type, string name)
    {
        var e = VehicleFactory.CreateCar(em, type == VehicleType.Boat ? VehicleBackend.Boat : VehicleBackend.Own, new float3(0, -100, 0), quaternion.identity, h);
        em.AddComponentData(e, new GhostOwner());
        em.AddComponent<GhostOwnerIsLocal>(e);
        em.AddComponentData(e, new AutoCommandTarget { Enabled = true });
        em.AddBuffer<InputBufferData<VehicleInput>>(e);
        em.AddComponentData(e, new ViceCar { Kind = 1 });
        em.AddComponentData(e, new DamageNet());
        em.AddComponentData(e, new VehicleKind { Type = type });
        if (type == VehicleType.Bike) em.AddComponentData(e, BikeHandling.Default);
        if (type == VehicleType.Boat) em.AddComponentData(e, BoatHandling.Default);
        GhostPrefabCreation.ConvertToGhostPrefab(em, e, new GhostPrefabCreation.Config
        {
            Name = name, Importance = 150, SupportedGhostModes = GhostModeMask.All,
            DefaultGhostMode = GhostMode.OwnerPredicted, OptimizationMode = GhostOptimizationMode.Dynamic,
        });
        return e;
    }

    [NoAutoStaticsCleanup]
    static BlobAssetReference<Unity.Physics.Collider> s_CrateBox;
    /// Game loop: a cash pickup (walk or drive over it). Static interpolated ghost; the server destroys it when taken.
    static Entity MakeCashPickup(EntityManager em)
    {
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.Identity);
        em.AddComponentData(e, new CashPickup());
        GhostPrefabCreation.ConvertToGhostPrefab(em, e, new GhostPrefabCreation.Config
        {
            Name = "CashPickup", Importance = 20, SupportedGhostModes = GhostModeMask.Interpolated,
            DefaultGhostMode = GhostMode.Interpolated, OptimizationMode = GhostOptimizationMode.Static,
        });
        return e;
    }

    static Entity MakeCrate(EntityManager em)
    {
        if (!s_CrateBox.IsCreated)
            s_CrateBox = Unity.Physics.BoxCollider.Create(new BoxGeometry { Center = 0, Orientation = quaternion.identity, Size = CharAct.CrateHalf * 2f, BevelRadius = 0.02f },
                new CollisionFilter { BelongsTo = Layers.Dummy, CollidesWith = ~0u });
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.Identity);
        em.AddComponentData(e, new LocalToWorld { Value = float4x4.identity });
        em.AddComponentData(e, new PhysicsCollider { Value = s_CrateBox });
        em.AddComponentData(e, new PhysicsVelocity());
        em.AddComponentData(e, PhysicsMass.CreateKinematic(s_CrateBox.Value.MassProperties));
        em.AddSharedComponent(e, new PhysicsWorldIndex(0));
        em.AddComponent<PushCrate>(e);
        GhostPrefabCreation.ConvertToGhostPrefab(em, e, new GhostPrefabCreation.Config
        {
            Name = "Crate", Importance = 50, SupportedGhostModes = GhostModeMask.Interpolated,
            DefaultGhostMode = GhostMode.Interpolated, OptimizationMode = GhostOptimizationMode.Static,
        });
        return e;
    }

    static Entity MakeRow<T>(EntityManager em, string name) where T : unmanaged, IComponentData
    {
        var e = em.CreateEntity();
        em.AddComponentData(e, default(T));
        GhostPrefabCreation.ConvertToGhostPrefab(em, e, new GhostPrefabCreation.Config
        {
            Name = name, Importance = 10, SupportedGhostModes = GhostModeMask.Interpolated,
            DefaultGhostMode = GhostMode.Interpolated, OptimizationMode = GhostOptimizationMode.Static,
        });
        return e;
    }

    static void AddMeleeBody(EntityManager em, Entity e)
    {
        em.AddComponentData(e, MeleeTable.FreshBody(MeleeTable.Shared));
        em.AddComponentData(e, new MeleeNet());
        var h = em.AddBuffer<MeleeDefHist>(e);
        h.ResizeUninitialized(16);
        for (int i = 0; i < 16; i++) h[i] = default;
    }

    static Entity MakePed(EntityManager em, bool server)
    {
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.Identity);
        em.AddComponentData(e, new RagdollTrigger());
        RagdollFactory.AddCharacter(em, e, server ? RagdollAuthority.Server : RagdollAuthority.Remote, true);
        em.AddComponentData(e, new PedWalker());
        AddMeleeBody(em, e);
        em.AddComponentData(e, new MeleeActor());          // Life NPCs fight with the same melee (server CharInput); clients see the moves
        em.AddBuffer<MeleeHitList>(e);
        var c = em.GetComponentData<ThirdPersonCharacterComponent>(e);
        c.GroundMaxSpeed = 1.4f; c.SprintMaxSpeed = 3f;
        em.SetComponentData(e, c);
        GhostPrefabCreation.ConvertToGhostPrefab(em, e, new GhostPrefabCreation.Config
        {
            Name = "PedFull", Importance = 50, SupportedGhostModes = GhostModeMask.Interpolated,
            DefaultGhostMode = GhostMode.Interpolated, OptimizationMode = GhostOptimizationMode.Dynamic,
        });
        return e;
    }
}

/// Every world: the points the city streams around. Server: all players (or their cars). Client: the local player.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(InitializationSystemGroup))]
[UpdateBefore(typeof(CityStreamingSystem))]
public partial struct StreamViewerSystem : ISystem
{
    [AutoStaticsCleanup]
    public static float4 Extra;   // DeckBench split screen: the second view's position (w > 0 = on)

    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingletonBuffer<StreamViewer>(out var buf)) return;
        buf.Clear();
        bool server = state.WorldUnmanaged.IsServer();
        var cars = SystemAPI.GetComponentLookup<LocalTransform>(true);
        var vels = SystemAPI.GetComponentLookup<PhysicsVelocity>(true);
        foreach (var (xf, seat, e) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<PlayerSeat>>().WithAll<PlayerTag>().WithEntityAccess())
        {
            if (!server && !SystemAPI.IsComponentEnabled<GhostOwnerIsLocal>(e)) continue;
            float3 p = xf.ValueRO.Position, v = 0;
            var car = seat.ValueRO.Car;
            if (car != Entity.Null && cars.HasComponent(car)) { p = cars[car].Position; if (vels.HasComponent(car)) v = vels[car].Linear; }
            buf.Add(new StreamViewer { Pos = p, Vel = v, Importance = 1 });
        }
        if (Extra.w > 0) buf.Add(new StreamViewer { Pos = Extra.xyz, Importance = 1 });
        if (buf.Length == 0 && !server)
            buf.Add(new StreamViewer { Pos = GameSetupSystem.SpawnPos(0), Importance = 1 }); // before the player ghost arrives
    }
}

/// Server (slice 7, GTA "wasted"): a player killed by a gun lies dead for 4 s, then a fresh player ghost spawns at the
/// spawn point for the same connection (new entity: no ragdoll or stance state to undo); the corpse ghost goes.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
public partial class PlayerRespawnSystem : SystemBase
{
    public const uint DeadTicks = 240;
    [AutoStaticsCleanup]
    public static int Respawns;

    protected override void OnCreate() { RequireForUpdate<GamePrefabs>(); RequireForUpdate<NetworkTime>(); }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        uint tick = SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick;
        var dead = new NativeList<(Entity conn, Entity p, int nid, bool busted)>(Allocator.Temp);
        uint bustTicks = (uint)GameLoopData.Get.bustTicks;
        foreach (var (link, id, conn) in SystemAPI.Query<RefRO<PlayerLink>, RefRO<NetworkId>>().WithEntityAccess())
        {
            var p = link.ValueRO.Player;
            if (!em.Exists(p) || !em.HasComponent<MeleeBody>(p)) continue;
            var b = em.GetComponentData<MeleeBody>(p);
            bool busted = em.HasComponent<PlayerFate>(p) && em.GetComponentData<PlayerFate>(p).Kind == 2 && tick - em.GetComponentData<PlayerFate>(p).Tick > bustTicks;
            if ((b.Dead != 0 && tick - b.LastHitTick > DeadTicks) || busted) dead.Add((conn, p, id.ValueRO.Value, busted && b.Dead == 0));
        }
        if (dead.Length == 0) return;
        var prefabs = SystemAPI.GetSingleton<GamePrefabs>();
        foreach (var (conn, old, nid, busted) in dead)
        {
            if (em.HasComponent<PlayerSeat>(old))
            {
                var car = em.GetComponentData<PlayerSeat>(old).Car;
                if (car != Entity.Null && em.Exists(car) && em.HasComponent<ViceCar>(car)) { var vc = em.GetComponentData<ViceCar>(car); if (vc.Driver == old) vc.Driver = Entity.Null; if (vc.Passenger == old) vc.Passenger = Entity.Null; em.SetComponentData(car, vc); }
            }
            var p = em.Instantiate(prefabs.Player);
            // GTA: wasted -> the nearest hospital, busted -> the nearest police station, minus the fee (GameLoop.cs)
            var at = GameLoopRules.RespawnAt(em.GetComponentData<LocalTransform>(old).Position, busted, GameSetupSystem.SpawnPos(nid));
            em.SetComponentData(p, LocalTransform.FromPositionRotation(at, quaternion.RotateY(-math.PI / 2)));
            em.SetComponentData(p, new GhostOwner { NetworkId = nid });
            GameLoopRules.CarryOver(em, old, p, busted);
            var leg = em.GetBuffer<LinkedEntityGroup>(conn);
            for (int i = leg.Length - 1; i >= 0; i--) if (leg[i].Value == old) leg.RemoveAt(i);
            em.GetBuffer<LinkedEntityGroup>(conn).Add(new LinkedEntityGroup { Value = p });
            var link = em.GetComponentData<PlayerLink>(conn); link.Player = p; em.SetComponentData(conn, link);
            em.DestroyEntity(old);
            Respawns++;
            EventLog.Write(World, tick, p, "respawn_player", (busted ? "busted, connection " : "wasted, connection ") + nid);
        }
    }
}

/// Character ground speeds (m/s): city default (RagdollFactory.CreateCharacter) and the CharLab player (the UCC run clip's
/// root speed 5.54 m/s; sprint plays it faster). Sprint must cover >= 1.3x the walk (sprint beat #1, SprintTuningTests).
public static class MoveSpeeds
{
    public const float Walk = 5f, Sprint = 9f, LabWalk = 5.5f, LabSprint = 7.5f, SprintGain = 1.3f;
}
