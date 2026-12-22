using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace Vice.Tests
{
    /// Traffic cars come in 8 paints (all Synty cars were one blue): the colour byte picks model (% 6) and paint (/ 6), never
    /// the police byte; each civilian paint draws an atlas whose body swatch has that colour.
    public class CarPaintTests
    {
        [Test]
        public void TrafficCarsHaveManyPaints()
        {
            var combos = new HashSet<(int, int)>();
            for (int id = 0; id < 1000; id++)
            {
                byte c = VisualAssets.CarColor(id);
                Assert.AreNotEqual(GameLoopRules.PoliceColor, c, $"id {id} is a police car");
                combos.Add((VisualAssets.ModelOf(c), VisualAssets.PaintOf(c)));
            }
            Assert.GreaterOrEqual(combos.Count, 5 * VisualAssets.Paints.Length, "civilian models x paints");
            Assert.AreEqual(0, VisualAssets.PaintOf(GameLoopRules.PoliceColor), "police keeps its own paint");

            var mats = VisualAssets.Array.MaterialReferences;
            var seen = new HashSet<Texture>();
            for (int p = 0; p < VisualAssets.Paints.Length; p++)
            {
                byte c = (byte)(6 * p + 1);   // small car in paint p (6 itself is the police byte)
                var info = VisualAssets.CarInfo(c);
                var mat = mats[Unity.Rendering.MaterialMeshInfo.StaticIndexToArrayIndex(info.Material)].Value;
                var tex = (Texture2D)mat.mainTexture;
                Assert.IsTrue(seen.Add(tex), $"paint {p} shares its atlas");
                if (p == 0) continue;
                var probe = VisualAssets.PaintAtlas(Resources.Load<Texture2D>("Vehicles/PolygonCity_01_A"), VisualAssets.Paints[p], keepReadable: true);
                Color px = probe.GetPixel(432, 88);   // the body swatch
                Object.DestroyImmediate(probe);
                var want = VisualAssets.Paints[p];   // same hue, the swatch's own shading
                Color.RGBToHSV(px, out float h1, out float s1, out _); Color.RGBToHSV(want, out float h2, out float s2, out _);
                if (s2 > 0.2f) Assert.Less(Mathf.Min(Mathf.Abs(h1 - h2), 1f - Mathf.Abs(h1 - h2)), 0.05f, $"paint {p}: swatch {px} vs {want}");
                else Assert.Less(s1, 0.25f, $"paint {p} (grey): swatch {px}");
            }
        }
    }
}
