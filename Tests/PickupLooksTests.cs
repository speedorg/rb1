using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Vice.Tests
{
    /// Weapon pickups, ammo and hidden packages show Synty models (committed copies in Assets/Vice), not cubes.
    public class PickupLooksTests
    {
        [Test]
        public void EveryPickupHasACommittedModel()
        {
            var looks = Resources.Load<PickupLooks>("PickupLooks");
            Assert.NotNull(looks, "Resources/PickupLooks.asset");
            foreach (var (name, go) in new[] { ("Pistol", looks.Pistol), ("Rifle", looks.Rifle), ("Launcher", looks.Launcher), ("Ammo", looks.Ammo), ("Package", looks.Package) })
            {
                Assert.NotNull(go, name + " look missing");
                var path = AssetDatabase.GetAssetPath(go);
                StringAssert.StartsWith("Assets/Vice/", path, name + ": a committed asset, never a machine's Assets/Synty import");
                foreach (var mf in go.GetComponentsInChildren<MeshFilter>(true))
                {
                    var mp = AssetDatabase.GetAssetPath(mf.sharedMesh);   // the launcher is the held-gun look: built-in cylinder (no owned Synty launcher)
                    Assert.IsTrue(mp.StartsWith("Assets/Vice/") || mp.StartsWith("Library/unity default resources"), $"{name}: mesh {mf.name} from {mp}");
                }
                var view = PickupLooks.Make(go, 1f, name, Vector3.one, Color.white);
                try
                {
                    Assert.IsEmpty(view.GetComponentsInChildren<Collider>(), name + ": view has no colliders");
                    var rs = view.GetComponentsInChildren<MeshRenderer>();
                    Assert.IsNotEmpty(rs, name + ": renders a model");
                    var b = rs[0].bounds; foreach (var r in rs) b.Encapsulate(r.bounds);
                    Assert.Less(b.center.magnitude, 0.01f, name + ": model centred so it spins in place");
                }
                finally { Object.DestroyImmediate(view); }
            }
        }
    }
}
