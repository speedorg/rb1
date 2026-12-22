using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Physics;
using Unity.Transforms;

/// Ladder rung 2: fast unit tests, each test that needs ECS builds and disposes its own World.
public class ViceUnitTests
{
    [Test]
    public void Lanes_S_IsLinearInTicks()
    {
        float a = Lanes.S(10f, 100, 5f, 100);
        float b = Lanes.S(10f, 100, 5f, 160);
        float c = Lanes.S(10f, 100, 5f, 40);
        Assert.AreEqual(10f, a, 1e-5f);
        Assert.AreEqual(10f + 5f * 60 / Lanes.TickRate, b, 1e-4f);
        Assert.AreEqual(10f - 5f * 60 / Lanes.TickRate, c, 1e-4f); // tick before tick0 (wraps through int cast)
    }

    [Test]
    public void Lanes_PosesStayInsideTheCity()
    {
        for (int block = 0; block < Lanes.BlockCount; block++)
            for (float s = 0; s < 600; s += 23)
            {
                Lanes.PedPose(block, s, out var pp, out _);
                Assert.IsTrue(math.all(math.abs(pp.xz) <= -TownLayout.Origin), $"ped block {block} s {s} at {pp}");
            }
        ref var g = ref TrafficGraph.Blob.Value;
        for (int lane = 0; lane < g.Lanes.Length; lane += 7)
        {
            var r = new TrafficRow { Lane = (ushort)lane, Next = (short)(g.Lanes[lane].SuccN > 0 ? g.Succs[g.Lanes[lane].Succ0].Lane : -1), S0 = 0, Tick0 = 0, Speed = 10 };
            for (uint t = 0; t < 600; t += 37)
            {
                TrafficGraph.CarPose(r, t, out var p, out var q, out var f);
                Assert.IsTrue(math.all(math.abs(p.xz) <= -TownLayout.Origin + 10f), $"car lane {lane} tick {t} at {p}");
                Assert.AreEqual(1f, math.length(f), 1e-3f);
                Assert.IsFalse(math.any(math.isnan(p)) || math.any(math.isnan(q.value)));
            }
        }
    }

    [Test]
    public void Lanes_ProjectInvertsPedPose()
    {
        int block = 820;
        Lanes.PedPose(block, 17.5f, out var p, out _);
        float s = Lanes.Project(block, p, Lanes.PedOffset, Lanes.PedCorner);
        Lanes.PedPose(block, s, out var p2, out _);
        Assert.Less(math.distance(p, p2), 0.05f);
    }

    [Test]
    public void ReplayFormat_RoundTrips()
    {
        var frames = new List<ReplayFormat.Frame>();
        for (uint t = 0; t < 130; t++)
        {
            var f = new ReplayFormat.Frame { Tick = 1000 + t };
            f.Dyns.Add(new ReplayFormat.Dyn { Id = 7, Kind = ViceKinds.Player, Color = 2, Pos = new float3(t, 0.5f, -t), Rot = quaternion.RotateY(t * 0.01f) });
            f.Inputs.Add(new ReplayFormat.Input { Player = 7, Move = new float2(0.5f, 1), Sprint = 1, Jump = t, Throttle = 0.25f, Steer = -1, Handbrake = 1 });
            if (t % 50 == 0) f.Events.Add("{\"event\":\"x\"}");
            if (t == 0) f.Rows = new List<ReplayFormat.Row> { new() { Id = 9, Kind = ViceKinds.Traffic, Block = 33, S0 = 12.5f, Speed = 8, Tick0 = 990 } };
            if (t == 70) { f.RowSet.Add(new ReplayFormat.Row { Id = 11, Kind = ViceKinds.PedRow, Block = 34, S0 = 3, Speed = 1, Tick0 = 1060 }); f.RowGone.Add(9); }
            f.RowCount = t < 70 ? 1 : 1;
            frames.Add(f);
        }
        var path = Path.Combine(Path.GetTempPath(), "vice-replay-test.vrep");
        ReplayFormat.Write(path, frames);
        var back = ReplayFormat.Read(path);
        File.Delete(path);
        Assert.AreEqual(frames.Count, back.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            Assert.AreEqual(frames[i].Tick, back[i].Tick);
            Assert.AreEqual(frames[i].Dyns[0].Pos, back[i].Dyns[0].Pos);
            Assert.AreEqual(frames[i].Dyns[0].Rot, back[i].Dyns[0].Rot);
            Assert.AreEqual(frames[i].Inputs[0].Jump, back[i].Inputs[0].Jump);
            Assert.AreEqual(frames[i].Events.Count, back[i].Events.Count);
            Assert.AreEqual(frames[i].Rows == null, back[i].Rows == null);
            if (frames[i].Rows != null) Assert.AreEqual(frames[i].Rows[0].S0, back[i].Rows[0].S0);
            Assert.AreEqual(frames[i].RowSet.Count, back[i].RowSet.Count);
            Assert.AreEqual(frames[i].RowGone.Count, back[i].RowGone.Count);
            Assert.AreEqual(frames[i].RowCount, back[i].RowCount);
        }
        var table = new Dictionary<uint, ReplayFormat.Row>();
        foreach (var f in back) ReplayRecorderSystem.ApplyRows(table, f);
        Assert.IsTrue(table.ContainsKey(11) && !table.ContainsKey(9), "deltas applied in order");
        var r = back[0].Rows[0];
        TrafficGraph.CarPose(new TrafficRow { Lane = r.Block, Next = r.Next, S0 = r.S0, Tick0 = r.Tick0, Speed = r.Speed }, 1050, out var expect, out _, out _);
        Assert.AreEqual(expect, ReplayFormat.RowPos(r, 1050, out _));
    }

    [Test]
    public void Console_Tune_HotAppliesToServerWorld()
    {
        using var world = new World("TestServer", WorldFlags.GameServer);
        var em = world.EntityManager;
        var e = em.CreateEntity(typeof(GameTuning));
        em.SetComponentData(e, GameTuning.Default);
        var reply = ViceConsole.Run("tune GameTuning.CarHitMinSpeed 3.5");
        StringAssert.Contains("CarHitMinSpeed = 3.5", reply);
        Assert.AreEqual(3.5f, em.GetComponentData<GameTuning>(e).CarHitMinSpeed);
        StringAssert.Contains("no field", ViceConsole.Run("tune GameTuning.Nope 1"));
    }

    [Test]
    public void SmallPhysics_ParksFarCollidersAndBringsThemBack()
    {
        bool was = ViceArgs.SmallPhysics; float r0 = ViceArgs.SmallPhysicsRadius;
        using var world = new World("TestClient", WorldFlags.GameClient);
        var em = world.EntityManager;
        var blob = Unity.Physics.BoxCollider.Create(new BoxGeometry { Size = 1, Orientation = quaternion.identity });
        try
        {
            var player = em.CreateEntity(typeof(PlayerTag), typeof(PlayerSeat), typeof(LocalTransform), typeof(GhostOwnerIsLocal));
            em.SetComponentData(player, LocalTransform.FromPosition(0));
            Entity Wall(float3 p)
            {
                var w = em.CreateEntity(typeof(PhysicsCollider), typeof(LocalToWorld));
                em.SetComponentData(w, new PhysicsCollider { Value = blob });
                em.SetComponentData(w, new LocalToWorld { Value = float4x4.Translate(p) });
                em.AddSharedComponent(w, new PhysicsWorldIndex(0));
                return w;
            }
            var near = Wall(new float3(10, 0, 0));
            var far = Wall(new float3(500, 0, 0));
            var sys = world.GetOrCreateSystemManaged<SmallPhysicsSystem>();
            ViceArgs.SmallPhysics = true; ViceArgs.SmallPhysicsRadius = 100f;
            for (int i = 0; i < 15; i++) sys.Update();
            Assert.AreEqual(0u, em.GetSharedComponent<PhysicsWorldIndex>(near).Value);
            Assert.AreEqual(SmallPhysicsSystem.FarWorld, em.GetSharedComponent<PhysicsWorldIndex>(far).Value);

            em.SetComponentData(player, LocalTransform.FromPosition(new float3(450, 0, 0)));
            for (int i = 0; i < 15; i++) sys.Update();
            Assert.AreEqual(0u, em.GetSharedComponent<PhysicsWorldIndex>(far).Value, "came back near");
            Assert.AreEqual(SmallPhysicsSystem.FarWorld, em.GetSharedComponent<PhysicsWorldIndex>(near).Value, "parked when far");

            ViceArgs.SmallPhysics = false;
            for (int i = 0; i < 15; i++) sys.Update();
            Assert.AreEqual(0u, em.GetSharedComponent<PhysicsWorldIndex>(near).Value, "switch off returns everything");
        }
        finally { ViceArgs.SmallPhysics = was; ViceArgs.SmallPhysicsRadius = r0; blob.Dispose(); }
    }
}
