using NUnit.Framework;
using Rukhanka;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Vice.Tests
{
    /// #75: every ped look (and the player) bakes a humanoid rig that maps all 12 ragdoll bodies. The #57 cause was a GUID
    /// clash: Assets/Vice/Art/Player/Characters.fbx and PolygonCity_01_A.png (committed copies) had the same GUIDs as the
    /// git-excluded Synty originals, so Unity reassigned one or both per machine and import order; where the committed GUID
    /// went away the ped prefabs lost their avatar (non-human hierarchy rig, no handoff) and their texture.
    /// #57: HandoffMap.Get on a rig it cannot fully map (humanoid table pointing past the rig's bones, or no humanoid data)
    /// returns Bone = -1 for the missing bodies instead of throwing IndexOutOfRange every frame.
    public class HandoffMapTests
    {
        static BlobAssetReference<RigDefinitionBlob> MakeRig(uint hashSeed, bool human)
        {
            var bb = new BlobBuilder(Allocator.Temp);
            ref var r = ref bb.ConstructRoot<RigDefinitionBlob>();
            r.hash = new Unity.Entities.Hash128(hashSeed, 0x57u, 0xBADu, 0x5EEDu);
            // 3 bones: hips -> spine -> head (fewer bones than RigDef.BodyCount)
            var bones = bb.Allocate(ref r.bones, 3);
            for (int i = 0; i < 3; i++)
                bones[i] = new RigBoneInfo { parentBoneIndex = i - 1, refPose = new BoneTransform { pos = new float3(0, i == 0 ? 1f : 0.3f, 0), rot = quaternion.identity, scale = 1f } };
            if (human)
            {
                ref var hd = ref bb.Allocate(ref r.humanData);
                var hb = bb.Allocate(ref hd.humanBoneToSkeletonBoneIndices, (int)HumanBodyBones.LastBone);
                for (int i = 0; i < hb.Length; i++) hb[i] = -1;
                hb[(int)HumanBodyBones.Hips] = 0;
                hb[(int)HumanBodyBones.Spine] = 1;
                hb[(int)HumanBodyBones.Head] = 2;
                hb[(int)HumanBodyBones.LeftUpperArm] = 7;   // points past the rig's bones
                hb[(int)HumanBodyBones.RightUpperLeg] = 40; // points past the rig's bones
            }
            var rv = bb.CreateBlobAssetReference<RigDefinitionBlob>(Allocator.Persistent);
            bb.Dispose();
            return rv;
        }

        [Test]
        public void ShortRigGetsNoMapping()
        {
            var shortRig = MakeRig((uint)System.Environment.TickCount, true);
            var noHuman = MakeRig((uint)System.Environment.TickCount + 1, false);
            try
            {
                HandoffMap m = null;
                Assert.DoesNotThrow(() => m = HandoffMap.Get(shortRig));
                Assert.NotNull(m);
                Assert.AreEqual(RigDef.BodyCount, m.Bone.Length);
                Assert.AreEqual(0, m.Bone[RigDef.Pelvis], "hips map to bone 0");
                Assert.AreEqual(2, m.Bone[RigDef.Head], "head maps to bone 2");
                for (int i = 0; i < RigDef.BodyCount; i++)
                    Assert.That(m.Bone[i], Is.InRange(-1, 2), $"body {i} indexes past the rig's 3 bones");
                Assert.AreEqual(-1, m.Bone[RigDef.UpperArmL], "left upper arm (table points past the bones) -> -1");
                Assert.AreEqual(-1, m.Bone[10], "right upper leg (table points past the bones) -> -1");
                Assert.AreEqual(-1, m.Bone[RigDef.ForearmL], "left forearm (unmapped) -> -1");

                HandoffMap m2 = null;
                Assert.DoesNotThrow(() => m2 = HandoffMap.Get(noHuman));
                Assert.NotNull(m2);
                for (int i = 0; i < RigDef.BodyCount; i++) Assert.AreEqual(-1, m2.Bone[i], $"no humanoid data: body {i} -> -1");

                Assert.AreSame(m, HandoffMap.Get(shortRig), "map cached: built (and warned) once per rig");
            }
            finally
            {
                shortRig.Dispose();
                noHuman.Dispose();
            }
        }

        [Test]
        public void EveryPedLookMaps()
        {
            var asm = typeof(Baker<>).Assembly;
            var bu = asm.GetType("Unity.Entities.BakingUtility");
            var bst = asm.GetType("Unity.Entities.BakingSettings");
            var bake = bu.GetMethod("BakeGameObjects", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
                new[] { typeof(World), typeof(GameObject[]), bst }, null);
            Assert.NotNull(bake, "Entities BakingUtility.BakeGameObjects (internal) not found");
            int rigs = 0;
            foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets/Vice/Art" }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                var rda = go.GetComponent<Rukhanka.Hybrid.RigDefinitionAuthoring>();
                if (rda == null) continue;
                Assert.NotNull(rda.avatar, $"{path}: avatar reference is missing (GUID clash or missing import)");
                Assert.IsTrue(rda.avatar.isHuman && rda.avatar.isValid, $"{path}: avatar {rda.avatar.name} is not a valid humanoid");
                var w = new World("EveryPedLookMaps");
                var store = new BlobAssetStore(128);
                var inst = Object.Instantiate(go);
                try
                {
                    var settings = System.Activator.CreateInstance(bst, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                        new object[] { System.Enum.ToObject(bu.GetNestedType("BakingFlags"), 0), store }, null);
                    bake.Invoke(null, new object[] { w, new[] { inst }, settings });
                    using var q = new EntityQueryBuilder(Allocator.Temp).WithAll<RigDefinitionComponent>()
                        .WithOptions(EntityQueryOptions.IncludePrefab | EntityQueryOptions.IncludeDisabledEntities).Build(w.EntityManager);
                    using var rdcs = q.ToComponentDataArray<RigDefinitionComponent>(Allocator.Temp);
                    Assert.AreEqual(1, rdcs.Length, $"{path}: one baked rig");
                    var rig = rdcs[0].rigBlob;
                    Assert.IsTrue(rig.Value.humanData.IsValid, $"{path}: baked rig has no humanoid data");
                    var map = HandoffMap.Get(rig);
                    Assert.IsTrue(map.Valid, $"{path}: rig cannot map every ragdoll body");
                    for (int i = 0; i < RigDef.BodyCount; i++)
                        Assert.That(map.Bone[i], Is.InRange(0, rig.Value.bones.Length - 1), $"{path}: body {i} unmapped");
                    rigs++;
                }
                finally
                {
                    Object.DestroyImmediate(inst);
                    w.Dispose();
                    store.Dispose();
                }
            }
            Assert.GreaterOrEqual(rigs, 11, "Ped, 9 ped looks and the player");
        }

        [Test]
        public void CommittedAssetsKeepTheirGuids()
        {
            // a committed .meta whose GUID Unity gave to another asset (a clash with a git-excluded vendor copy) breaks every
            // reference to it on some machines only; the GUID in each Assets/Vice meta file must be the one Unity uses
            var bad = new System.Collections.Generic.List<string>();
            foreach (var meta in Directory.GetFiles("Assets/Vice", "*.meta", SearchOption.AllDirectories))
            {
                string guid = null;
                foreach (var line in File.ReadLines(meta))
                    if (line.StartsWith("guid: ")) { guid = line.Substring(6).Trim(); break; }
                var asset = meta.Substring(0, meta.Length - 5).Replace('\\', '/');
                var actual = AssetDatabase.AssetPathToGUID(asset);
                if (!string.IsNullOrEmpty(actual) && actual != guid) bad.Add($"{asset}: meta {guid}, Unity {actual}");
            }
            Assert.IsEmpty(bad, "GUID clashes:\n" + string.Join("\n", bad));
        }
    }
}
