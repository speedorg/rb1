using System.Collections.Generic;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;

namespace Vice.Tests
{
    /// Ticket #25, moved to Map S2: the pause map (MapView in pause mode): screen <-> world through its pan and zoom, the
    /// click that sets this HUD's waypoint (MapWaypoint) on the nearest road lane, and the legend's nearest-of-category GPS.
    public class MapTests
    {
        static MapView NewMap()
        {
            var m = new MapView { IsPauseMap = true, Range = 500f, ViewSize = new Vector2(1920, 1080) };
            m.Setup();
            return m;
        }

        /// Night train 1 review (ViceMap.AddPlaces, moved to the new map): one map pin per shop and spray garage in the real
        /// gameloop.json (the old map read a key the data never had: no spray pins), plus hospitals and police stations.
        [Test]
        public void PinsCoverEveryShopAndSprayGarage()
        {
            var d = GameLoopData.Get;
            Assert.Greater(d.sprays.Length, 0, "gameloop.json has spray garages");
            Assert.Greater(d.shops.Length, 0, "gameloop.json has shops");
            var pins = ViceUI.Places(d);
            Assert.AreEqual(d.sprays.Length, pins.FindAll(b => b.Cat == MapCat.Spray).Count, "one pin per spray garage");
            Assert.AreEqual(d.shops.Length, pins.FindAll(b => b.Cat == MapCat.Shop).Count, "one pin per shop");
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
            var seen = new HashSet<float>();
            foreach (var (at, f) in zooms)
            {
                m.Center = float2.zero; m.Range = 500f;
                m.ZoomAt(at, f);
                seen.Add(m.Range);
                foreach (var pan in pans)
                {
                    var before = m.Center;
                    m.Pan(pan); m.Setup();
                    foreach (var w in probes)
                    {
                        Vector2 s = m.ToLocal(w);
                        float3 back = m.ToWorld(s);
                        Assert.Less(math.distance(back.xz, w.xz), 0.5f, $"range {m.Range} pan {pan} world {w} -> {s} -> {back}");
                    }
                    if (pan != Vector2.zero)
                    {
                        Assert.Greater(Vector2.Distance(m.ToLocal(float3.zero), m.ViewSize * 0.5f), 1f, "the map really moved");
                        // a drag moves the world with the cursor: the point under (960,540) before is now under (960,540)+pan
                        m.Center = before; m.Setup(); var under = m.ToWorld(new Vector2(960, 540));
                        m.Pan(pan); m.Setup();
                        Assert.Less(Vector2.Distance(m.ToLocal(under), new Vector2(960, 540) + pan), 0.5f, "drag follows the cursor");
                    }
                }
            }
            Assert.AreEqual(3, seen.Count, "three distinct zoom levels");
            // the zoom keeps the world point under the cursor in place, and respects the limits
            m.Center = float2.zero; m.Range = 500f; m.Setup();
            var cursor = new Vector2(1400, 300);
            var under0 = m.ToWorld(cursor);
            m.ZoomAt(cursor, 2f); m.Setup();
            Assert.Less(math.distance(m.ToWorld(cursor).xz, under0.xz), 0.5f);
            for (int i = 0; i < 40; i++) m.ZoomAt(cursor, 2f);
            Assert.AreEqual(m.MinRange, m.Range, 1e-3f);
            for (int i = 0; i < 40; i++) m.ZoomAt(cursor, 0.5f);
            Assert.AreEqual(m.MaxRange, m.Range, 1e-3f);
        }

        /// A click puts the waypoint on the nearest road lane point; a click on it clears it; a click elsewhere moves it.
        [Test]
        public void WaypointSnapsToStreet()
        {
            ref var g = ref TrafficGraph.Blob.Value;
            var m = NewMap();
            m.ZoomAt(new Vector2(960, 540), 1.3f);
            m.Pan(new Vector2(120, -80)); m.Setup();
            var router = new LaneRouter();
            var wp = new MapWaypoint();
            var inside = new[] { new float3(-375, 0, -375), new float3(75, 0, 75), new float3(-60, 0, 210), new float3(330, 0, -100), new float3(-280, 0, 390), new float3(140, 0, -440) };
            foreach (var w in inside)
            {
                wp.Clear();
                var click = m.ToWorld(m.ToLocal(w));
                wp.Click(router, ref g, click, 5f);
                Assert.IsTrue(wp.Has, $"click at {w} sets a waypoint");
                // it is ON a road lane and it is the NEAREST road lane point (brute force over every road lane)
                float best = float.MaxValue, onLane = float.MaxValue;
                for (int i = 0; i < g.Lanes.Length; i++)
                {
                    if (g.Lanes[i].Junction >= 0) continue;
                    LaneMath.Pose(ref g, i, LaneMath.Project(ref g, i, click, out _), out var q, out _);
                    best = math.min(best, math.distance(q.xz, click.xz));
                    LaneMath.Pose(ref g, i, LaneMath.Project(ref g, i, wp.At, out _), out var q2, out _);
                    onLane = math.min(onLane, math.distance(q2.xz, wp.At.xz));
                }
                Assert.Less(onLane, 0.05f, $"waypoint {wp.At} on a lane");
                Assert.AreEqual(best, math.distance(click.xz, wp.At.xz), 0.05f, $"click {w}: nearest lane {best} m");
                Assert.LessOrEqual(best, 75.5f, "no point in a block is more than half a pitch from a road");
                // a click elsewhere moves it
                var first = wp.At;
                wp.Click(router, ref g, click + new float3(60, 0, 0), 5f);
                Assert.IsTrue(wp.Has); Assert.Greater(math.distance(first.xz, wp.At.xz), 1f, "moved");
                // a click on it clears it
                wp.Click(router, ref g, wp.At + new float3(2, 0, 2), 5f);
                Assert.IsFalse(wp.Has, "a click on the waypoint clears it");
            }
        }

        /// A waypoint change bumps its version (the GPS recalculates even for a move under GpsSlot.TargetMoved).
        [Test]
        public void WaypointVersionBumps()
        {
            var wp = new MapWaypoint(); int v = wp.Version;
            wp.Set(new float3(1, 0, 1)); Assert.Greater(wp.Version, v); v = wp.Version;
            wp.Set(new float3(3, 0, 1)); Assert.Greater(wp.Version, v); v = wp.Version;
            wp.Clear(); Assert.Greater(wp.Version, v); v = wp.Version;
            wp.Clear(); Assert.AreEqual(v, wp.Version, "clearing nothing is no change");
        }

        /// Legend rows without a mouse (Tab / D-pad): wraps both ways, skips hidden rows and the waypoint row.
        [Test]
        public void LegendStepsOverVisibleRows()
        {
            var order = ViceUI.LegendOrder;
            int iWay = System.Array.FindIndex(order, x => x.cat == MapCat.Waypoint), iHosp = System.Array.FindIndex(order, x => x.cat == MapCat.Hospital),
                iPol = System.Array.FindIndex(order, x => x.cat == MapCat.Police), iSpray = System.Array.FindIndex(order, x => x.cat == MapCat.Spray);
            var vis = new bool[order.Length];
            Assert.AreEqual(-1, ViceUI.LegendStep(-1, vis, 1), "nothing visible: no selection");
            vis[iWay] = true;
            Assert.AreEqual(-1, ViceUI.LegendStep(-1, vis, 1), "the waypoint row is not selectable");
            vis[iHosp] = vis[iPol] = vis[iSpray] = true;
            int a = ViceUI.LegendStep(-1, vis, 1);
            Assert.AreEqual(iHosp, a, "first visible from the top");
            int b = ViceUI.LegendStep(a, vis, 1); Assert.AreEqual(iPol, b);
            int c = ViceUI.LegendStep(b, vis, 1); Assert.AreEqual(iSpray, c);
            Assert.AreEqual(iHosp, ViceUI.LegendStep(c, vis, 1), "wraps down");
            Assert.AreEqual(iSpray, ViceUI.LegendStep(a, vis, -1), "wraps up");
            Assert.AreEqual(iSpray, ViceUI.LegendStep(-1, vis, -1), "up with nothing selected: the last row");
        }

        /// The legend row's quick GPS: the nearest place of that category, from the player.
        [Test]
        public void LegendRoutesToNearestOfCategory()
        {
            var blips = new List<RadarBlip>
            {
                new(new float3(-10, 0, -40), Color.red, BlipIcon.Glyph) { Cat = MapCat.Hospital },
                new(new float3(160, 0, -290), Color.red, BlipIcon.Glyph) { Cat = MapCat.Hospital },
                new(new float3(10, 0, -70), Color.blue, BlipIcon.Star) { Cat = MapCat.Police },
            };
            Assert.IsTrue(ViceUI.NearestOf(blips, MapCat.Hospital, new float2(150, -250), out var p));
            Assert.AreEqual(new float3(160, 0, -290), p);
            Assert.IsTrue(ViceUI.NearestOf(blips, MapCat.Hospital, new float2(0, 0), out p));
            Assert.AreEqual(new float3(-10, 0, -40), p);
            Assert.IsFalse(ViceUI.NearestOf(blips, MapCat.Shop, float2.zero, out _), "no shop on the map: nothing to route to");
            // every place category has a legend row, with the right count
            var d = new GameLoopData { hospitals = new[] { new GameLoopData.XZ(), new GameLoopData.XZ() }, policeStations = new[] { new GameLoopData.XZ() } };
            d.shops = new[] { new GameLoopData.ShopSpot { x = 1, z = 1 } };
            d.sprays = new[] { new GameLoopData.XZ { x = 2, z = 2 }, new GameLoopData.XZ { x = 3, z = 3 }, new GameLoopData.XZ { x = 4, z = 4 } };
            var places = ViceUI.Places(d);
            var want = new Dictionary<MapCat, int> { { MapCat.Hospital, 2 }, { MapCat.Police, 1 }, { MapCat.Shop, 1 }, { MapCat.Spray, 3 } };
            foreach (var kv in want)
            {
                Assert.IsTrue(System.Array.Exists(ViceUI.LegendOrder, x => x.cat == kv.Key), $"legend row for {kv.Key}");
                Assert.AreEqual(kv.Value, places.FindAll(b => b.Cat == kv.Key).Count, $"{kv.Key} count");
            }
            Assert.AreEqual(7, places.Count);
        }

        /// Pause map draws nothing at the rim: an out-of-view long range blip is not placed (the radar clamps it).
        [Test]
        public void PauseMapDoesNotClampToTheRim()
        {
            var m = NewMap();
            var far = new RadarBlip(new float3(5000, 0, 0), Color.white, BlipIcon.Dot, longRange: true);
            Assert.IsFalse(m.Place(far, out _, out _));
            var near = new RadarBlip(new float3(100, 0, 0), Color.white, BlipIcon.Dot, longRange: true);
            Assert.IsTrue(m.Place(near, out _, out bool clamped)); Assert.IsFalse(clamped);
        }

        [Test]
        public void WaypointNeverHidesANewMissionStep()
        {
            // the waypoint wins the GPS; with no waypoint the mission step's place; neither: no route
            Assert.AreEqual(ViceUI.GoalKind.Waypoint, ViceUI.GpsGoal(true, true));
            Assert.AreEqual(ViceUI.GoalKind.Mission, ViceUI.GpsGoal(false, true));
            Assert.AreEqual(ViceUI.GoalKind.None, ViceUI.GpsGoal(false, false));
            // free-roam waypoint, then `mission 1` (step 0 with a goal): the mission takes the GPS back
            Assert.IsTrue(ViceUI.MissionStepTakesGps(0, 0, 1, 0, true), "mission start");
            Assert.IsTrue(ViceUI.MissionStepTakesGps(1, 0, 1, 1, true), "next step");
            Assert.IsFalse(ViceUI.MissionStepTakesGps(1, 1, 1, 1, true), "same step: a waypoint set during it stays");
            Assert.IsFalse(ViceUI.MissionStepTakesGps(1, 1, 1, 2, false), "a step with no place keeps the waypoint");
            Assert.IsFalse(ViceUI.MissionStepTakesGps(1, 2, 0, 0, false), "mission over");
        }

        [Test]
        public void MapIgnoresKeysUnderPauseConsoleAndShop()
        {
            Assert.IsTrue(ViceUI.MapOwnsInput(false, false, false, false));
            Assert.IsFalse(ViceUI.MapOwnsInput(false, false, false, true), "pause card");
            Assert.IsFalse(ViceUI.MapOwnsInput(true, false, false, false), "console");
            Assert.IsFalse(ViceUI.MapOwnsInput(false, true, false, false), "console closing Esc");
            Assert.IsFalse(ViceUI.MapOwnsInput(false, false, true, false), "shop");
        }
    }
}
