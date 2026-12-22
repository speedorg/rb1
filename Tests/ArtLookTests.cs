using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;

namespace Vice.Tests
{
    /// Ticket #11: pedestrians wear the Synty POLYGON City characters (near Rukhanka ped and far PedStatic pose).
    /// Art look checks: what the client really draws (VisualAssets' render mesh array, the same lookup AddCarRender uses).
    public class ArtLookTests
    {
        const string Synty = "Assets/Vice/Art/Player/Characters.fbx";
        const string DummyDir = "Assets/Vice/Art/Dummy/";

        static PedLookSet LoadSet()
        {
            var set = AssetDatabase.LoadAssetAtPath<PedLookSet>(PedLookSet.AssetPath);
            Assert.IsNotNull(set, "look set asset " + PedLookSet.AssetPath);
            return set;
        }

        /// Every ped look prefab (the set's near + far prefabs, and the Ped / PedStatic fallbacks the spawner holds)
        /// renders a Characters.fbx mesh (near: the fbx mesh itself; far: its baked walk pose, same name and vertex
        /// count), none from Art/Dummy, at least 5 distinct meshes; the game's spawner SubScene holds the set.
        [Test]
        public void PedPrefabsUseSyntyCharacters()
        {
            var synty = AssetDatabase.LoadAllAssetsAtPath(Synty).OfType<Mesh>().ToDictionary(m => m.name);
            var set = LoadSet();
            Assert.AreEqual(set.Near.Length, set.Static.Length, "one far prefab per near look");
            var near = set.Near.Concat(new[] { AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Vice/Art/Ped.prefab") }).ToArray();
            var far = set.Static.Concat(new[] { AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Vice/Art/PedStatic.prefab") }).ToArray();
            var distinct = new HashSet<string>();
            foreach (var p in near)
            {
                Assert.IsNotNull(p, "near look prefab missing");
                var smrs = p.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                Assert.AreEqual(1, smrs.Length, p.name + ": one skinned mesh");
                var mesh = smrs[0].sharedMesh;
                Assert.IsNotNull(mesh, p.name + ": skinned mesh reference broken (stale Characters.fbx GUID?)");
                Assert.AreEqual(Synty, AssetDatabase.GetAssetPath(mesh), p.name + " mesh " + mesh.name);
                Assert.IsTrue(smrs[0].sharedMaterials.All(m => m && m.GetTexture("_BaseColorMap") && !AssetDatabase.GetAssetPath(m.GetTexture("_BaseColorMap")).StartsWith(DummyDir)), p.name + ": Synty texture");
                Assert.IsNotNull(p.GetComponent<Rukhanka.Hybrid.RigDefinitionAuthoring>(), p.name + ": Rukhanka rig");
                Assert.AreEqual(PedClip.Count, p.GetComponent<Rukhanka.Hybrid.AnimationAssetSetAuthoring>().animationClips.Length, p.name + ": ped clip set");
                Assert.LessOrEqual(smrs[0].bones.Length, 56, p.name + ": no more bones than the Dummy ped (56)");
                distinct.Add(mesh.name);
            }
            foreach (var p in far)
            {
                Assert.IsNotNull(p, "far look prefab missing");
                Assert.AreEqual(0, p.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length, p.name + ": far = plain mesh");
                var mf = p.GetComponent<MeshFilter>();
                Assert.IsNotNull(mf, p.name);
                var mesh = mf.sharedMesh;
                Assert.IsFalse(AssetDatabase.GetAssetPath(mesh).StartsWith(DummyDir), p.name + " mesh from Dummy");
                var src = mesh.name.Replace(PedLookSet.PoseSuffix, "");
                Assert.IsTrue(mesh.name.EndsWith(PedLookSet.PoseSuffix) && synty.ContainsKey(src), p.name + ": mesh " + mesh.name + " is not a Characters.fbx pose");
                Assert.AreEqual(synty[src].vertexCount, mesh.vertexCount, p.name + ": baked from " + src);
                var tex = p.GetComponent<MeshRenderer>().sharedMaterial.GetTexture("_BaseMap");
                Assert.IsTrue(tex && !AssetDatabase.GetAssetPath(tex).StartsWith(DummyDir), p.name + ": Synty texture");
            }
            for (int i = 0; i < set.Near.Length; i++)
                Assert.AreEqual(set.Near[i].GetComponentInChildren<SkinnedMeshRenderer>().sharedMesh.name + PedLookSet.PoseSuffix,
                    set.Static[i].GetComponent<MeshFilter>().sharedMesh.name, "look " + i + ": far wears the near look");
            Assert.GreaterOrEqual(distinct.Count, 5, "distinct looks: " + string.Join(",", distinct));
            // the game spawner (GameAssets SubScene) holds the set, so the crowd actually spawns these
            var guid = AssetDatabase.AssetPathToGUID(PedLookSet.AssetPath);
            Assert.IsTrue(File.ReadAllText("Assets/Vice/Scenes/GameAssets.unity").Contains(guid), "GameAssets SubScene references the look set");
        }

        /// Test-only marker on the stand-in look prefab entities (the baked table holds Rukhanka prefab entities; which
        /// one the game instantiated is read back through this marker on the visual).
        struct LookMark : IComponentData { public int Look; }

        /// The look for ped id N (Pid), on the REAL path: PedSystem spawns the crowd rows (their Look byte), promotes a
        /// row to a full ghost near the player and demotes it back to a row; CharacterVisualSystem creates every visual
        /// (row visual near a viewer, full-ghost visual) from the spawner's look table. Checked on the visuals it made:
        /// the look of ped N is the same on 3 visual creations as a row, after promotion (full ghost) and after demotion;
        /// over 1000 ped ids every look gets 8-30 % of the visuals.
        [Test]
        public void PedLookIsStablePerId()
        {
            int count = LoadSet().Near.Length;
            Assert.GreaterOrEqual(count, 5);
            const int N = 1000;
            int pedsWas = ViceArgs.Peds, pidWas = PedSystem.NextPid; float labWas = ViceArgs.Lab;
            ViceArgs.Peds = N; ViceArgs.Lab = 0;
            using var world = new World("ArtLookTests", WorldFlags.GameServer);
            try
            {
                var em = world.EntityManager;
                em.CreateEntity(typeof(GameReady));
                var time = em.CreateEntity(typeof(NetworkTime));
                uint tick = 100;
                void Tick() => em.SetComponentData(time, new NetworkTime { ServerTick = new NetworkTick(++tick) });
                Tick();
                var tun = em.CreateEntity(typeof(GameTuning));
                em.SetComponentData(tun, new GameTuning { PedDensity = 1, PedFullRadius = 20, PedRowRadius = 40 });
                var rowPrefab = em.CreateEntity(typeof(Prefab), typeof(PedRow));
                var fullPrefab = em.CreateEntity(typeof(Prefab), typeof(PedWalker), typeof(LocalTransform), typeof(RagdollCharacter), typeof(ThirdPersonCharacterControl));
                var gp = em.CreateEntity(typeof(GamePrefabs));
                em.SetComponentData(gp, new GamePrefabs { PedRow = rowPrefab, PedFull = fullPrefab });
                // the spawner as baked from GameAssets: the fallback Ped and one PedLookPrefab per look of the set
                Entity Visual(int look)
                {
                    var e = em.CreateEntity(typeof(Prefab), typeof(PedAnim), typeof(LocalTransform), typeof(LookMark));
                    em.SetComponentData(e, new LookMark { Look = look });
                    return e;
                }
                var spawner = em.CreateEntity(typeof(PedSpawner));
                em.SetComponentData(spawner, new PedSpawner { Ped = Visual(-1) });
                em.AddBuffer<PedLookPrefab>(spawner);
                for (int i = 0; i < count; i++)
                {
                    var near = Visual(i);
                    em.GetBuffer<PedLookPrefab>(spawner).Add(new PedLookPrefab { Near = near, Static = Entity.Null });
                }
                // the local player: PedSystem's "player near" and CharacterVisualSystem's viewer
                var player = em.CreateEntity(typeof(PlayerTag), typeof(LocalTransform), typeof(PlayerSeat), typeof(GhostOwnerIsLocal));
                var far = new float3(1e5f, 0, 1e5f);
                void Put(float3 p) => em.SetComponentData(player, LocalTransform.FromPosition(p));
                Put(far);

                var peds = world.GetOrCreateSystemManaged<PedSystem>();
                var visuals = world.GetOrCreateSystemManaged<CharacterVisualSystem>();
                void PedFrames(int n) { for (int f = 0; f < n; f++) { Tick(); peds.Update(); } }
                var rowQ = em.CreateEntityQuery(typeof(PedRow));
                var fullQ = em.CreateEntityQuery(typeof(PedWalker));
                for (int k = 0; k < 400 && rowQ.CalculateEntityCount() < N; k++) PedFrames(15);
                Assert.AreEqual(N, rowQ.CalculateEntityCount(), "PedSystem spawned the crowd");

                int LookOfVisual(Entity owner)
                {
                    Assert.IsTrue(em.HasComponent<VisualOf>(owner), "visual made");
                    return em.GetComponentData<LookMark>(em.GetComponentData<VisualOf>(owner).Visual).Look;
                }
                float3 RowPos(PedRow r) { Lanes.PedPose(r.Block, Lanes.S(r.S0, r.Tick0, r.Speed, tick), out var p, out _); return p; }
                Entity RowOf(int pid)
                {
                    using var es = rowQ.ToEntityArray(Allocator.Temp);
                    foreach (var e in es) if (em.GetComponentData<PedRow>(e).Pid == pid) return e;
                    return Entity.Null;
                }

                // ---- rows: every ped gets its visual 3 times (the viewer walks up to it, then leaves: visual dropped)
                var lookOf = new Dictionary<int, int>();
                for (int pass = 0; pass < 3; pass++)
                {
                    Put(far); Tick(); visuals.Update();
                    Assert.AreEqual(0, em.CreateEntityQuery(typeof(PedRow), typeof(VisualOf)).CalculateEntityCount(), "pass " + pass + ": visuals dropped");
                    using var rows = rowQ.ToEntityArray(Allocator.Temp);
                    var seen = new HashSet<int>();
                    foreach (var r in rows)
                    {
                        if (!em.HasComponent<VisualOf>(r))
                        {
                            Put(RowPos(em.GetComponentData<PedRow>(r)));
                            for (int f = 0; f < 30 && !em.HasComponent<VisualOf>(r); f++) visuals.Update();
                        }
                        var row = em.GetComponentData<PedRow>(r);
                        int look = LookOfVisual(r);
                        Assert.That(look, Is.InRange(0, count - 1), $"ped {row.Pid}: a Synty look, not the fallback");
                        if (lookOf.TryGetValue(row.Pid, out var was)) Assert.AreEqual(was, look, $"ped {row.Pid}: same look on visual {pass + 1}");
                        lookOf[row.Pid] = look;
                        seen.Add(row.Pid);
                    }
                    Assert.AreEqual(N, seen.Count, "pass " + pass + ": every ped got a visual");
                }
                var hits = new int[count];
                foreach (var kv in lookOf) hits[kv.Value]++;
                Debug.Log($"[ArtLookTests] looks over {N} peds: {string.Join(",", hits)}");
                for (int i = 0; i < count; i++)
                    Assert.That(hits[i] / (float)N, Is.InRange(0.08f, 0.30f), $"look {i}: {hits[i]} of {N} peds ({string.Join(",", hits)})");

                // ---- row -> full ghost -> row (PedSystem's own promotion / demotion), visual made by CharacterVisualSystem each time
                var tested = 0;
                foreach (var pid in lookOf.Keys.OrderBy(p => p).Where((_, i) => i % 97 == 0).ToList())
                {
                    var r = RowOf(pid);
                    Assert.AreNotEqual(Entity.Null, r, $"ped {pid} is a row");
                    Put(RowPos(em.GetComponentData<PedRow>(r)));
                    PedFrames(15);
                    Entity full = Entity.Null;
                    using (var fs = fullQ.ToEntityArray(Allocator.Temp))
                        foreach (var e in fs) if (em.GetComponentData<PedWalker>(e).Pid == pid) full = e;
                    Assert.AreNotEqual(Entity.Null, full, $"ped {pid} promoted to a full ghost");
                    Assert.AreEqual(Entity.Null, RowOf(pid), $"ped {pid}: row gone");
                    visuals.Update();
                    Assert.AreEqual(lookOf[pid], LookOfVisual(full), $"ped {pid}: full ghost wears its row look");

                    Put(far);
                    bool Ghost() => em.Exists(full) && em.HasComponent<PedWalker>(full);   // destroyed: only its cleanup shell (VisualOf) is left
                    for (int k = 0; k < 12 && Ghost(); k++) PedFrames(15);
                    Assert.IsFalse(Ghost(), $"ped {pid} demoted");
                    visuals.Update();   // full ghost gone: its visual goes
                    Assert.IsFalse(em.Exists(full), $"ped {pid}: full ghost visual cleaned up");
                    r = RowOf(pid);
                    Assert.AreNotEqual(Entity.Null, r, $"ped {pid} back as a row");
                    Put(RowPos(em.GetComponentData<PedRow>(r)));
                    for (int f = 0; f < 30 && !em.HasComponent<VisualOf>(r); f++) visuals.Update();
                    Assert.AreEqual(lookOf[pid], LookOfVisual(r), $"ped {pid}: row again, same look");
                    Put(far); PedFrames(15); visuals.Update();
                    tested++;
                }
                Assert.GreaterOrEqual(tested, 10, "peds taken through row -> full -> row");
                Debug.Log($"[ArtLookTests] {tested} peds row -> full -> row kept their look");
            }
            finally { ViceArgs.Peds = pedsWas; ViceArgs.Lab = labWas; PedSystem.NextPid = pidWas; }
        }

        /// Ticket #12: every car model id (TrafficRow.Color / ViceCar.Color: 0 sedan .. 5 taxi, 6 police) draws a Synty
        /// POLYGON City car, not the CarBox, on the chassis box with the pack's proportions: as long as the box (15 %), width
        /// within 25 %, footprint centred (x, z within 15 %), wheels on the ground (model bottom CarRide under the chassis centre,
        /// within 15 % of the half height), real car height (1.1-2.1 m: not squashed to the 0.9 m collider).
        [Test]
        public void CarModelsFitTheChassis()
        {
            var h = VehicleHandling.ArcadeSedan.HalfExtents;
            string[] want = { "Sedan", "Small", "Medium", "Muscle", "Van", "Taxi", "Police" };
            var seen = new HashSet<Mesh>();
            for (byte m = 0; m < want.Length; m++)
            {
                var mesh = VisualAssets.CarModelMesh(m);
                Assert.IsNotNull(mesh, $"model {m}: no mesh");
                Assert.AreNotEqual("CarBox", mesh.name, $"model {m} is the box");
                StringAssert.Contains("SM_Veh_Car_" + want[m] + "_01", mesh.name, $"model {m}");
                Assert.IsTrue(seen.Add(mesh), $"model {m} shares a mesh with another model");
                var b = mesh.bounds;
                string at = $"model {m} {mesh.name}: bounds {b} vs half extents {h}";
                Assert.AreEqual(h.x, b.extents.x, 0.25f * h.x, "width " + at);
                Assert.AreEqual(h.z, b.extents.z, 0.15f * h.z, "length " + at);
                Assert.AreEqual(0f, b.center.x, 0.15f * h.x, "centre x " + at);
                Assert.AreEqual(0f, b.center.z, 0.15f * h.z, "centre z " + at);
                Assert.AreEqual(-Lanes.CarRide, b.min.y, 0.15f * h.y, "ground " + at);
                Assert.That(b.size.y, Is.InRange(1.1f, 2.1f), "height " + at);
            }
            Assert.AreEqual(VisualAssets.CarModelMesh(GameLoopRules.PoliceColor), VisualAssets.CarModelMesh(6), "patrol car colour draws the police model");
        }

            /// Ticket #17: each ViceLife.ActorKind wears its own Synty look. Real path: the real look set's entries in the table
        /// order the baker writes (PedLooks.Entries, roles from each prefab's mesh), CharacterVisualSystem making the visual of
        /// every character. 1000 ids per kind, two ways: the host (Life's Actor on the body) and a remote client (only the
        /// replicated PedWalker.Look byte and ghost id). Cop -> only Male_Police / Female_Police (both used), Detective -> the
        /// suit, Gang -> Male_Jacket / Male_Hoodie (both used) with the one gang tint, Ped -> never a police mesh (every
        /// civilian look used); cops and the detective are not tinted.
        [Test]
        public void ActorKindPicksItsLook()
        {
            var set = LoadSet();
            var entries = PedLooks.Entries(set);
            string MeshOf(int look) => entries[look].Near.GetComponentInChildren<SkinnedMeshRenderer>(true).sharedMesh.name;
            var police = new[] { "Character_Male_Police", "Character_Female_Police" };
            var gangLooks = new[] { "Character_Male_Jacket", "Character_Male_Hoodie" };
            var tableMeshes = Enumerable.Range(0, entries.Count).Select(MeshOf).ToList();
            foreach (var m in police) Assert.Contains(m, tableMeshes, "look set has the police mesh " + m);
            for (int i = 0; i < entries.Count; i++)
                Assert.IsNotNull(entries[i].Static, MeshOf(i) + ": far prefab");
            foreach (var p in set.PoliceStatic)
                Assert.IsTrue(police.Any(m => p.GetComponent<MeshFilter>().sharedMesh.name == m + PedLookSet.PoseSuffix), p.name + ": far police pose");
            var civil = tableMeshes.Where(m => !police.Contains(m)).Distinct().ToList();

            // a material-mesh marker so Tints.Apply writes PedTint on the stand-in visual (Entities Graphics is not referenced here)
            var mmi = System.Type.GetType("Unity.Rendering.MaterialMeshInfo, Unity.Entities.Graphics", true);
            var mmiType = ComponentType.FromTypeIndex(TypeManager.GetTypeIndex(mmi));

            using var world = new World("ArtLookKinds", WorldFlags.GameServer);
            var em = world.EntityManager;
            em.CreateEntity(typeof(GameReady));
            var spawner = em.CreateEntity(typeof(PedSpawner));
            Entity Visual(int look)
            {
                var e = em.CreateEntity(typeof(Prefab), typeof(PedAnim), typeof(LocalTransform), typeof(LookMark));
                em.AddComponent(e, mmiType);
                em.SetComponentData(e, new LookMark { Look = look });
                return e;
            }
            em.SetComponentData(spawner, new PedSpawner { Ped = Visual(-1) });
            em.AddBuffer<PedLookPrefab>(spawner);
            for (int i = 0; i < entries.Count; i++)
            {
                var v = Visual(i);
                em.GetBuffer<PedLookPrefab>(spawner).Add(new PedLookPrefab { Near = v, Static = Entity.Null, Role = entries[i].Role });
            }
            var visuals = world.GetOrCreateSystemManaged<CharacterVisualSystem>();

            const int N = 1000;
            var kinds = new[] { ViceLife.ActorKind.Ped, ViceLife.ActorKind.Cop, ViceLife.ActorKind.Detective, ViceLife.ActorKind.Gang };
            byte LookByte(ViceLife.ActorKind k, int id) => k switch
            {
                ViceLife.ActorKind.Cop => ViceLife.LifeKinds.LookCop,
                ViceLife.ActorKind.Detective => ViceLife.LifeKinds.LookDetective,
                ViceLife.ActorKind.Gang => ViceLife.LifeKinds.LookGang,
                _ => (byte)(id % 8),   // ambient pedestrians: 0..7
            };
            var made = new List<(ViceLife.ActorKind kind, bool host, Entity ch)>();
            foreach (var kind in kinds)
                foreach (var host in new[] { true, false })
                    for (int id = 0; id < N; id++)
                    {
                        var ch = em.CreateEntity(typeof(RagdollCharacter), typeof(LocalTransform), typeof(ThirdPersonCharacterControl), typeof(PedWalker), typeof(GhostInstance));
                        em.SetComponentData(ch, new PedWalker { Look = LookByte(kind, id), Pid = 1000 + id });
                        em.SetComponentData(ch, new GhostInstance { ghostId = 1 + id, ghostType = 0 });
                        if (host)
                        {
                            em.AddComponentData(ch, new ViceLife.Actor { Kind = kind });
                            em.AddComponentData(ch, new ViceLife.Pid { Value = 1000 + id });
                            if (kind == ViceLife.ActorKind.Ped) em.SetComponentData(ch, new PedWalker { Look = (byte)(id % 256), Pid = 1000 + id });   // host: Actor decides
                        }
                        made.Add((kind, host, ch));
                    }
            visuals.Update();

            var white = new float4(1, 1, 1, 1);
            var gangTint = Tints.For(ViceLife.ActorKind.Gang);
            Assert.AreNotEqual(white, gangTint, "gang keeps a shared colour");
            foreach (var kind in kinds)
                foreach (var host in new[] { true, false })
                {
                    var hits = new Dictionary<string, int>();
                    foreach (var (k, h, ch) in made)
                    {
                        if (k != kind || h != host) continue;
                        Assert.IsTrue(em.HasComponent<VisualOf>(ch), $"{kind} host={host}: visual made");
                        var vis = em.GetComponentData<VisualOf>(ch).Visual;
                        int look = em.GetComponentData<LookMark>(vis).Look;
                        Assert.That(look, Is.InRange(0, entries.Count - 1), $"{kind} host={host}: a Synty look, not the fallback");
                        var mesh = MeshOf(look);
                        hits[mesh] = hits.TryGetValue(mesh, out var n) ? n + 1 : 1;
                        var tint = em.HasComponent<PedTint>(vis) ? em.GetComponentData<PedTint>(vis).Value : white;
                        switch (kind)
                        {
                            case ViceLife.ActorKind.Cop:
                                Assert.Contains(mesh, police, $"cop host={host} wears {mesh}");
                                Assert.AreEqual(white, tint, "cop untinted"); break;
                            case ViceLife.ActorKind.Detective:
                                Assert.AreEqual("Character_BusinessMan_Suit", mesh, $"detective host={host}");
                                Assert.AreEqual(white, tint, "detective untinted"); break;
                            case ViceLife.ActorKind.Gang:
                                Assert.Contains(mesh, gangLooks, $"gang host={host} wears {mesh}");
                                Assert.AreEqual(gangTint, tint, "gang: the one gang colour"); break;
                            default:
                                Assert.IsFalse(police.Contains(mesh), $"ped host={host} wears police {mesh}");
                                Assert.AreEqual(white, tint, "civilian untinted"); break;
                        }
                    }
                    Debug.Log($"[ArtLookTests] {kind} host={host}: {string.Join(", ", hits.Select(kv => kv.Key + "=" + kv.Value))}");
                    if (kind == ViceLife.ActorKind.Cop) foreach (var m in police) Assert.Greater(hits.GetValueOrDefault(m), N / 4, $"cop host={host}: {m} used");
                    if (kind == ViceLife.ActorKind.Gang) foreach (var m in gangLooks) Assert.Greater(hits.GetValueOrDefault(m), N / 4, $"gang host={host}: {m} used");
                    if (kind == ViceLife.ActorKind.Ped) foreach (var m in civil) Assert.IsTrue(hits.ContainsKey(m), $"ped host={host}: civilian look {m} used");
                }
        }
    }
}
