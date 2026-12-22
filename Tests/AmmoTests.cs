using System.IO;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;

namespace Vice.Tests
{
    /// Ammo economy (#16) on the real predicted path: GunControlSystem runs tick by tick in a server World on a player-shaped
    /// entity (CharInput, Gun, ThirdPersonCharacterControl, Simulate), the way PredictedFixedStepSimulationSystemGroup runs it.
    public class AmmoTests
    {
        World m_World;
        EntityManager m_Em;
        Entity m_Time, m_P;
        SystemHandle m_Sys;
        uint m_Tick = 100;

        void Tick(CharInput i)
        {
            m_Em.SetComponentData(m_Time, new NetworkTime { ServerTick = new NetworkTick(++m_Tick) });
            m_Em.SetComponentData(m_P, i);
            m_Sys.Update(m_World.Unmanaged);
        }

        Gun G => m_Em.GetComponentData<Gun>(m_P);

        [SetUp]
        public void SetUp()
        {
            m_World = new World("AmmoTests", WorldFlags.GameServer);
            m_Em = m_World.EntityManager;
            m_Time = m_Em.CreateEntity(typeof(NetworkTime));
            m_P = m_Em.CreateEntity(typeof(CharInput), typeof(Gun), typeof(ThirdPersonCharacterControl), typeof(Simulate));
            m_Sys = m_World.GetOrCreateSystem<GunControlSystem>();
        }

        [TearDown]
        public void TearDown() { m_World.Dispose(); }

        [Test]
        public void ReloadTakesFromReserve()
        {
            var rifle = GunDefs.Get(GunSlot.Rifle);
            Assert.AreEqual(30, rifle.MagSize, "rifle magazine");
            m_Em.SetComponentData(m_P, new Gun { Slot = GunSlot.Rifle, Owned = AmmoRules.All, Reserve2 = 45 });

            // 30 shots: the magazine is empty, the reserve untouched
            var fire = new CharInput { Weapon = GunSlot.Rifle, Fire = 1 };
            for (int k = 0; k < 400 && G.Shots < 30; k++) Tick(fire);
            Assert.AreEqual(30u, G.Shots, "30 shots fired");
            Assert.AreEqual(30, G.Spent(GunSlot.Rifle), "magazine empty");
            Assert.AreEqual(45, G.Reserve(GunSlot.Rifle), "reserve untouched while firing");

            // reload: a full magazine out of the reserve, 45 - 30 = 15 left
            var idle = new CharInput { Weapon = GunSlot.Rifle };
            var reload = idle; reload.Reload.Set();
            Tick(reload);
            Assert.AreNotEqual(0u, G.ReloadUntil, "reload started");
            for (int k = 0; k < rifle.ReloadTicks + 2; k++) Tick(idle);
            Assert.AreEqual(0u, G.ReloadUntil, "reload done");
            Assert.AreEqual(0, G.Spent(GunSlot.Rifle), "magazine 30/30");
            Assert.AreEqual(15, G.Reserve(GunSlot.Rifle), "reserve 15 after the reload");

            // a part-used magazine reloads only what the reserve has: 30 spent, 15 left -> mag 15, reserve 0
            for (int k = 0; k < 400 && G.Shots < 60; k++) Tick(fire);
            Assert.AreEqual(60u, G.Shots);
            Tick(reload);
            for (int k = 0; k < rifle.ReloadTicks + 2; k++) Tick(idle);
            Assert.AreEqual(15, G.Spent(GunSlot.Rifle), "15 rounds in the magazine");
            Assert.AreEqual(0, G.Reserve(GunSlot.Rifle), "reserve spent");

            // reserve 0: R is refused, the magazine stays as it is
            for (int k = 0; k < 10; k++) Tick(idle);
            Tick(reload);
            Assert.AreEqual(0u, G.ReloadUntil, "reload refused with reserve 0");
            Assert.AreEqual(15, G.Spent(GunSlot.Rifle));

            // the last 15 rounds fire, then the dry trigger neither shoots nor starts a reload
            for (int k = 0; k < 400 && G.Shots < 75; k++) Tick(fire);
            Assert.AreEqual(75u, G.Shots);
            for (int k = 0; k < 120; k++) Tick(fire);
            Assert.AreEqual(75u, G.Shots, "no shots from an empty magazine");
            Assert.AreEqual(0u, G.ReloadUntil, "no reload from an empty reserve");
            Assert.AreEqual(30, G.Spent(GunSlot.Rifle));
            Assert.AreEqual("  0/30  0", AmmoRules.GunLine(GunSlot.Rifle, G), "the gun line shows the empty reserve");
        }

        const int Nid = 990016;

        Entity Player()
        {
            var e = m_Em.CreateEntity(typeof(PlayerTag), typeof(Cash), typeof(GhostOwner), typeof(Gun), typeof(MissionState), typeof(PackageState),
                typeof(LocalTransform), typeof(PlayerSeat), typeof(MeleeBody), typeof(PlayerFate), typeof(Wanted));
            m_Em.SetComponentData(e, new GhostOwner { NetworkId = Nid });
            m_Em.SetComponentData(e, LocalTransform.FromPosition(new float3(0, 0.45f, -5000)));   // far from every spot
            return e;
        }

        /// The rest of the ticket on the real server systems: a new player's loadout (GameLoopServerSystem), the shipped
        /// gameloop.json pickups placed, taken and back after weaponRespawn seconds, a dead cop's pistol ammo
        /// (AmmoServerSystem), and the guns in the save slot next to the cash.
        [Test]
        public void PickupsRespawnDropAndSave()
        {
            var d = GameLoopData.Get;   // the real StreamingAssets/gameloop.json
            Assert.AreEqual(36, d.startPistolAmmo);
            Assert.AreEqual(60f, d.weaponRespawn);
            Assert.GreaterOrEqual(d.weapons.Length, 2);
            string test0 = ViceArgs.Test; float lab0 = ViceArgs.Lab;
            var path = GameLoopSave.PathFor(Nid);
            try
            {
                ViceArgs.Test = ""; ViceArgs.Lab = 0;   // a real game: save on, every spot streams in
                if (File.Exists(path)) File.Delete(path);
                m_Em.CreateEntity(typeof(GameReady));
                m_Em.SetComponentData(m_Time, new NetworkTime { ServerTick = new NetworkTick(100) });
                var cashPrefab = m_Em.CreateEntity(typeof(Prefab), typeof(CashPickup), typeof(LocalTransform));
                var pickPrefab = m_Em.CreateEntity(typeof(Prefab), typeof(WeaponPickup), typeof(LocalTransform));
                var gp = m_Em.CreateEntity(typeof(GamePrefabs));
                m_Em.SetComponentData(gp, new GamePrefabs { CashPickup = cashPrefab, WeaponPickup = pickPrefab });
                var loop = m_World.GetOrCreateSystemManaged<GameLoopServerSystem>();
                var ammo = m_World.GetOrCreateSystemManaged<AmmoServerSystem>();
                double now = 10;
                void Run() { m_World.SetTime(new Unity.Core.TimeData(now, 1f / 60f)); loop.Update(); ammo.Update(); }
                int Picks() { using var q = m_Em.CreateEntityQuery(typeof(WeaponPickup)); return q.CalculateEntityCount(); }

                // a new player: fists + pistol + 36
                var a = Player();
                Run();
                var g = m_Em.GetComponentData<Gun>(a);
                Assert.AreEqual(AmmoRules.Start, g.Owned, "a new player has the pistol only");
                Assert.IsTrue(g.Owns(GunSlot.Fists) && g.Owns(GunSlot.Pistol) && !g.Owns(GunSlot.Rifle) && !g.Owns(GunSlot.Launcher));
                Assert.AreEqual(36, g.Reserve(GunSlot.Pistol));
                Assert.AreEqual(0, g.Reserve(GunSlot.Rifle));
                Assert.AreEqual(d.weapons.Length, Picks(), "every gameloop.json pickup placed");

                // walk over the first rifle spot: the rifle and 60 rounds, the pickup gone, the save has them with the cash
                int rifle = System.Array.FindIndex(d.weapons, s => s.kind == "gun" && s.slot == GunSlot.Rifle);
                Assert.GreaterOrEqual(rifle, 0, "a rifle lies somewhere");
                m_Em.SetComponentData(a, new Cash { Value = 123 });
                m_Em.SetComponentData(a, LocalTransform.FromPosition(new float3(d.weapons[rifle].x, 0.45f, d.weapons[rifle].z)));
                now += 1; Run();
                g = m_Em.GetComponentData<Gun>(a);
                Assert.IsTrue(g.Owns(GunSlot.Rifle), "the rifle is A's");
                Assert.AreEqual(d.weapons[rifle].rounds, g.Reserve(GunSlot.Rifle));
                Assert.AreEqual(d.weapons.Length - 1, Picks(), "the pickup is gone");
                Cash c = default; MissionState m = default; PackageState pk = default; Gun sg = default;
                Assert.IsTrue(GameLoopSave.Read(Nid, ref c, ref m, ref pk, ref sg), "the take wrote the save slot");
                Assert.AreEqual(123, c.Value);
                Assert.AreEqual(g.Owned, sg.Owned, "guns saved with the cash");
                Assert.AreEqual(g.Reserve(GunSlot.Rifle), sg.Reserve(GunSlot.Rifle));
                Assert.AreEqual(36, sg.Reserve(GunSlot.Pistol));
                GameLoopSave.Write(Nid, c, m, pk);   // a write without guns (packages) keeps them in the file
                sg = default; Assert.IsTrue(GameLoopSave.Read(Nid, ref c, ref m, ref pk, ref sg));
                Assert.AreEqual(g.Owned, sg.Owned, "kept by a write without guns");

                // back after weaponRespawn seconds, not before
                m_Em.SetComponentData(a, LocalTransform.FromPosition(new float3(0, 0.45f, -5000)));
                now += d.weaponRespawn - 2; Run();
                Assert.AreEqual(d.weapons.Length - 1, Picks(), "not back yet");
                now += 3; Run();
                Assert.AreEqual(d.weapons.Length, Picks(), "back after weaponRespawn s");

                // a dead cop drops pistol ammo once; walking over it adds copAmmo rounds
                var cop = m_Em.CreateEntity(typeof(MeleeBody), typeof(ViceLife.LifeNpc), typeof(LocalTransform));
                m_Em.SetComponentData(cop, new ViceLife.LifeNpc { Kind = ViceLife.ActorKind.Cop });
                m_Em.SetComponentData(cop, LocalTransform.FromPosition(new float3(0, 0.45f, 3000)));
                Run();
                Assert.AreEqual(d.weapons.Length, Picks(), "a living cop drops nothing");
                m_Em.SetComponentData(cop, new MeleeBody { Dead = 1 });
                Run(); Run();
                Assert.AreEqual(d.weapons.Length + 1, Picks(), "the dead cop dropped one ammo pickup");
                int p0 = m_Em.GetComponentData<Gun>(a).Reserve(GunSlot.Pistol);
                m_Em.SetComponentData(a, LocalTransform.FromPosition(new float3(0.5f, 0.45f, 3000)));
                Run();
                Assert.AreEqual(p0 + d.copAmmo, m_Em.GetComponentData<Gun>(a).Reserve(GunSlot.Pistol), "the cop's rounds");
                Assert.AreEqual(d.weapons.Length, Picks(), "taken, and a drop does not come back");
                now += d.weaponRespawn + 1; Run();
                Assert.AreEqual(d.weapons.Length, Picks());

                // a test run keeps the full loadout
                ViceArgs.Test = "charnet";
                var b = Player();
                m_Em.SetComponentData(b, new GhostOwner { NetworkId = Nid + 1 });
                Run();
                var gb = m_Em.GetComponentData<Gun>(b);
                Assert.AreEqual(AmmoRules.All, gb.Owned, "test runs: every gun");
                Assert.AreEqual(AmmoRules.TestReserve, gb.Reserve(GunSlot.Rifle));
            }
            finally
            {
                ViceArgs.Test = test0; ViceArgs.Lab = lab0;
                if (File.Exists(path)) File.Delete(path);
            }
        }

        /// A package taken after rounds were spent saves the reserve the player has now, not the one in the file
        /// (review of PR 56: PackageServerSystem wrote cash without guns, so a load gave spent ammo back).
        [Test]
        public void PackageSaveKeepsCurrentReserve()
        {
            var d = GameLoopData.Get;
            string test0 = ViceArgs.Test;
            var path = GameLoopSave.PathFor(Nid);
            try
            {
                ViceArgs.Test = "";
                if (File.Exists(path)) File.Delete(path);
                m_Em.CreateEntity(typeof(GameReady));
                var a = Player();
                m_Em.AddComponent<GameLoopInit>(a);
                var g = new Gun { Owned = AmmoRules.All }; g.SetReserve(GunSlot.Rifle, 60);
                GameLoopSave.Write(Nid, default, default, default, g);   // the save after the rifle pickup: 60
                g.SetReserve(GunSlot.Rifle, 30); m_Em.SetComponentData(a, g);   // 30 shot and reloaded since
                m_Em.SetComponentData(a, LocalTransform.FromPosition(d.packages[0].P));
                m_World.GetOrCreateSystemManaged<PackageServerSystem>().Update();
                Assert.AreEqual(1, PackageRules.Count(m_Em.GetComponentData<PackageState>(a)), "package taken");
                Cash c = default; MissionState m = default; PackageState pk = default; Gun sg = default;
                Assert.IsTrue(GameLoopSave.Read(Nid, ref c, ref m, ref pk, ref sg));
                Assert.AreEqual(1, PackageRules.Count(pk), "the package write");
                Assert.AreEqual(30, sg.Reserve(GunSlot.Rifle), "the reserve now, not the spent rounds from the file");
            }
            finally
            {
                ViceArgs.Test = test0;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
}
