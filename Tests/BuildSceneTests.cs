using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;

namespace Vice.Tests
{
    /// Ticket #33: the owner's exe boots Main (the full city with the GTA loop); MiniCity stays one argument away.
    public class BuildSceneTests
    {
        /// The scene list ViceBuild.Windows (and the release build of tools/build.ps1) hands to BuildPipeline: Main first
        /// (the scene a double-click boots), MiniCity in it (-vice-scene MiniCity).
        [Test]
        public void ExeBootsMain()
        {
            var scenes = ViceBuild.Scenes();
            Assert.IsNotEmpty(scenes);
            Assert.AreEqual("Assets/Vice/Scenes/Main.unity", scenes[0], "the exe's first scene is Main");
            CollectionAssert.Contains(scenes, "Assets/Vice/Scenes/MiniCity.unity", "MiniCity is in the exe (-vice-scene MiniCity)");
            foreach (var s in scenes) Assert.IsTrue(System.IO.File.Exists(s), $"{s} exists");
        }

        /// The ready line (ReadyLineSystem.Measure + Line, what the player logs and tools/smoke.ps1 parses) of a Main server
        /// world after warm-up: Main's settings (no ViceLab: no lab crop, the default traffic and ped budgets), the real
        /// TrafficSystem, PedSystem and GameLoopServerSystem run for 10 s of ticks around a player at the Main spawn.
        [Test]
        public void ReadyLineCountsLoop()
        {
            float lab = ViceArgs.Lab; bool mini = LabPropsSystem.Mini;
            ViceArgs.Lab = 0; LabPropsSystem.Mini = false;   // Main has no ViceLab: the whole city
            try
            {
                using var world = new World("ServerWorld", WorldFlags.GameServer);
                var em = world.EntityManager;
                uint tick = 1000;
                var timeE = em.CreateEntity(typeof(NetworkTime));
                em.SetComponentData(timeE, new NetworkTime { ServerTick = new NetworkTick(tick) });
                em.CreateSingleton(GameTuning.Default);

                VehicleFactory.Ground(em);
                var car = VehicleFactory.CreateCar(em, VehicleBackend.Own, new float3(0, -50f, 0), quaternion.identity, VehicleHandling.ArcadeSedan);
                em.AddComponentData(car, new ViceCar());
                em.AddComponentData(car, new GhostOwner());
                em.AddComponent<Prefab>(car);
                var row = em.CreateEntity(typeof(TrafficRow), typeof(Prefab));
                var pedRow = em.CreateEntity(typeof(PedRow), typeof(Prefab));
                var pedFull = em.CreateEntity(typeof(PedWalker), typeof(LocalTransform), typeof(Prefab));
                var cash = em.CreateEntity(typeof(CashPickup), typeof(LocalTransform), typeof(Prefab));
                em.CreateSingleton(new GamePrefabs { Car = car, TrafficRow = row, PedRow = pedRow, PedFull = pedFull, CashPickup = cash });

                var player = em.CreateEntity(typeof(PlayerTag), typeof(LocalTransform));
                em.SetComponentData(player, LocalTransform.FromPosition(GameSetupSystem.SpawnPos(0)));
                em.CreateSingleton(new GameReady { Tick = tick });

                world.GetOrCreateSystemManaged<TrafficContactSystem>();
                var systems = new List<ComponentSystemBase>
                {
                    world.GetOrCreateSystemManaged<TrafficSystem>(),
                    world.GetOrCreateSystemManaged<PedSystem>(),
                    world.GetOrCreateSystemManaged<GameLoopServerSystem>(),
                };
                for (int k = 0; k < 600; k++)   // warm-up: 10 s at 60 Hz
                {
                    em.SetComponentData(timeE, new NetworkTime { ServerTick = new NetworkTick(++tick) });
                    foreach (var s in systems) { s.Update(); em.CompleteAllTrackedJobs(); }
                }

                var c = ReadyLineSystem.Measure(em);
                string line = ReadyLineSystem.Line(c, 10f, world.Name, "Main");
                StringAssert.StartsWith("[Vice] READY ", line);
                var kv = new Dictionary<string, string>();
                foreach (Match m in Regex.Matches(line, @"(\w+)=(\S+)")) kv[m.Groups[1].Value] = m.Groups[2].Value;
                int N(string k) { Assert.IsTrue(kv.ContainsKey(k), $"'{k}=' in the ready line: {line}"); return int.Parse(kv[k], CultureInfo.InvariantCulture); }
                Assert.GreaterOrEqual(N("missions"), 1, line);
                Assert.GreaterOrEqual(N("cash"), 3, line);
                Assert.GreaterOrEqual(N("police"), 1, line);
                Assert.GreaterOrEqual(N("cars"), 20, line);
                Assert.GreaterOrEqual(N("peds") + N("pedRows"), 20, line);
                Assert.AreEqual(1, N("players"), line);
            }
            finally { ViceArgs.Lab = lab; LabPropsSystem.Mini = mini; }
        }
    }
}
