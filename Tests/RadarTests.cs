using System.Collections.Generic;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;

namespace Vice.Tests
{
    /// Map S1: the HUD radar (MapView over MapAtlas) and the GPS on the traffic lane graph (LaneRouter, GpsSlot).
    public class RadarTests
    {
        static Color32 At(Texture2D t, float x, float z)
        {
            var uv = MapAtlas.ToUV(new float3(x, 0, z));
            return t.GetPixel((int)(uv.x * t.width), (int)(uv.y * t.height));
        }

        static bool IsBuilding(Color32 px) => !(Same(px, MapAtlas.Asphalt) || Same(px, MapAtlas.Lot) || Same(px, MapAtlas.Grass) || Same(px, MapAtlas.Sidewalk) || Same(px, MapAtlas.Park) || Same(px, MapAtlas.Shadow));

        /// Review item 5: parks and yards (lots CityGen left empty, an RNG draw) are not painted as buildings. The lot-grid
        /// rule painter (the S1 atlas) fails this; the atlas from the real footprints passes.
        [Test]
        public void ParksAndYardsAreNotBuilt()
        {
            var real = MapAtlas.LoadFootprints();
            Assert.IsNotNull(real);
            var empty = new List<float2>();
            var fp = new List<(float2 c, float h)>();
            for (int b = 0; b < Lanes.BlockCount; b++)
            {
                fp.Clear(); MapAtlas.Footprints(b, fp);
                foreach (var (c, h) in fp)
                {
                    bool covered = false;
                    foreach (var r in real) if (c.x > r.MinX - 1f && c.x < r.MaxX + 1f && c.y > r.MinZ - 1f && c.y < r.MaxZ + 1f) { covered = true; break; }
                    if (!covered) empty.Add(c);
                }
            }
            Assert.Greater(empty.Count, 100, "the rule grid has lots CityGen left empty (parks, yards)");
            var now = MapAtlas.Paint(1024, real, true);
            var rule = MapAtlas.Paint(1024, null, true);
            try
            {
                int ruleBuilt = 0, nowBuilt = 0;
                foreach (var c in empty) { if (IsBuilding(At(rule, c.x, c.y))) ruleBuilt++; if (IsBuilding(At(now, c.x, c.y))) nowBuilt++; }
                Assert.Greater(ruleBuilt, empty.Count / 2, "the S1 rule painter draws buildings on empty lots (the bug)");
                Assert.AreEqual(0, nowBuilt, $"{nowBuilt} of {empty.Count} empty lots painted as buildings");
            }
            finally { Object.DestroyImmediate(now); Object.DestroyImmediate(rule); }
        }

        static bool Same(Color32 a, Color32 b) => math.abs(a.r - b.r) <= 10 && math.abs(a.g - b.g) <= 10 && math.abs(a.b - b.b) <= 10;

        [Test]
        public void AtlasIsTheTownLayout()
        {
            var t = MapAtlas.Paint(1024);
            try
            {
                float mid = TownLayout.Line(1) + TownLayout.Pitch * 0.5f;
                // a street centre line (between junctions) is asphalt; an avenue centre has its line
                Assert.IsTrue(Same(At(t, TownLayout.Line(1) + 3f, mid), MapAtlas.Asphalt), "street asphalt");
                Assert.IsTrue(Same(At(t, TownLayout.Line(3), mid), MapAtlas.Avenue), "avenue centre line");
                // far outside the town: grass
                Assert.IsTrue(Same(At(t, 800f, -800f), MapAtlas.Grass), "grass outside");
                // the kerb slab's sidewalk: 1.5 m in from the kerb, mid side
                var bc = Lanes.BlockCenter(0);
                Assert.IsTrue(Same(At(t, bc.x, bc.y + TownLayout.BlockSize * 0.5f - 1.5f), MapAtlas.Sidewalk), "sidewalk");
                // every real building (Resources/map-buildings, from the authoring scene) is painted as a building
                var real = MapAtlas.LoadFootprints();
                Assert.IsNotNull(real, "map-buildings footprints committed");
                // the committed file is the committed city: same buildings as Town.unity's colliders (count and bounds)
                var town = MapFootprints.FromAuthoring();
                Assert.AreEqual(town.Count, real.Count, "map-buildings.bytes is stale: Vice/Map/Rebuild atlas footprints");
                for (int i = 0; i < town.Count; i++)
                    Assert.IsTrue(math.abs(town[i].MinX - real[i].MinX) < 0.1f && math.abs(town[i].MinZ - real[i].MinZ) < 0.1f
                        && math.abs(town[i].MaxX - real[i].MaxX) < 0.1f && math.abs(town[i].MaxZ - real[i].MaxZ) < 0.1f, $"building {i} bounds");
                foreach (var r in real)
                {
                    float cx = (r.MinX + r.MaxX) * 0.5f, cz = (r.MinZ + r.MaxZ) * 0.5f;
                    Assert.IsTrue(IsBuilding(At(t, cx, cz)), $"building at ({cx},{cz})");
                    Assert.IsTrue(r.MinX >= TownLayout.AsphaltMin && r.MaxX <= TownLayout.AsphaltMax && r.MinZ >= TownLayout.AsphaltMin && r.MaxZ <= TownLayout.AsphaltMax, "inside the town");
                }
            }
            finally { Object.DestroyImmediate(t); }
        }

        /// The radar's screen <-> world (moved idea of MapTests.ScreenWorldRoundTrip): rotation (heading-up), focus offset, range.
        [Test]
        public void RadarRoundTripAndHeadingUp()
        {
            var r = new MapView { FocusOffset = new Vector2(0, 0.2f) };
            var size = new Vector2(240, 240);
            var probes = new[] { new float3(0, 0, 0), new float3(-450, 0, 450), new float3(123.4f, 0, -321.7f), new float3(-77, 0, 12) };
            foreach (float rot in new[] { 0f, 37f, 90f, 200f })
                foreach (float range in new[] { 60f, 140f, 300f })
                {
                    r.Center = new float2(10, -20); r.Rotation = rot; r.Range = range; r.Setup(size);
                    foreach (var w in probes)
                    {
                        var back = r.ToWorld(r.ToLocal(w));
                        Assert.Less(math.distance(back.xz, w.xz), 0.05f, $"rot {rot} range {range} {w}");
                    }
                    // range: a point Range m ahead lands on the top edge (focus is 0.2 half-heights low)
                    float a = math.radians(rot);
                    var ahead = new float3(r.Center.x + math.sin(a) * range, 0, r.Center.y + math.cos(a) * range);
                    var at = r.ToLocal(ahead);
                    Assert.AreEqual(120f, at.x, 0.05f, "ahead is straight up");
                    Assert.AreEqual(120f + 24f - 120f, at.y, 0.05f, "range m ahead = half the box above the focus");
                }
            // heading-up: with the view turned east, a point east of the player is above it
            r.Center = float2.zero; r.Rotation = 90f; r.Range = 100f; r.Setup(size);
            var east = r.ToLocal(new float3(50, 0, 0)); var focus = r.ToLocal(float3.zero);
            Assert.Less(east.y, focus.y - 40f); Assert.AreEqual(focus.x, east.x, 0.05f);
        }

        [Test]
        public void LongRangeBlipsStickToTheRim()
        {
            var r = new MapView { Range = 100f, RimInset = 9f };
            r.Setup(new Vector2(240, 240));
            var far = new RadarBlip(new float3(900, 0, 0), Color.white, BlipIcon.Dot, longRange: true);
            Assert.IsTrue(r.Place(far, out var at, out bool clamped));
            Assert.IsTrue(clamped);
            Assert.AreEqual(240f - 9f, at.x, 0.05f, "on the right rim");
            var shortFar = new RadarBlip(new float3(900, 0, 0), Color.white, BlipIcon.Dot);
            Assert.IsFalse(r.Place(shortFar, out _, out _), "short range: hidden out of view");
            var near = new RadarBlip(new float3(20, 0, 10), Color.white, BlipIcon.Dot);
            Assert.IsTrue(r.Place(near, out _, out bool c2)); Assert.IsFalse(c2);
            // with the player low in the box, a far blip due east stays on the player's row (bearing kept, Sol review)
            r.FocusOffset = new Vector2(0, 0.2f); r.Setup(new Vector2(240, 240));
            Assert.IsTrue(r.Place(far, out var at2, out _));
            Assert.AreEqual(r.ToLocal(float3.zero).y, at2.y, 0.05f);
            Assert.AreEqual(240f - 9f, at2.x, 0.05f);
        }

        /// The lane graph is in world space (TownLayout.GraphOffset applied): lanes run along the town's road lines.
        [Test]
        public void LaneGraphSitsOnTheTownRoads()
        {
            ref var g = ref TrafficGraph.Blob.Value;
            Assert.Greater(g.Lanes.Length, 100);
            int road = 0, onLine = 0;
            for (int i = 0; i < g.Lanes.Length; i++)
            {
                if (g.Lanes[i].Junction >= 0) continue;
                road++;
                LaneMath.Pose(ref g, i, g.Lanes[i].Length * 0.5f, out var p, out _);
                float best = float.MaxValue;
                for (int k = 0; k <= TownLayout.Blocks; k++) best = math.min(best, math.min(math.abs(p.x - TownLayout.Line(k)), math.abs(p.z - TownLayout.Line(k))));
                if (best <= TownLayout.Kerb) onLine++;
            }
            Assert.Greater(road, 50);
            Assert.AreEqual(road, onLine, "every road lane mid point is within a kerb of a road centre line");
        }

        static void AssertDirected(LaneRouter router)
        {
            ref var g = ref TrafficGraph.Blob.Value;
            var ln = router.Lanes;
            for (int i = 1; i < ln.Count; i++)
            {
                bool succ = false;
                ref var a = ref g.Lanes[ln[i - 1]];
                for (int k = a.Succ0; k < a.Succ0 + a.SuccN; k++) succ |= g.Succs[k].Lane == ln[i];
                Assert.IsTrue(succ, $"lane {ln[i]} follows {ln[i - 1]} (lane direction honoured)");
            }
        }

        [Test]
        public void GpsRoutesAcrossTownOnLanes()
        {
            var router = new LaneRouter();
            var pts = new List<float3>();
            var pairs = new[] { (new float3(-440, 0, -380), new float3(300, 0, 445)), (new float3(10, 0, -70), new float3(-160, 0, 290)), (new float3(450, 0, -450), new float3(-450, 0, 450)) };
            foreach (var (a, b) in pairs)
            {
                Assert.IsTrue(router.Route(ref TrafficGraph.Blob.Value, a, b, float2.zero, pts), $"route {a} -> {b}");
                AssertDirected(router);
                Assert.Less(math.distance(pts[0].xz, a.xz), 20f, "starts at the snapped start");
                Assert.Less(math.distance(pts[pts.Count - 1].xz, b.xz), 0.5f, "ends at the goal");
                Assert.GreaterOrEqual(router.LastLength, math.distance(a.xz, b.xz) - 1f);
                Assert.Less(router.LastLength, math.distance(a.xz, b.xz) * 2f + 300f, "not a silly detour");
                foreach (var p in pts)
                    Assert.IsTrue(p.x >= TownLayout.AsphaltMin - 1 && p.x <= TownLayout.AsphaltMax + 1 && p.z >= TownLayout.AsphaltMin - 1 && p.z <= TownLayout.AsphaltMax + 1, $"route point {p} in town");
            }
            // off the network (far outside the town): no lane route
            Assert.IsFalse(router.Route(ref TrafficGraph.Blob.Value, new float3(-950, 0, -950), new float3(0, 0, 0), float2.zero, pts));
        }

        /// A car never starts its route against its heading (stopped included: the heading is the car's forward, not its
        /// motion). Goal ahead on the same lane: the route is that lane alone. Goal behind: the car starts along its lane and
        /// goes around; on foot (no heading) the opposite lane may be taken, so that route is shorter. Lane steps are successors.
        [Test]
        public void GpsNeverDrivesALaneBackwards()
        {
            ref var g = ref TrafficGraph.Blob.Value;
            int lane = -1;
            for (int i = 0; i < g.Lanes.Length && lane < 0; i++) if (g.Lanes[i].Junction < 0 && g.Lanes[i].Length > 60f) lane = i;
            Assert.GreaterOrEqual(lane, 0);
            float len = g.Lanes[lane].Length;
            LaneMath.Pose(ref g, lane, len * 0.8f, out var back, out var t);
            LaneMath.Pose(ref g, lane, len * 0.2f, out var front, out _);
            var router = new LaneRouter(); var pts = new List<float3>();

            // stopped car at 0.2 L facing along the lane, goal ahead at 0.8 L: that lane only
            Assert.IsTrue(router.Route(ref g, front, back, t.xz, pts));
            Assert.AreEqual(1, router.Lanes.Count); Assert.AreEqual(lane, router.Lanes[0], "goal ahead: straight along the lane");

            // car at 0.8 L facing along the lane, goal behind at 0.2 L: starts along its heading, never on the oncoming lane
            Assert.IsTrue(router.Route(ref g, back, front, t.xz, pts));
            AssertDirected(router);
            LaneMath.Pose(ref g, router.Lanes[0], 0f, out _, out var t0);
            Assert.Greater(math.dot(math.normalizesafe(t0.xz), math.normalizesafe(t.xz)), 0.5f, "first lane along the car's heading");
            Assert.Greater(router.Lanes.Count, 2, "goes around the block");
            float carLen = router.LastLength;

            // the same on foot (no heading): the opposite lane is allowed, so the route is much shorter
            Assert.IsTrue(router.Route(ref g, back, front, float2.zero, pts));
            AssertDirected(router);
            Assert.Less(router.LastLength, carLen * 0.6f, $"on foot {router.LastLength:0} m vs car {carLen:0} m");
        }

        [Test]
        public void GpsSlotTrimsAndRecalcs()
        {
            var router = new LaneRouter(); var slot = new GpsSlot();
            var a = new float3(-440, 0, -380); var b = new float3(300, 0, 445);
            slot.Update(router, ref TrafficGraph.Blob.Value, a, b, float2.zero, 0f);
            Assert.IsTrue(slot.Active); Assert.IsFalse(slot.ViaTown); Assert.Greater(slot.Points.Count, 2);
            float len0 = slot.Length; int rc = slot.Recalcs;
            // drive 40 m along the line: no recalc, the line is trimmed and shorter
            var along = slot.Points[0] + math.normalizesafe(slot.Points[1] - slot.Points[0]) * math.min(40f, math.distance(slot.Points[0], slot.Points[1]) - 1f);
            slot.Update(router, ref TrafficGraph.Blob.Value, along, b, float2.zero, 1f);
            Assert.AreEqual(rc, slot.Recalcs, "on the line: no recalc");
            Assert.Less(slot.Length, len0);
            // the target jumps: recalculated at once
            slot.Update(router, ref TrafficGraph.Blob.Value, along, new float3(-300, 0, 440), float2.zero, 1.1f);
            Assert.AreEqual(rc + 1, slot.Recalcs);
            Assert.Less(math.distance(slot.Points[slot.Points.Count - 1].xz, new float2(-300, 440)), 0.5f);
            // a small deliberate move (5 m, under TargetMoved) recalculates once invalidated (Sol S2 review)
            slot.Invalidate();
            slot.Update(router, ref TrafficGraph.Blob.Value, along, new float3(-295, 0, 440), float2.zero, 1.2f);
            Assert.AreEqual(rc + 2, slot.Recalcs);
            Assert.Less(math.distance(slot.Points[slot.Points.Count - 1].xz, new float2(-295, 440)), 0.5f);
        }

        [Test]
        public void PlacesFromGameloopJson()
        {
            var d = new GameLoopData
            {
                hospitals = new[] { new GameLoopData.XZ { x = 1, z = 2 } },
                policeStations = new[] { new GameLoopData.XZ { x = 3, z = 4 }, new GameLoopData.XZ { x = 5, z = 6 } },
                shops = new[] { new GameLoopData.ShopSpot { x = 12.5f, z = 9 } },
                sprays = new[] { new GameLoopData.XZ { x = -446, z = -75 }, new GameLoopData.XZ { x = 75, z = -446 } },
            };
            var p = ViceUI.Places(d);
            int h = 0, police = 0, shop = 0, spray = 0;
            foreach (var b in p)
            {
                if (b.Glyph == "H") h++;
                else if (b.Icon == BlipIcon.Star) police++;
                else if (b.Glyph == "G") shop++;
                else if (b.Glyph == "S") spray++;
            }
            Assert.AreEqual((1, 2, 1, 2), (h, police, shop, spray));
        }
    }
}
