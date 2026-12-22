using System.IO;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Transforms;

namespace Vice.Tests
{
    /// Hidden packages (#28) on the real server path: a player entity in a server World walks over the shipped gameloop.json
    /// spots, PackageServerSystem pays it and writes the save slot; the save is read back into a fresh player (reconnect) and
    /// the same spot is refused.
    public class PackageTests
    {
        const int Nid = 990028;

        static Entity Player(EntityManager em, Cash cash, PackageState p)
        {
            var e = em.CreateEntity(typeof(PlayerTag), typeof(PackageState), typeof(Cash), typeof(GameLoopInit), typeof(LocalTransform),
                typeof(MeleeBody), typeof(PlayerSeat), typeof(GhostOwner), typeof(MissionState));
            em.SetComponentData(e, cash);
            em.SetComponentData(e, p);
            em.SetComponentData(e, new GhostOwner { NetworkId = Nid });
            em.SetComponentData(e, LocalTransform.FromPosition(new float3(0, 0.45f, -5000)));   // far from every spot
            return e;
        }

        static void WalkOver(World w, PackageServerSystem sys, Entity e, GameLoopData d, int id)
        {
            w.EntityManager.SetComponentData(e, LocalTransform.FromPosition(d.packages[id].P));
            sys.Update();
        }

        [Test]
        public void RewardsAndSaveRoundTrip()
        {
            var d = GameLoopData.Get;   // the real StreamingAssets/gameloop.json
            Assert.AreEqual(20, d.packages.Length, "20 package spots");
            int inLab = 0;
            foreach (var s in d.packages) if (math.length(new float2(s.x, s.z)) < 200f) inLab++;
            Assert.AreEqual(2, inLab, "2 spots inside the CharLab radius (200 m around the origin)");

            string test0 = ViceArgs.Test;
            var path = GameLoopSave.PathFor(Nid);
            try
            {
                ViceArgs.Test = "";   // GameLoopSave.Enabled: the server writes the slot as in a real game
                if (File.Exists(path)) File.Delete(path);
                using (var w = new World("PackageServer", WorldFlags.GameServer))
                {
                    var em = w.EntityManager;
                    em.CreateEntity(typeof(GameReady));
                    var sys = w.GetOrCreateSystemManaged<PackageServerSystem>();
                    var a = Player(em, new Cash { Value = 0 }, default);
                    int expect = 0;
                    for (int i = 0; i < 10; i++)
                    {
                        WalkOver(w, sys, a, d, i);
                        expect += i == 9 ? 125 : 25;
                        Assert.AreEqual(expect, em.GetComponentData<Cash>(a).Value, $"cash after package {i + 1}");
                    }
                    Assert.AreEqual(350, em.GetComponentData<Cash>(a).Value, "9 x 25 + the 10th pays 125");
                    Assert.AreEqual(10, PackageRules.Count(em.GetComponentData<PackageState>(a)));
                    WalkOver(w, sys, a, d, 4);
                    Assert.AreEqual(350, em.GetComponentData<Cash>(a).Value, "the same spot twice pays nothing");
                }

                // the file the server wrote, read back as a reconnecting player would be (GameLoopServerSystem's load)
                Cash c = default; MissionState m = default; PackageState q = default;
                Assert.IsTrue(GameLoopSave.Read(Nid, ref c, ref m, ref q), "server wrote the save slot");
                Assert.AreEqual(350, c.Value, "cash saved with the packages");
                CollectionAssert.AreEquivalent(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, PackageRules.Ids(q), "10 ids kept");

                using (var w = new World("PackageServer2", WorldFlags.GameServer))
                {
                    var em = w.EntityManager;
                    em.CreateEntity(typeof(GameReady));
                    var sys = w.GetOrCreateSystemManaged<PackageServerSystem>();
                    var b = Player(em, c, q);
                    WalkOver(w, sys, b, d, 7);
                    Assert.AreEqual(350, em.GetComponentData<Cash>(b).Value, "a reloaded id is refused");
                    Assert.AreEqual(10, PackageRules.Count(em.GetComponentData<PackageState>(b)));

                    // a save without packages (the 3-argument console save) keeps the ids already in the file
                    GameLoopSave.Write(Nid, c, m);
                    PackageState r = default;
                    Assert.IsTrue(GameLoopSave.Read(Nid, ref c, ref m, ref r));
                    Assert.AreEqual(10, PackageRules.Count(r));

                    WalkOver(w, sys, b, d, 10);
                    Assert.AreEqual(375, em.GetComponentData<Cash>(b).Value, "a new id still pays 25");
                    var p11 = em.GetComponentData<PackageState>(b);
                    Assert.AreEqual("Package 11/20", GameLoopHud.PackageLine(PackageRules.Count(p11), d.packages.Length));
                }
            }
            finally
            {
                ViceArgs.Test = test0;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
}
