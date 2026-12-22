using System;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Vice.Tests
{
    /// Ticket #13: city street furniture comes from the Synty POLYGON City kit.
    public class CityKitTests
    {
        /// Per-cell cost of the POLYGON City town (2026-12-09, Synty buildings + street props, density 1), measured once with
        /// CityKit.Measure on its committed `Town.unity`: tris = LOD0 triangles without buildings, draws, buildingTris.
        /// (Before: the #13 generator's box town, main f6a0403.)
        const string BaselinePath = "Assets/Vice/Tests/CityKitBaseline.json";

        [Serializable]
        public class Baseline { public long[] tris; public int[] draws; public long[] buildingTris; }

        [Test]
        public void PropCatalogResolves()
        {
            Assert.GreaterOrEqual(CityKit.Catalog.Length, 9);
            float farMin = new CitySplitter.Options().FarMinSize;
            foreach (CityKit.Kind kind in Enum.GetValues(typeof(CityKit.Kind)))
                Assert.IsTrue(Array.Exists(CityKit.Catalog, e => e.Kind == kind), $"no catalog prop for {kind}");
            var town = EditorSceneManager.OpenScene(CityGen.AuthoringScene, OpenSceneMode.Additive);
            try
            {
                // a scratch root in the town scene (closed unsaved): the props spawned there are not the town's
                var parent = new GameObject("CityKitTests").transform;
                SceneManager.MoveGameObjectToScene(parent.gameObject, town);
                var townProps = Array.Find(town.GetRootGameObjects(), g => g.name == "Props");
                Assert.IsNotNull(townProps, "town has no Props root");
                foreach (var e in CityKit.Catalog)
                {
                    Assert.That(e.Path, Does.StartWith(CityKit.Kit), e.Path + ": committed copy, never the per-machine Assets/Synty import (#75)");
                    var prefab = CityKit.Load(e);
                    Assert.IsNotNull(prefab, $"{e.Path} does not load");
                    var mfs = prefab.GetComponentsInChildren<MeshFilter>(true);
                    Assert.IsTrue(mfs.Length > 0 && Array.TrueForAll(mfs, mf => mf.sharedMesh != null), $"{e.Path}: missing mesh");
                    var hull = KitHull(prefab, e.Path);

                    // the generator's own placement path, at the origin: the real collider components
                    var g = CityKit.Spawn(e, Vector3.zero, 0f, parent, CityKit.Material(), out int nCol);
                    var cols = CheckColliders(g, e.Path);
                    Assert.AreEqual(nCol, cols.Length, $"{e.Path}: collider count");
                    var u = cols[0].bounds;
                    foreach (var c in cols) u.Encapsulate(c.bounds);
                    // the boxes are the kit's own collision (not shrunk to pass the size check)
                    Assert.IsTrue(Covers(u, hull), $"{e.Path}: boxes {u} do not cover the kit collider {hull}");
                    // far sections keep no props: every prop stays under the splitter's far size
                    var rb = g.GetComponentInChildren<Renderer>().bounds;
                    foreach (var r in g.GetComponentsInChildren<Renderer>()) rb.Encapsulate(r.bounds);
                    Assert.Less(Mathf.Max(rb.size.x, Mathf.Max(rb.size.y, rb.size.z)), farMin, $"{e.Path} would go to the far section");

                    // and every catalog prop is in the committed town with the same real box colliders
                    int placed = 0;
                    foreach (Transform t in townProps.transform)
                    {
                        if (t.name != "P_" + prefab.name) continue;
                        placed++;
                        Assert.AreEqual(nCol, CheckColliders(t.gameObject, t.name).Length, $"{t.name}: collider count");
                    }
                    Assert.Greater(placed, 0, $"{e.Path} is listed but the town has none");
                }
            }
            finally
            {
                EditorSceneManager.CloseScene(town, true);
            }
        }

        /// Box colliders only, at least one, each at most 2 x 7 x 2 m in world size.
        static Collider[] CheckColliders(GameObject g, string what)
        {
            var cols = g.GetComponentsInChildren<Collider>(true);
            Assert.Greater(cols.Length, 0, $"{what}: no collider");
            foreach (var c in cols)
            {
                Assert.IsInstanceOf<BoxCollider>(c, $"{what}: non-box collider {c.GetType().Name}");
                var s = Vector3.Scale(((BoxCollider)c).size, c.transform.lossyScale);
                s = new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
                var r = c.transform.rotation.eulerAngles.y;
                if (Mathf.Abs(Mathf.DeltaAngle(r, 90f)) < 1f || Mathf.Abs(Mathf.DeltaAngle(r, 270f)) < 1f) s = new Vector3(s.z, s.y, s.x);
                Assert.IsTrue(s.x > 0 && s.y > 0 && s.z > 0 && s.x <= 2f + 1e-3f && s.y <= 7f + 1e-3f && s.z <= 2f + 1e-3f, $"{what}: box {s} larger than 2 x 7 x 2");
            }
            return cols;
        }

        /// World bounds (prefab at the origin) of the kit prefab's own MeshColliders.
        static Bounds KitHull(GameObject prefab, string what)
        {
            var mcs = prefab.GetComponentsInChildren<MeshCollider>(true);
            Assert.Greater(mcs.Length, 0, $"{what}: the kit prefab has no collider");
            var toRoot = prefab.transform.worldToLocalMatrix;
            Bounds w = default; bool any = false;
            foreach (var mc in mcs)
            {
                if (mc.sharedMesh == null) continue;
                var b = mc.sharedMesh.bounds; var m = toRoot * mc.transform.localToWorldMatrix;
                for (int i = 0; i < 8; i++)
                {
                    var q = m.MultiplyPoint3x4(new Vector3((i & 1) != 0 ? b.max.x : b.min.x, (i & 2) != 0 ? b.max.y : b.min.y, (i & 4) != 0 ? b.max.z : b.min.z));
                    if (!any) { w = new Bounds(q, Vector3.zero); any = true; } else w.Encapsulate(q);
                }
            }
            return w;
        }

        static bool Covers(Bounds outer, Bounds inner)
        {
            const float eps = 0.01f;
            return outer.min.x <= inner.min.x + eps && outer.min.y <= inner.min.y + eps && outer.min.z <= inner.min.z + eps
                && outer.max.x >= inner.max.x - eps && outer.max.y >= inner.max.y - eps && outer.max.z >= inner.max.z - eps;
        }

        [Test]
        public void PropBudgetPerCell()
        {
            var baseline = JsonUtility.FromJson<Baseline>(File.ReadAllText(BaselinePath));
            int n = CityLayout.Cells * CityLayout.Cells;
            Assert.AreEqual(n, baseline.tris.Length);
            var scene = EditorSceneManager.OpenScene(CityGen.AuthoringScene, OpenSceneMode.Additive);
            try
            {
                var cost = CityKit.Measure(scene);
                int props = 0, cells = 0;
                long tOld = 0, tNew = 0;
                for (int c = 0; c < n; c++)
                {
                    // buildings are Synty pieces since 2026-12-09 (owner order, #18 / #26): the prop budget leaves them out
                    long nb = cost.Tris[c] - cost.BuildingTris[c];
                    Assert.LessOrEqual(nb, baseline.tris[c] * 1.25, $"cell {c}: non-building LOD0 tris {nb} > 1.25 x {baseline.tris[c]}");
                    Assert.LessOrEqual(cost.Draws(c), baseline.draws[c] * 1.5, $"cell {c}: draws {cost.Draws(c)} > 1.5 x {baseline.draws[c]}");
                    props += cost.Props[c];
                    if (cost.Props[c] > 0) cells++;
                    tOld += baseline.tris[c]; tNew += cost.Tris[c];
                }
                Debug.Log($"[CityKitTests] kit props {props} in {cells} cells, LOD0 tris {tNew} vs old {tOld} ({(double)tNew / tOld:0.000}x)");
                Assert.Greater(props, 100, "the town has (almost) no Synty kit props");
                // the placed props are static kit props with box colliders only
                var root = Array.Find(scene.GetRootGameObjects(), g => g.name == "Props");
                Assert.IsNotNull(root);
                foreach (Transform t in root.transform)
                {
                    Assert.IsTrue(CityKit.IsKitProp(t.gameObject), $"{t.name} is not a kit prop");
                    Assert.IsTrue(t.gameObject.isStatic, $"{t.name} not static");
                    var cols = t.GetComponentsInChildren<Collider>(true);
                    Assert.Greater(cols.Length, 0, $"{t.name} has no collider");
                    Assert.IsTrue(Array.TrueForAll(cols, x => x is BoxCollider), $"{t.name} has a non-box collider");
                    foreach (BoxCollider bc in cols)
                    {
                        var s = Vector3.Scale(bc.size, bc.transform.lossyScale);
                        Assert.IsTrue(s.x <= 2f + 1e-3f && s.y <= 7f + 1e-3f && s.z <= 2f + 1e-3f, $"{t.name}: box {s} larger than 2 x 7 x 2");
                    }
                }
            }
            finally { EditorSceneManager.CloseScene(scene, true); }
        }
    }
}
