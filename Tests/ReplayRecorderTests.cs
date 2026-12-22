using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Unity.Burst;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;

namespace Vice.Tests
{
    /// ReplayRecorderSystem at Deck population: a scripted server world, recorded through the real system and saved and read
    /// back through the real .vrep path; every frame must match the script, and the host main-thread cost must stay small.
    public class ReplayRecorderTests
    {
        const int PedRows = 1710, TrafficRows = 1500, Players = 4, Cars = 40, Peds = 76, Ticks = 60, Removed = 4;
        const uint Tick0 = 1000;
        const double BudgetMs = 0.2;

        struct Ghost { public Entity E; public byte Kind, Color; }

        [Test]
        public void RecorderMainThreadUnderBudget()
        {
            bool burstWas = BurstCompiler.Options.EnableBurstCompilation;
            BurstCompiler.Options.EnableBurstCompilation = true;
            var world = new World("ReplayRecorderTest", WorldFlags.GameServer);
            string path = Path.Combine(Path.GetTempPath(), "vice-replay-recorder-test.vrep");
            try
            {
                var em = world.EntityManager;
                em.CreateEntity(typeof(GameReady));
                var timeEnt = em.CreateEntity(typeof(NetworkTime));
                var rnd = new System.Random(4242);

                // ---- rows (the model is keyed like the recorder: entity index)
                var rows = new List<Entity>();
                var model = new Dictionary<uint, ReplayFormat.Row>();
                int made = 0;
                void SetRow(Entity e, ReplayFormat.Row r)
                {
                    r.Id = (uint)e.Index;
                    if (r.Kind == ViceKinds.Traffic)
                        em.SetComponentData(e, new TrafficRow { Lane = r.Block, Next = r.Next, S0 = r.S0, Tick0 = r.Tick0, Speed = r.Speed, Color = r.Color, Row = made });
                    else
                        em.SetComponentData(e, new PedRow { Block = r.Block, S0 = r.S0, Tick0 = r.Tick0, Speed = r.Speed, Look = r.Color, Pid = made });
                    model[r.Id] = r;
                }
                void NewRow(bool traffic, uint tick)
                {
                    int i = made++;
                    var e = em.CreateEntity(traffic ? typeof(TrafficRow) : typeof(PedRow));
                    rows.Add(e);
                    SetRow(e, traffic
                        ? new ReplayFormat.Row { Kind = ViceKinds.Traffic, Color = (byte)(i % 5), Block = (ushort)(i % 800), Next = (short)(i % 13 - 1), S0 = i * 0.25f, Speed = 8 + i % 4, Tick0 = tick }
                        : new ReplayFormat.Row { Kind = ViceKinds.PedRow, Color = (byte)(i % 7), Block = (ushort)(i % 900), S0 = i * 0.5f, Speed = (i & 1) == 0 ? 1.2f : -1.1f, Tick0 = tick });
                }
                for (int i = 0; i < TrafficRows; i++) NewRow(true, Tick0);
                for (int i = 0; i < PedRows; i++) NewRow(false, Tick0);

                // ---- ghosts: players, cars, full peds (+ one ghost of another kind that is not recorded)
                var ghosts = new List<Ghost>();
                for (int i = 0; i < Players; i++)
                    ghosts.Add(new Ghost { E = em.CreateEntity(typeof(PlayerTag), typeof(LocalTransform), typeof(GhostInstance), typeof(CharInput), typeof(PlayerSeat)), Kind = ViceKinds.Player });
                for (int i = 0; i < Cars; i++)
                {
                    var e = em.CreateEntity(typeof(ViceCar), typeof(LocalTransform), typeof(GhostInstance), typeof(VehicleInput));
                    em.SetComponentData(e, new ViceCar { Color = (byte)(1 + i % 6) });
                    ghosts.Add(new Ghost { E = e, Kind = ViceKinds.Car, Color = (byte)(1 + i % 6) });
                }
                for (int i = 0; i < Peds; i++)
                    ghosts.Add(new Ghost { E = em.CreateEntity(typeof(PedWalker), typeof(LocalTransform), typeof(GhostInstance)), Kind = ViceKinds.Ped });
                em.CreateEntity(typeof(LocalTransform), typeof(GhostInstance)); // a crate-like ghost: not a dyn
                Assert.AreEqual(120, ghosts.Count);
                var seatedCar = ghosts[Players].E;
                em.SetComponentData(ghosts[0].E, new PlayerSeat { Car = seatedCar });

                var sys = world.GetOrCreateSystemManaged<ReplayRecorderSystem>();
                var snaps = new List<Dictionary<uint, ReplayFormat.Row>>();
                var poses = new List<Dictionary<uint, LocalTransform>>();
                var times = new List<double>();
                int liveRows = TrafficRows + PedRows, changeN = (liveRows * 5 + 99) / 100;

                for (int t = 0; t < Ticks; t++)
                {
                    uint tick = Tick0 + (uint)t;
                    if (t > 0)
                    {
                        // 5 % of the rows change (distinct rows), a few leave and as many new ones arrive
                        var pick = Enumerable.Range(0, rows.Count).OrderBy(_ => rnd.Next()).Take(changeN + Removed).ToList();
                        for (int k = 0; k < changeN; k++)
                        {
                            var e = rows[pick[k]];
                            var r = model[(uint)e.Index];
                            r.S0 += 1.5f; r.Tick0 = tick; r.Speed = -r.Speed;
                            SetRow(e, r);
                        }
                        var gone = pick.Skip(changeN).OrderByDescending(x => x).ToList();
                        foreach (int idx in gone)
                        {
                            var e = rows[idx];
                            model.Remove((uint)e.Index);
                            em.DestroyEntity(e);
                            rows.RemoveAt(idx);
                        }
                        for (int k = 0; k < Removed; k++) NewRow((k & 1) == 0, tick);
                    }
                    var pose = new Dictionary<uint, LocalTransform>();
                    foreach (var g in ghosts)
                    {
                        int id = g.E.Index;
                        var xf = LocalTransform.FromPositionRotation(new float3(id * 2f + t * 0.1f, 0.5f + 0.01f * t, -id + t * 0.3f), quaternion.RotateY(0.05f * (id + t)));
                        em.SetComponentData(g.E, xf);
                        pose[(uint)id] = xf;
                    }
                    for (int i = 0; i < Players; i++)
                        em.SetComponentData(ghosts[i].E, new CharInput { Move = new float2(0.01f * t, 0.5f), Sprint = (byte)(t & 1), Jump = new InputEvent { Count = (uint)t } });
                    em.SetComponentData(seatedCar, new VehicleInput { Throttle = 0.01f * t, Steer = -0.5f, Brake = 0.25f, Handbrake = 1 });
                    em.SetComponentData(timeEnt, new NetworkTime { ServerTick = new NetworkTick(tick) });
                    snaps.Add(new Dictionary<uint, ReplayFormat.Row>(model));
                    poses.Add(pose);
                    Assert.AreEqual(liveRows, model.Count);

                    var sw = Stopwatch.StartNew();
                    sys.Update();
                    sw.Stop();
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }

                Assert.IsNotNull(sys.Save(path));
                var back = ReplayFormat.Read(path);
                Assert.AreEqual(Ticks, back.Count, "one frame per recorded tick");
                for (int t = 0; t < Ticks; t++)
                {
                    var f = back[t];
                    string at = $"tick {Tick0 + t}";
                    Assert.AreEqual(Tick0 + (uint)t, f.Tick, at);
                    Assert.AreEqual(liveRows, f.RowCount, at + " RowCount");

                    // dynamic ghosts: one Dyn each, with its pose
                    Assert.AreEqual(ghosts.Count, f.Dyns.Count, at + " dyn count");
                    var dyns = f.Dyns.ToDictionary(d => d.Id);
                    Assert.AreEqual(ghosts.Count, dyns.Count, at + " dyn ids unique");
                    foreach (var g in ghosts)
                    {
                        Assert.IsTrue(dyns.TryGetValue((uint)g.E.Index, out var d), $"{at} ghost {g.E.Index} missing");
                        var want = poses[t][(uint)g.E.Index];
                        Assert.AreEqual(g.Kind, d.Kind, at); Assert.AreEqual(g.Color, d.Color, at);
                        Assert.AreEqual(want.Position, d.Pos, at); Assert.AreEqual(want.Rotation.value, d.Rot.value, at);
                    }
                    Assert.AreEqual(Players, f.Inputs.Count, at + " inputs");
                    var in0 = f.Inputs.Single(i => i.Player == (uint)ghosts[0].E.Index);
                    Assert.AreEqual(new float2(0.01f * t, 0.5f), in0.Move, at); Assert.AreEqual((uint)t, in0.Jump, at);
                    Assert.AreEqual(0.01f * t, in0.Throttle, at); Assert.AreEqual(-0.5f, in0.Steer, at); Assert.AreEqual(1, in0.Handbrake, at);
                    Assert.AreEqual(0f, f.Inputs.Single(i => i.Player == (uint)ghosts[1].E.Index).Throttle, at + " unseated player");

                    if (t == 0)
                    {
                        // the saved file's first frame carries the full row table
                        Assert.IsNotNull(f.Rows, "first frame row table");
                        CollectionAssert.AreEquivalent(snaps[0], f.Rows.ToDictionary(r => r.Id), "first frame rows");
                        continue;
                    }
                    Assert.IsNull(f.Rows, at);
                    var prev = snaps[t - 1]; var now = snaps[t];
                    var wantSet = now.Where(kv => !prev.TryGetValue(kv.Key, out var o) || !o.Equals(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
                    var wantGone = prev.Keys.Where(k => !now.ContainsKey(k)).ToList();
                    Assert.GreaterOrEqual(wantSet.Count, changeN, at + " script changes 5 %");
                    Assert.AreEqual(f.RowSet.Count, f.RowSet.Select(r => r.Id).Distinct().Count(), at + " RowSet ids unique");
                    CollectionAssert.AreEquivalent(wantSet, f.RowSet.ToDictionary(r => r.Id), at + " RowSet");
                    CollectionAssert.AreEquivalent(wantGone, f.RowGone, at + " RowGone");
                    // and the frames rebuild the live table exactly
                }
                var table = new Dictionary<uint, ReplayFormat.Row>();
                foreach (var f in back) ReplayRecorderSystem.ApplyRows(table, f);
                CollectionAssert.AreEquivalent(snaps[Ticks - 1], table, "replayed row table at the last tick");

                var sorted = times.OrderBy(x => x).ToList();
                double median = (sorted[Ticks / 2 - 1] + sorted[Ticks / 2]) / 2;
                UnityEngine.Debug.Log($"[ReplayRecorderTests] OnUpdate main thread ms: median {median:0.0000}, min {sorted[0]:0.0000}, max {sorted[^1]:0.0000}, first {times[0]:0.0000} (rows {liveRows}, ghosts {ghosts.Count}, changed/tick {changeN}, burst {BurstCompiler.IsEnabled})");
                Assert.Less(median, BudgetMs, $"median main-thread ReplayRecorderSystem.OnUpdate {median:0.0000} ms");
            }
            finally
            {
                world.Dispose();
                BurstCompiler.Options.EnableBurstCompilation = burstWas;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
}
