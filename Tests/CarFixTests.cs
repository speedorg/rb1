using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;

public class CarFixTests
{
    [Test]
    public void Skyline_FirstGear_WaitsUntilSecondGearCanHoldRpm()
    {
        var h = VehicleHandling.RccSkyline;
        Assert.AreEqual(1, RccCar.NextGear(h, 1, 6500f, 60f));
        Assert.AreEqual(2, RccCar.NextGear(h, 1, 7100f, 60f));
    }

    [Test]
    public void Skyline_FifthGear_DownshiftsOnlyToFourth()
    {
        var h = VehicleHandling.RccSkyline;
        Assert.AreEqual(4, RccCar.NextGear(h, 5, 3750f, 104f));
    }

    [Test]
    public void Skyline_Downshift_RejectsExcessiveNextRpm()
    {
        var h = VehicleHandling.RccSkyline;
        Assert.AreEqual(2, RccCar.NextGear(h, 2, 3750f, 40f));
        Assert.AreEqual(1, RccCar.NextGear(h, 2, 3500f, 40f));
        Assert.AreEqual(-1, RccCar.NextGear(h, -1, 7000f, 60f));
    }

    [Test]
    public void Skyline_Upshift_StillRequiresRoadSpeed()
    {
        var h = VehicleHandling.RccSkyline;
        Assert.AreEqual(1, RccCar.NextGear(h, 1, 7100f, 10f));
        Assert.AreEqual(6, RccCar.NextGear(h, 6, 7000f, 200f));
    }

    [Test]
    public void DentDirection_UsesPhysicsNormalAndSurvivesBodyOrderSwap()
    {
        var normal = new float3(0, 0, -1);
        Assert.AreEqual(normal, DeformGrid.DentDirection(normal, true));
        Assert.AreEqual(-normal, DeformGrid.DentDirection(normal, false));
        Assert.AreEqual(DeformGrid.DentDirection(normal, true), DeformGrid.DentDirection(-normal, false));
    }

    // pad triggers: LT alone = negative throttle (brakes while rolling forward, reverses from a stop, as before);
    // RT + LT = throttle and brake together (trail braking); AI and keyboard inputs are untouched
    [TestCase(0f, 0.7f, -0.7f, 0f)]
    [TestCase(0.6f, 0.7f, 0.6f, 0.7f)]
    [TestCase(1f, 0f, 1f, 0f)]
    [TestCase(0.04f, 0.5f, -0.5f, 0f)]
    public void PadTriggers_MapToThrottleAndBrake(float rt, float lt, float wantThrottle, float wantBrake)
    {
        VehicleControls.PadTriggers(rt, lt, out float throttle, out float brake);
        Assert.AreEqual(wantThrottle, throttle);
        Assert.AreEqual(wantBrake, brake);
    }

    [Test]
    public void Baseline_Quantization_RoundTripsEverySignedValue()
    {
        for (int q = -127; q <= 127; q++)
            Assert.AreEqual(q, (int)DeformGrid.Quantize(DeformGrid.Dequantize((sbyte)q)));
        Assert.AreEqual(-127, (int)DeformGrid.Quantize(-1f));
        Assert.AreEqual(127, (int)DeformGrid.Quantize(1f));
        for (int i = -350; i <= 350; i++)
        {
            float offset = i / 1000f;
            Assert.AreEqual(offset, DeformGrid.Dequantize(DeformGrid.Quantize(offset)), DeformGrid.MaxDent / 254f + 1e-6f);
        }
    }

    [Test]
    public void Baseline_Packing_RoundTripsAll48NodesAndByteBoundaries()
    {
        using var world = new World("baseline-test");
        var em = world.EntityManager;
        var e = em.CreateEntity();
        var grid = em.AddBuffer<DeformNode>(e);
        for (int i = 0; i < DeformGrid.Count; i++)
            grid.Add(new DeformNode { Offset = new float3((i - 24) / 100f, (24 - i) / 100f, i % 2 == 0 ? -0.35f : 0.35f) });
        DeformGrid.QuantizeGrid(grid);
        var expected = new float3[DeformGrid.Count];
        for (int i = 0; i < grid.Length; i++) expected[i] = grid[i].Offset;
        var net = new DamageNet();
        DamageWire.CaptureBaseline(ref net, grid);
        grid.Clear();
        DamageWire.RestoreBaseline(net, grid);
        Assert.AreEqual(DeformGrid.Count, grid.Length);
        for (int i = 0; i < grid.Length; i++) Assert.AreEqual(expected[i], grid[i].Offset, $"node {i}");
    }

    [TestCase(4u, 0u, false)]
    [TestCase(5u, 0u, true)]
    [TestCase(256u, 0u, true)]
    [TestCase(258u, 255u, false)]
    [TestCase(1u, uint.MaxValue, false)]
    public void Baseline_GapsBeyondTheRingRequireRestore(uint seq, uint seen, bool restore)
    {
        Assert.AreEqual(restore, DamageWire.NeedsBaseline(seq, seen));
    }

    [Test]
    public void DetachedMask_MergeNeverClearsAnExistingOrAuthoritativeBit()
    {
        for (byte local = 0; local < 32; local++)
            for (byte authoritative = 0; authoritative < 32; authoritative++)
            {
                byte merged = DamageApply.MergeDetached(local, authoritative);
                Assert.AreEqual(local, merged & local);
                Assert.AreEqual(authoritative, merged & authoritative);
                Assert.AreEqual(merged, DamageApply.MergeDetached(merged, authoritative));
            }
    }

    [Test]
    public void RemoteHit_KeepsServerDetachmentAndDoesNotRespawnJoinedParts()
    {
        using var world = new World("detached-test");
        var em = world.EntityManager;
        var e = em.CreateEntity();
        var grid = em.AddBuffer<DeformNode>(e);
        grid.ResizeUninitialized(DeformGrid.Count);
        for (int i = 0; i < grid.Length; i++) grid[i] = default;
        var ds = DamageState.New;
        ds.DetachedMask = 1 << (int)CarPart.Hood;
        var hit = DamageHit.Encode(1, new float3(0, 0, -2), new float3(1, 0.5f, 2), new float3(0, 0, 1), 3000f);
        hit.Detached = (1 << (int)CarPart.Hood) | (1 << (int)CarPart.DoorL);
        DamageApply.ApplyDecoded(ref ds, grid, new float3(1, 0.5f, 2), ref hit, true);
        Assert.AreEqual((1 << (int)CarPart.Hood) | (1 << (int)CarPart.DoorL), ds.DetachedMask);
        Assert.AreEqual(1 << (int)CarPart.DoorL, hit.Detached);
        hit.Detached = 0;
        DamageApply.ApplyDecoded(ref ds, grid, new float3(1, 0.5f, 2), ref hit, true);
        Assert.AreEqual((1 << (int)CarPart.Hood) | (1 << (int)CarPart.DoorL), ds.DetachedMask);
        Assert.AreEqual(0, hit.Detached);
    }

    [Test]
    public void Baseline_ThenFreshHit_MatchesServerGridExactly()
    {
        using var world = new World("baseline-replay-test");
        var em = world.EntityManager;
        var serverEntity = em.CreateEntity();
        var clientEntity = em.CreateEntity();
        var server = em.AddBuffer<DeformNode>(serverEntity);
        var client = em.AddBuffer<DeformNode>(clientEntity);
        // Adding a buffer changes the archetype; reacquire the server buffer.
        server = em.GetBuffer<DeformNode>(serverEntity);
        for (int i = 0; i < DeformGrid.Count; i++) server.Add(default);
        var half = VehicleHandling.RccSkyline.HalfExtents;
        var ds = DamageState.New;
        for (byte seq = 1; seq <= 6; seq++)
        {
            var hit = DamageHit.Encode(seq, new float3(0, 0, half.z), half, new float3(0, 0, -1), 30000f);
            DamageApply.ApplyDecoded(ref ds, server, half, ref hit);
        }
        var net = new DamageNet();
        DamageWire.CaptureBaseline(ref net, server);
        DamageWire.RestoreBaseline(net, client);
        var remote = DamageState.New;
        remote.DetachedMask = ds.DetachedMask;
        var fresh = DamageHit.Encode(7, new float3(half.x, 0, -half.z), half, new float3(-1, 0, 1), 42000f);
        DamageApply.ApplyDecoded(ref ds, server, half, ref fresh);
        DamageApply.ApplyDecoded(ref remote, client, half, ref fresh, true);
        for (int i = 0; i < DeformGrid.Count; i++) Assert.AreEqual(server[i].Offset, client[i].Offset, $"node {i}");
        Assert.AreEqual(ds.DetachedMask, remote.DetachedMask);
    }

    [Test]
    public void Client_JoinAndGapRestoreSilently_ThenFreshHitSpawnsOnlyNewParts()
    {
        using var world = new World("damage-client-test", WorldFlags.GameClient);
        var em = world.EntityManager;
        var e = em.CreateEntity(typeof(DamageNet), typeof(DamageState), typeof(VehicleHandling), typeof(DeformNode), typeof(DamageHit));
        var half = VehicleHandling.RccSkyline.HalfExtents;
        em.SetComponentData(e, VehicleHandling.RccSkyline);
        em.SetComponentData(e, DamageState.New);
        var grid = em.GetBuffer<DeformNode>(e);
        for (int i = 0; i < DeformGrid.Count; i++) grid.Add(new DeformNode { Offset = new float3(-0.1f, 0, 0) });
        var net = new DamageNet { Seq = 20, DetachedMask = 1 << (int)CarPart.Hood };
        DamageWire.CaptureBaseline(ref net, grid);
        em.SetComponentData(e, net);
        grid.Clear();
        var system = world.GetOrCreateSystem<DamageNetClientSystem>();
        system.Update(world.Unmanaged);
        Assert.AreEqual(DeformGrid.Dequantize(DeformGrid.Quantize(-0.1f)), em.GetBuffer<DeformNode>(e)[0].Offset.x);
        Assert.AreEqual(net.DetachedMask, em.GetComponentData<DamageState>(e).DetachedMask);
        Assert.AreEqual(1, em.GetComponentData<DamageApplied>(e).Baseline);
        Assert.AreEqual(0, em.GetBuffer<DamageHit>(e).Length);

        net.Seq += 256;
        net.DetachedMask |= 1 << (int)CarPart.DoorL;
        grid = em.GetBuffer<DeformNode>(e);
        for (int i = 0; i < grid.Length; i++) grid[i] = new DeformNode { Offset = new float3(0, 0, 0.2f) };
        DamageWire.CaptureBaseline(ref net, grid);
        grid.Clear();
        em.GetBuffer<DamageHit>(e).Add(new DamageHit { Detached = 1 << (int)CarPart.Hood });
        em.SetComponentData(e, net);
        system.Update(world.Unmanaged);
        Assert.AreEqual(DeformGrid.Dequantize(DeformGrid.Quantize(0.2f)), em.GetBuffer<DeformNode>(e)[0].Offset.z);
        Assert.AreEqual(net.DetachedMask, em.GetComponentData<DamageState>(e).DetachedMask);
        Assert.AreEqual(1, em.GetComponentData<DamageApplied>(e).Baseline);
        Assert.AreEqual(0, em.GetBuffer<DamageHit>(e).Length);

        var hit = DamageHit.Encode(21, new float3(0, 0, -half.z), half, new float3(0, 0, 1), 5000f);
        hit.Detached = (1 << (int)CarPart.Hood) | (1 << (int)CarPart.DoorR);
        net.H0 = DamageWire.Pack(hit);
        net.Seq++;
        net.DetachedMask |= hit.Detached;
        em.SetComponentData(e, net);
        system.Update(world.Unmanaged);
        Assert.AreEqual(0, em.GetComponentData<DamageApplied>(e).Baseline);
        Assert.AreEqual(net.DetachedMask, em.GetComponentData<DamageState>(e).DetachedMask);
        Assert.AreEqual(1, em.GetBuffer<DamageHit>(e).Length);
        Assert.AreEqual(1 << (int)CarPart.DoorR, em.GetBuffer<DamageHit>(e)[0].Detached);
    }

    [Test]
    public void RemoteHit_LocalHealthCannotInventDetachment()
    {
        using var world = new World("damage-authority-test");
        var em = world.EntityManager;
        var e = em.CreateEntity();
        var grid = em.AddBuffer<DeformNode>(e);
        for (int i = 0; i < DeformGrid.Count; i++) grid.Add(default);
        var half = VehicleHandling.RccSkyline.HalfExtents;
        var ds = DamageState.New;
        ds.FrontBumper = 0f;
        var hit = DamageHit.Encode(1, CarParts.Anchor(CarPart.FrontBumper, half), half, new float3(0, 0, -1), 5000f);
        DamageApply.ApplyDecoded(ref ds, grid, half, ref hit, true);
        Assert.AreEqual(0, ds.DetachedMask);
        Assert.AreEqual(0, hit.Detached);
    }

    [Test]
    public void StrongestHit_WinsRegardlessOfEventOrderAndTiesByEntity()
    {
        var small = new DamageImpactSystem.Impact { Impulse = 3000f, Other = new Entity { Index = 1 } };
        var large = new DamageImpactSystem.Impact { Impulse = 30000f, Other = new Entity { Index = 8 } };
        Assert.IsTrue(DamageImpactSystem.Stronger(large, small));
        Assert.IsFalse(DamageImpactSystem.Stronger(small, large));
        var tie = large;
        tie.Other = new Entity { Index = 2 };
        Assert.IsTrue(DamageImpactSystem.Stronger(tie, large));
        Assert.IsFalse(DamageImpactSystem.Stronger(large, tie));
        Assert.IsFalse(DamageImpactSystem.Stronger(tie, tie));
    }

    [Test]
    public void SweepCollector_IgnoresGroundAndInitialContactsBeforeTakingWall()
    {
        var collector = new StaticOnlyClosestHit(2);
        Assert.IsFalse(collector.AddHit(new ColliderCastHit { RigidBodyIndex = 1, Fraction = 0.1f, SurfaceNormal = new float3(0, 0, -1) }));
        Assert.IsFalse(collector.AddHit(new ColliderCastHit { RigidBodyIndex = 2, Fraction = 0f, SurfaceNormal = new float3(0, 0, -1) }));
        Assert.IsFalse(collector.AddHit(new ColliderCastHit { RigidBodyIndex = 2, Fraction = 0.1f, SurfaceNormal = new float3(0, 0.8f, -0.6f) }));
        Assert.AreEqual(1f, collector.MaxFraction);
        Assert.AreEqual(0, collector.NumHits);
        Assert.IsTrue(collector.AddHit(new ColliderCastHit { RigidBodyIndex = 2, Fraction = 0.7f, SurfaceNormal = new float3(0, 0, -1) }));
        Assert.AreEqual(0.7f, collector.MaxFraction);
        Assert.AreEqual(1, collector.NumHits);
    }
}
