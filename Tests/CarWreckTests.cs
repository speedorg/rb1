using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Transforms;

namespace Vice.Tests
{
    /// Ticket #15: server car health -> smoke -> fire -> one explosion (through the launcher blast) -> wreck -> cleanup.
    /// Runs the real CarWreckSystem (and GunServerSystem's blast) in a server world with a built physics world; damage
    /// enters through CarWreck.Damage, the call the bullet and blast paths make.
    public class CarWreckTests
    {
        [Test]
        public void HealthToFireToExplosion()
        {
            var row = GameLoopData.Get.carWreck;
            Assert.AreEqual(240, row.burnTicks, "4 s fuse at 60 Hz (gameloop.json carWreck.burnTicks)");
            using var world = new World("TestServer", WorldFlags.GameServer);
            var em = world.EntityManager;
            uint t0 = 1000;
            var timeE = em.CreateEntity(typeof(NetworkTime));
            void SetTick(uint t) => em.SetComponentData(timeE, new NetworkTime { ServerTick = new NetworkTick(t) });
            SetTick(t0);

            VehicleFactory.Ground(em);
            var car = VehicleFactory.CreateCar(em, VehicleBackend.Own, new float3(0, 0.9f, 0), quaternion.identity, VehicleHandling.ArcadeSedan);
            em.AddComponentData(car, new ViceCar());
            var player = em.CreateEntity(typeof(PlayerTag), typeof(LocalTransform));   // a player 20 m away (keeps the wreck)
            em.SetComponentData(player, LocalTransform.FromPosition(new float3(20f, 0, 0)));
            Assert.IsTrue(em.HasComponent<CarHealth>(car), "every car chassis carries CarHealth");
            Assert.AreEqual(row.health, em.GetComponentData<CarHealth>(car).Health, 1e-3f);

            var build = world.CreateSystem<BuildPhysicsWorld>();
            var wreck = world.GetOrCreateSystemManaged<CarWreckSystem>();
            int boom0 = CarWreckSystem.Explosions, gunBoom0 = GunServerSystem.Explosions;
            void Tick(uint t)
            {
                SetTick(t);
                build.Update(world.Unmanaged);
                em.CompleteAllTrackedJobs();
                wreck.Update();
                em.CompleteAllTrackedJobs();
            }
            Tick(t0);

            // bullets and blasts lower the health; at 25 % the engine smokes
            Assert.IsTrue(CarWreck.Damage(em, car, row.health * 0.5f, Entity.Null, t0, "shot"));
            Assert.AreEqual(CarFire.Ok, em.GetComponentData<CarHealth>(car).State);
            Assert.IsTrue(CarWreck.Damage(em, car, row.health * 0.3f, Entity.Null, t0, "blast"));
            Assert.AreEqual(CarFire.Smoking, em.GetComponentData<CarHealth>(car).State, "<= 25 %: smoke");

            // health 0: it burns, the fuse is 240 ticks
            uint tFire = t0 + 5;
            SetTick(tFire);
            Assert.IsTrue(CarWreck.Damage(em, car, row.health, Entity.Null, tFire, "blast"));
            var h = em.GetComponentData<CarHealth>(car);
            Assert.AreEqual(CarFire.Burning, h.State);
            Assert.AreEqual(0f, h.Health);
            Assert.AreEqual(tFire + 240u, h.FuseEnd);

            // hits while burning change nothing (no fuse restart)
            Assert.IsFalse(CarWreck.Damage(em, car, 500f, Entity.Null, tFire + 10, "shot"));
            Assert.AreEqual(h.FuseEnd, em.GetComponentData<CarHealth>(car).FuseEnd);

            int explodedAt = -1;
            for (uint t = tFire; t <= tFire + 400; t++)
            {
                Tick(t);
                int n = CarWreckSystem.Explosions - boom0;
                if (n > 0 && explodedAt < 0) explodedAt = (int)(t - tFire);
                if (t == tFire + 200) Assert.IsFalse(CarWreck.Damage(em, car, 1e6f, Entity.Null, t, "blast"), "burning: a hit changes nothing");
            }
            Assert.AreEqual(240, explodedAt, "the explosion comes 240 ticks after health 0");
            Assert.AreEqual(1, CarWreckSystem.Explosions - boom0, "exactly one explosion");
            Assert.AreEqual(1, GunServerSystem.Explosions - gunBoom0, "through the launcher blast path");
            Assert.Greater(math.length(em.GetComponentData<PhysicsVelocity>(car).Linear), 1f, "the blast pushed the wreck");

            h = em.GetComponentData<CarHealth>(car);
            Assert.AreEqual(CarFire.Wrecked, h.State);
            Assert.AreEqual(0, CarWreck.Seats(em, car), "a wreck has no seats");

            // hits after the explosion change nothing, and no second explosion follows
            var before = em.GetComponentData<CarHealth>(car);
            Assert.IsFalse(CarWreck.Damage(em, car, 1e6f, Entity.Null, tFire + 401, "blast"));
            for (uint t = tFire + 401; t < tFire + 700; t++) Tick(t);
            var after = em.GetComponentData<CarHealth>(car);
            Assert.AreEqual(before.Health, after.Health);
            Assert.AreEqual(before.State, after.State);
            Assert.AreEqual(before.FuseEnd, after.FuseEnd);
            Assert.AreEqual(1, CarWreckSystem.Explosions - boom0, "still one explosion");

            // the wreck stays while a player is within 150 m, and goes when none is
            var carPos = em.GetComponentData<LocalTransform>(car).Position;
            em.SetComponentData(player, LocalTransform.FromPosition(carPos + new float3(140f, 0, 0)));
            for (uint t = tFire + 700; t < tFire + 900; t++) Tick(t);
            Assert.IsTrue(em.Exists(car), "a player 140 m away keeps the wreck");
            em.SetComponentData(player, LocalTransform.FromPosition(carPos + new float3(160f, 0, 0)));
            for (uint t = tFire + 900; t < tFire + 1100; t++) Tick(t);
            Assert.IsFalse(em.Exists(car), "no player within 150 m: the wreck is removed");
        }

        /// Review BLOCK (attempt 4): parked traffic cars (row dummies) must take bullet and launcher damage and blow up.
        /// The real TrafficSystem rows, Promoter and GunServerSystem paths: a launcher blast on a parked row's dummy turns
        /// it into a real car on its spot with blast damage; a second round sets it on fire. A bullet on another parked
        /// dummy (GunServerSystem.HitRow, the call the bullet branch makes) does the same with the gun's damage.
        [Test]
        public void ParkedTrafficCarTakesBulletAndLauncherDamage()
        {
            var row = GameLoopData.Get.carWreck;
            using var world = new World("TestServer", WorldFlags.GameServer);
            var em = world.EntityManager;
            uint tick = 1000;
            var timeE = em.CreateEntity(typeof(NetworkTime));
            em.SetComponentData(timeE, new NetworkTime { ServerTick = new NetworkTick(tick) });
            VehicleFactory.Ground(em);
            var prefab = VehicleFactory.CreateCar(em, VehicleBackend.Own, new float3(0, -50f, 0), quaternion.identity, VehicleHandling.ArcadeSedan);
            em.AddComponentData(prefab, new ViceCar());
            em.AddComponentData(prefab, new GhostOwner());
            em.AddComponent<Prefab>(prefab);

            var traffic = world.GetOrCreateSystemManaged<TrafficSystem>();
            var sim = new TrafficSim(TrafficGraph.Blob, 2, TrafficParams.Default(RowModel.Idm), 12345);
            ref var g = ref sim.Graph.Value;
            Assert.GreaterOrEqual(g.Parking.Length, 2, "the town has parking spots");
            int spotB = g.Parking.Length / 2;
            var dummies = new Entity[2];
            for (int i = 0; i < 2; i++)
            {   // both rows parked; their dummies as TrafficSystem.SyncGhosts keys them and LaneBodyAssignSystem gives them bodies
                int spot = i == 0 ? 0 : spotB;
                var r = sim.Rows[i]; r.Lane = -1; r.Spot = spot; r.V = 0; sim.Rows[i] = r; sim.SpotTaken[spot] = 1;
                var key = new TrafficRow { Lane = (ushort)spot, Next = TrafficGraph.ParkedNext, Tick0 = tick, Row = i, Key = tick };
                TrafficGraph.CarPose(ref g, key, tick, out var p, out var q, out _);
                var d = em.CreateEntity();
                em.AddComponentData(d, key);
                em.AddComponentData(d, LocalTransform.FromPositionRotation(p, q));
                em.AddComponentData(d, new LocalToWorld { Value = float4x4.TRS(p, q, 1) });
                var col = VehicleFactory.ChassisCollider(em, VehicleHandling.ArcadeSedan, Layers.Dummy);
                em.AddComponentData(d, new PhysicsCollider { Value = col });
                em.AddComponentData(d, new PhysicsVelocity());
                em.AddComponentData(d, PhysicsMass.CreateKinematic(col.Value.MassProperties));
                em.AddSharedComponent(d, new PhysicsWorldIndex());
                dummies[i] = d;
            }
            traffic.Setup(sim, prefab);

            var build = world.CreateSystem<BuildPhysicsWorld>();
            var gun = world.GetOrCreateSystemManaged<GunServerSystem>();
            var launcher = GunDefs.Get(GunSlot.Launcher);
            CollisionWorld Built()
            {
                build.Update(world.Unmanaged);
                em.CompleteAllTrackedJobs();
                return em.CreateEntityQuery(typeof(PhysicsWorldSingleton)).GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
            }

            // launcher round on parked row 0: a real car takes the dummy's place, pushed and damaged by the blast
            float3 at0 = em.GetComponentData<LocalTransform>(dummies[0]).Position;
            gun.Blast(em, Built(), Entity.Null, at0, launcher, tick, "grenade");
            Assert.IsFalse(em.Exists(dummies[0]), "the parked dummy is gone");
            Assert.IsTrue(traffic.Promoter.Unparked >= 1);
            var car = Entity.Null;
            foreach (var e in em.CreateEntityQuery(typeof(ViceCar), typeof(CarHealth)).ToEntityArray(Unity.Collections.Allocator.Temp))
                if (math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, at0.xz) < 0.5f) car = e;
            Assert.AreNotEqual(Entity.Null, car, "a real car on the parking spot");
            Assert.IsFalse(em.HasComponent<AutoPilot>(car), "it left traffic (no autopilot)");
            Assert.IsTrue(sim.Rows[0].Spot < 0 && sim.SpotTaken[0] == 0, "the row left the spot");
            var h = em.GetComponentData<CarHealth>(car);
            Assert.Less(h.Health, row.health - row.blastDamage * 0.5f, $"blast damage on the parked car (health {h.Health})");
            Assert.Greater(math.length(em.GetComponentData<PhysicsVelocity>(car).Linear), 1f, "the blast pushed it");

            // a second round on the car: it burns (the fuse and explosion are HealthToFireToExplosion's)
            gun.Blast(em, Built(), Entity.Null, em.GetComponentData<LocalTransform>(car).Position, launcher, tick + 60, "grenade");
            Assert.AreEqual(CarFire.Burning, em.GetComponentData<CarHealth>(car).State, $"two launcher rounds set a parked car on fire (health {em.GetComponentData<CarHealth>(car).Health})");

            // a bullet on parked row 1
            float3 at1 = em.GetComponentData<LocalTransform>(dummies[1]).Position;
            var pistol = GunDefs.Get(GunSlot.Pistol);
            gun.HitRow(em, dummies[1], Entity.Null, float3.zero, pistol.Damage * row.bulletFactor, tick + 61, "shot");
            Assert.IsFalse(em.Exists(dummies[1]));
            var car1 = Entity.Null;
            foreach (var e in em.CreateEntityQuery(typeof(ViceCar), typeof(CarHealth)).ToEntityArray(Unity.Collections.Allocator.Temp))
                if (math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, at1.xz) < 0.5f) car1 = e;
            Assert.AreNotEqual(Entity.Null, car1, "a real car on the second spot");
            Assert.AreEqual(row.health - pistol.Damage * row.bulletFactor, em.GetComponentData<CarHealth>(car1).Health, 1e-2f, "the bullet's damage");
        }

        /// Review BLOCK (attempt 6): a bullet on a parked traffic dummy must go through GunServerSystem.OnUpdate itself (the
        /// shot is resolved inside its gun query, where unparking the row, a structural change, would throw). A shooter's
        /// 3-round burst at a parked dummy 6 m away: the dummy becomes a real car on its spot and all 3 rounds damage it.
        [Test]
        public void ParkedTrafficCarTakesBulletsThroughGunUpdate()
        {
            var row = GameLoopData.Get.carWreck;
            using var world = new World("TestServer", WorldFlags.GameServer);
            var em = world.EntityManager;
            uint tick = 1000;
            var timeE = em.CreateEntity(typeof(NetworkTime));
            em.SetComponentData(timeE, new NetworkTime { ServerTick = new NetworkTick(tick) });
            VehicleFactory.Ground(em);
            var prefab = VehicleFactory.CreateCar(em, VehicleBackend.Own, new float3(0, -50f, 0), quaternion.identity, VehicleHandling.ArcadeSedan);
            em.AddComponentData(prefab, new ViceCar());
            em.AddComponentData(prefab, new GhostOwner());
            em.AddComponent<Prefab>(prefab);

            var traffic = world.GetOrCreateSystemManaged<TrafficSystem>();
            var sim = new TrafficSim(TrafficGraph.Blob, 1, TrafficParams.Default(RowModel.Idm), 12345);
            ref var g = ref sim.Graph.Value;
            var r0 = sim.Rows[0]; r0.Lane = -1; r0.Spot = 0; r0.V = 0; sim.Rows[0] = r0; sim.SpotTaken[0] = 1;
            var key = new TrafficRow { Lane = 0, Next = TrafficGraph.ParkedNext, Tick0 = tick, Row = 0, Key = tick };
            TrafficGraph.CarPose(ref g, key, tick, out var p, out var q, out _);
            var dummy = em.CreateEntity();
            em.AddComponentData(dummy, key);
            em.AddComponentData(dummy, LocalTransform.FromPositionRotation(p, q));
            em.AddComponentData(dummy, new LocalToWorld { Value = float4x4.TRS(p, q, 1) });
            var col = VehicleFactory.ChassisCollider(em, VehicleHandling.ArcadeSedan, Layers.Dummy);
            em.AddComponentData(dummy, new PhysicsCollider { Value = col });
            em.AddComponentData(dummy, new PhysicsVelocity());
            em.AddComponentData(dummy, PhysicsMass.CreateKinematic(col.Value.MassProperties));
            em.AddSharedComponent(dummy, new PhysicsWorldIndex());
            traffic.Setup(sim, prefab);

            // the shooter 6 m to the side of the car, first-person eye aimed at the car's middle, 3 rounds not yet resolved
            float3 pos = new float3(p.x + 6f, p.y - 0.5f, p.z);
            float3 eye = GunDefs.Eye(pos, 0f, ViewMode.First, true);
            float3 to = p + new float3(0, 0.2f, 0) - eye;
            float yaw = math.degrees(math.atan2(to.x, to.z));
            eye = GunDefs.Eye(pos, yaw, ViewMode.First, true);
            to = p + new float3(0, 0.2f, 0) - eye;
            float pitch = math.degrees(math.atan2(to.y, math.length(to.xz)));
            var shooter = em.CreateEntity();
            em.AddComponentData(shooter, LocalTransform.FromPosition(pos));
            em.AddComponentData(shooter, new Gun { Slot = GunSlot.Pistol, ShotSlot = GunSlot.Pistol, View = ViewMode.First, Aiming = 1, Shots = 3, AimYaw = yaw, AimPitch = pitch });
            em.AddComponentData(shooter, new GunServer());

            var build = world.CreateSystem<BuildPhysicsWorld>();
            var gun = world.GetOrCreateSystemManaged<GunServerSystem>();
            build.Update(world.Unmanaged);
            em.CompleteAllTrackedJobs();
            int shots0 = GunServerSystem.Shots;
            Assert.DoesNotThrow(() => gun.Update(), "the gun update resolves shots on a parked dummy");
            Assert.AreEqual(shots0 + 3, GunServerSystem.Shots, "3 rounds resolved");
            Assert.AreEqual(3u, em.GetComponentData<GunServer>(shooter).Shots);
            Assert.IsFalse(em.Exists(dummy), "the parked dummy is gone");
            var car = Entity.Null;
            foreach (var e in em.CreateEntityQuery(typeof(ViceCar), typeof(CarHealth)).ToEntityArray(Unity.Collections.Allocator.Temp))
                if (math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, p.xz) < 0.5f) car = e;
            Assert.AreNotEqual(Entity.Null, car, "a real car on the parking spot");
            var pistol = GunDefs.Get(GunSlot.Pistol);
            Assert.AreEqual(row.health - 3 * pistol.Damage * row.bulletFactor, em.GetComponentData<CarHealth>(car).Health, 1e-2f, "all 3 rounds damaged it");
        }
    }
}
