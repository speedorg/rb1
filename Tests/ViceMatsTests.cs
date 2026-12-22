using NUnit.Framework;
using UnityEngine;

namespace Vice.Tests
{
    /// Code-built materials come from the Resources/ViceMats assets (a build keeps their shaders and variants), never a
    /// shader found by name or CreatePrimitive's default material (magenta in build 200).
    public class ViceMatsTests
    {
        [Test]
        public void CodeMaterialsUseShippedAssets()
        {
            var lit = Resources.Load<Material>("ViceMats/Lit");
            var fx = Resources.Load<Material>("ViceMats/ParticlesUnlit");
            Assert.IsNotNull(lit); Assert.IsNotNull(fx);
            Assert.AreEqual("Universal Render Pipeline/Lit", lit.shader.name);
            Assert.AreEqual("Universal Render Pipeline/Particles/Unlit", fx.shader.name);
            Assert.IsNotNull(fx.GetTexture("_BaseMap"), "soft particle texture (square sprites without it)");
            Assert.IsTrue(fx.enableInstancing, "instancing on: keeps the particle instancing variants in a build");
            var m = ViceMats.Lit(Color.yellow);
            Assert.AreEqual(lit.shader, m.shader); Assert.AreEqual(Color.yellow, m.color);
            var p = ViceMats.Particles(Color.red);
            Assert.AreEqual(fx.shader, p.shader); Assert.AreEqual(fx.GetTexture("_BaseMap"), p.GetTexture("_BaseMap"));
            var go = ViceMats.Prim(PrimitiveType.Cube, Color.green);
            try { Assert.AreEqual(lit.shader, go.GetComponent<MeshRenderer>().sharedMaterial.shader); }
            finally { Object.DestroyImmediate(go); }
        }
    }
}
