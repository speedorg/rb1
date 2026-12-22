using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;

namespace Vice.Tests
{
    /// Ticket #25: the full-screen map (ViceMap): screen <-> world through its pan and zoom, and the click that sets the
    /// GPS waypoint snapped to the nearest street centre line (GameLoopHud.Waypoint, the goal the GPS line follows).
    public class MapTests
    {
        [TearDown]
        public void Clear() { GameLoopHud.HasWaypoint = false; GameLoopHud.Waypoint = default; }

        static ViceMap NewMap()
        {
            var m = new ViceMap();
            m.ViewSize = new Vector2(1920, 1080);
            m.Recenter(new float3(0, 0, 0));
            return m;
        }

        /// Night train 1 review: the map read spray garages from a key ("sprayGarages") the data never had: no spray pins.
        [Test]
        public void PinsCoverEveryShopAndSprayGarage()
        {
            var d = GameLoopData.Get;
            Assert.Greater(d.sprays.Length, 0, "gameloop.json has spray garages");
            Assert.Greater(d.shops.Length, 0, "gameloop.json has shops");
            var pins = new System.Collections.Generic.List<(float3, Color, float)>();
            ViceMap.AddPlaces(pins, d);
            int sprays = 0, shops = 0;
            foreach (var (_, c, _) in pins) { if (c == ViceMap.Spray) sprays++; else if (c == ViceMap.Shop) shops++; }
            Assert.AreEqual(d.sprays.Length, sprays, "one pin per spray garage");
            Assert.AreEqual(d.shops.Length, shops, "one pin per shop");
            Assert.AreEqual(d.hospitals.Length + d.policeStations.Length + d.shops.Length + d.sprays.Length, pins.Count);
        }

        [Test]
        public void ScreenWorldRoundTrip()
        {
            var probes = new[] { new float3(0, 0, 0), new float3(-450, 0, 450), new float3(450, 0, -450), new float3(123.4f, 0, -321.7f), new float3(-77, 0, 12) };
            var m = NewMap();
            // 3 zoom levels: out, default, in (wheel steps around a screen point, the real input path)
            var zooms = new[] { (new Vector2(300, 200), 0.4f), (new Vector2(960, 540), 1f), (new Vector2(1500, 900), 3.5f) };
            var pans = new[] { new Vector2(0, 0), new Vector2(-640, 275) };
            var seen = new System.Collections.Generic.HashSet<float>();
            foreach (var (at, f) in zooms)
            {
                m.Recenter(new float3(0, 0, 0));
                m.ZoomAt(at, f);
                seen.Add(m.Zoom);
                foreach (var pan in pans)
                {
                    m.Pan(pan);
                    foreach (var w in probes)
                    {
                        Vector2 s = m.WorldToMap(w);
                        float3 back = m.MapToWorld(s);
                        Assert.Less(math.distance(back.xz, w.xz), 0.5f, $"zoom {m.Zoom} pan {pan} world {w} -> {s} -> {back}");
                    }
                    // the map really moved: the town centre is not at the screen centre after a pan
                    if (pan != Vector2.zero) Assert.Greater(Vector2.Distance(m.WorldToMap(float3.zero), m.ViewSize * 0.5f), 1f);
                }
            }
            Assert.AreEqual(3, seen.Count, "three distinct zoom levels");
            // the zoom keeps the world point under the cursor in place
            m.Recenter(float3.zero);
            var cursor = new Vector2(1400, 300);
            var under = m.MapToWorld(cursor);
            m.ZoomAt(cursor, 2f);
            Assert.Less(math.distance(m.MapToWorld(cursor).xz, under.xz), 0.5f);
        }

        [Test]
        public void WaypointSnapsToStreet()
        {
            var m = NewMap();
            m.ZoomAt(new Vector2(960, 540), 1.3f);
            m.Pan(new Vector2(120, -80));
            float lo = TownLayout.Line(0), hi = TownLayout.Line(TownLayout.Blocks);
            // points inside blocks: centres, off-centre, near corners
            var inside = new[] { new float3(-375, 0, -375), new float3(75, 0, 75), new float3(-60, 0, 210), new float3(330, 0, -100), new float3(-280, 0, 390), new float3(140, 0, -440) };
            foreach (var w in inside)
            {
                GameLoopHud.HasWaypoint = false;
                m.Click(m.WorldToMap(w));
                Assert.IsTrue(GameLoopHud.HasWaypoint, $"click at {w} sets a waypoint");
                var p = GameLoopHud.Waypoint;
                bool onX = OnLine(p.x), onZ = OnLine(p.z);
                Assert.IsTrue(onX || onZ, $"waypoint {p} on a street centre line");
                Assert.IsTrue(p.x >= lo - 0.01f && p.x <= hi + 0.01f && p.z >= lo - 0.01f && p.z <= hi + 0.01f, $"waypoint {p} inside the town");
                float d = math.distance(p.xz, w.xz);
                Assert.LessOrEqual(d, 75.5f, $"waypoint {p} at most 75 m from the click {w}");
                // and it is the NEAREST centre line
                float best = float.MaxValue;
                for (int k = 0; k <= TownLayout.Blocks; k++)
                {
                    float c = TownLayout.Line(k);
                    best = math.min(best, math.min(math.abs(w.x - c), math.abs(w.z - c)));
                }
                Assert.AreEqual(best, d, 0.5f, $"click {w}: nearest street {best} m, waypoint {d} m");
                // the GPS goal follows the waypoint
                Assert.IsTrue(GameLoopHud.Goal(default, out var goal));
                Assert.Less(math.distance(goal.xz, p.xz), 0.01f);
                // a second click clears it
                m.Click(m.WorldToMap(w + new float3(5, 0, 5)));
                Assert.IsFalse(GameLoopHud.HasWaypoint, "second click clears the waypoint");
                Assert.IsFalse(GameLoopHud.Goal(default, out _));
            }
        }

        static bool OnLine(float v)
        {
            for (int k = 0; k <= TownLayout.Blocks; k++) if (math.abs(v - TownLayout.Line(k)) < 0.01f) return true;
            return false;
        }
    }
}
