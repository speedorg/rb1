using System.IO;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;

public class CarSuspensionTests
{
    const float Dt = 1f / 60f;
    static readonly float3 Gravity = new float3(0f, -9.81f, 0f);

    [TestCase(VehicleLayers.Static, 35f)]
    [TestCase(VehicleLayers.Car, 35f)]
    [TestCase(VehicleLayers.Static, 90f)]
    public void SideHitLeavesTheFartherGroundAvailable(uint layer, float rollDegrees)
    {
        var h = VehicleHandling.ArcadeSedan;
        var roll = quaternion.RotateZ(math.radians(rollDegrees));
        var pose = PoseAtMount(h, roll, new float3(-0.12f, 0.40f, 0f));
        using var wall = Box(new float3(0.5f, 6f, 1f), layer);
        using var ground = Box(new float3(10f, 1f, 10f));
        var side = Body(wall, new float3(0.25f, 1.5f, 0f));
        var floor = Body(ground, new float3(0f, -0.5f, 0f));
        var contacts = Sample(h, pose, 0f, side, floor);
        if (rollDegrees == 90f)
            Assert.AreEqual(0, contacts.Surfaces.GroundedMask & 1);
        else
        {
            Assert.AreEqual(1, contacts.Surfaces.GroundedMask & 1);
            Assert.That(contacts.Normal.c0.y, Is.EqualTo(1f).Within(1e-5f));
            Assert.That(contacts.Position.c0.y, Is.EqualTo(0f).Within(1e-5f));
        }
    }

    [Test]
    public void TriggerAndDynamicChassisDoNotOccludeStaticSupport()
    {
        var h = VehicleHandling.ArcadeSedan;
        var pose = PoseAtMount(h, quaternion.identity, new float3(0f, 0.4f, 0f));
        using var box = Box(new float3(1f, 0.1f, 1f));
        using var trigger = Box(new float3(1f, 0.1f, 1f), response: CollisionResponsePolicy.RaiseTriggerEvents);
        using var ground = Box(new float3(10f, 1f, 10f));
        var physics = new PhysicsWorld(2, 2, 0);
        try
        {
            var bodies = physics.Bodies;
            bodies[0] = Body(box, new float3(0f, 0.39f, 0f));
            bodies[1] = Body(box, new float3(0f, 0.29f, 0f));
            bodies[2] = Body(trigger, new float3(0f, 0.19f, 0f));
            bodies[3] = Body(ground, new float3(0f, -0.5f, 0f));
            physics.CollisionWorld.BuildBroadphase(ref physics, Dt, Gravity);
            var contacts = WheelContact.Sample(h, physics.CollisionWorld, 0, pose, math.up(), 0f, 0f, pose.pos, h.Mass, -Gravity.y);
            Assert.AreEqual(1, contacts.Surfaces.GroundedMask & 1);
            Assert.That(contacts.Position.c0.y, Is.EqualTo(0f).Within(1e-5f));
        }
        finally { physics.Dispose(); }
    }

    [TestCase(8.530766f, false, true)] // 15% uphill ramp
    [TestCase(12f, true, true)]      // cross-slope
    [TestCase(65f, false, false)]   // upward component passes, alignment fails
    public void RampNormalSetsSupportAndCompressionRate(float degrees, bool crossSlope, bool supported)
    {
        var h = VehicleHandling.ArcadeSedan;
        h.AntiRollFront = h.AntiRollRear = 0f;
        float angle = math.radians(degrees);
        var rot = crossSlope ? quaternion.RotateZ(angle) : quaternion.RotateX(angle);
        float3 normal = math.rotate(rot, math.up());
        using var ramp = Box(new float3(8f, 0.2f, 8f));
        var body = Body(ramp, -normal * 0.1f, rot);
        var pose = PoseAtMount(h, quaternion.identity, new float3(0f, 0.4f, 0f));
        float3 velocity = crossSlope ? new float3(1f, 0f, 0f) : new float3(0f, 0f, -1f);
        var contacts = Sample(h, pose, velocity, body);
        Assert.AreEqual(supported ? 1 : 0, contacts.Surfaces.GroundedMask & 1);
        if (!supported) return;

        float x = h.RestLength + h.WheelRadius - 0.4f;
        float rate = -math.dot(velocity, normal) / normal.y;
        Assert.That(math.distance(normal, contacts.Normal.c0), Is.LessThan(1e-5f));
        Assert.That(contacts.Compression.x, Is.EqualTo(x).Within(1e-5f));
        Assert.That(contacts.Load.x, Is.EqualTo((h.Spring * x + h.BumpDamperSlow * rate) / normal.y).Within(0.1f));
    }

    [Test]
    public void EmbeddedRayStartUsesRealNormalAndCapsFullBump()
    {
        var h = VehicleHandling.ArcadeSedan;
        var pose = PoseAtMount(h, quaternion.identity, new float3(0f, -0.2f, 0f));
        using var ground = Box(new float3(1f, 1f, 1f));
        using var wall = Box(new float3(0.4f, 5f, 1f));
        var floor = Body(ground, new float3(0f, -0.5f, 0f));
        var side = Body(wall, new float3(0.1f, 0f, 0f));
        Assert.AreEqual(0, Sample(h, pose, 0f, side).Surfaces.GroundedMask & 1);

        var contacts = Sample(h, pose, 0f, floor);
        Assert.AreEqual(1, contacts.Surfaces.GroundedMask & 1);
        Assert.That(contacts.Compression.x, Is.EqualTo(h.RestLength + h.WheelRadius));
        Assert.That(contacts.Load.x, Is.EqualTo(FrontCornerCap(h)).Within(0.01f));
    }

    [TestCase(1f)]
    [TestCase(-1f)]
    public void DamperIsContinuousAtBothKnees(float direction)
    {
        var h = VehicleHandling.ArcadeSedan;
        h.BumpDamperSlow = 2000f; h.BumpDamperFast = 1000f;
        h.ReboundDamperSlow = 3500f; h.ReboundDamperFast = 2500f;
        float slow = direction > 0f ? h.BumpDamperSlow : h.ReboundDamperSlow;
        float fast = direction > 0f ? h.BumpDamperFast : h.ReboundDamperFast;
        float knee = h.DamperKnee;
        const float epsilon = 0.0001f;
        float atKnee = direction * slow * knee;
        Assert.AreEqual(0f, WheelContact.DamperForce(h, 0f));
        Assert.That(WheelContact.DamperForce(h, direction * knee), Is.EqualTo(atKnee).Within(0.001f));
        Assert.That(WheelContact.DamperForce(h, direction * (knee - epsilon)), Is.EqualTo(atKnee - direction * slow * epsilon).Within(0.001f));
        Assert.That(WheelContact.DamperForce(h, direction * (knee + epsilon)), Is.EqualTo(atKnee + direction * fast * epsilon).Within(0.001f));
    }

    [Test]
    public void StopsActProgressivelyAtTheEndsOfTravel()
    {
        var h = VehicleHandling.ArcadeSedan;
        float atDroop = 0.005f, atBump = h.RestLength + 0.05f;
        Assert.That(WheelContact.AxialForce(h, atDroop, 0f), Is.LessThan(h.Spring * atDroop));
        Assert.That(WheelContact.AxialForce(h, atBump, 0f), Is.GreaterThan(h.Spring * atBump));
        Assert.AreEqual(h.Spring * 0.1f, WheelContact.AxialForce(h, 0.1f, 0f));
    }

    [TestCase(250f, 2f, 252f, 0f)]
    [TestCase(998f, 100f, 1000f, 98f)]
    [TestCase(2f, 250f, 0f, 252f)]
    [TestCase(100f, 998f, 98f, 1000f)]
    public void AntiRollConservesLoadWithinBothCornerBounds(float left, float right, float expectedLeft, float expectedRight)
    {
        var contacts = new WheelContact { Compression = new float4(left > right ? 0.4f : 0.1f, left > right ? 0.1f : 0.4f, 0f, 0f),
            Load = new float4(left, right, 0f, 0f), Surfaces = new WheelSurfaceState { GroundedMask = 3 } };
        contacts.ApplyAntiRoll(0, 20000f, new float2(1000f));
        Assert.AreEqual(expectedLeft, contacts.Load.x);
        Assert.AreEqual(expectedRight, contacts.Load.y);
        Assert.AreEqual(left + right, math.csum(contacts.Load));
    }

    [Test]
    public void AntiRollIsInactiveWithOneWheelInTheAir()
    {
        var contacts = new WheelContact { Compression = new float4(0.4f, 0f, 0f, 0f), Load = new float4(250f, 0f, 0f, 0f),
            Surfaces = new WheelSurfaceState { GroundedMask = 1 } };
        contacts.ApplyAntiRoll(0, 20000f, new float2(1000f));
        Assert.AreEqual(new float4(250f, 0f, 0f, 0f), contacts.Load);
    }

    [TestCase(0, 0.825530f)]
    [TestCase(1, 0.683417f)]
    public void OneWheelKerbStrikeAt50KmhReachesButCannotExceedTheForceCap(byte model, float rideHeight)
    {
        var h = model == 0 ? VehicleHandling.ArcadeSedan : VehicleHandling.RccSkyline;
        // One wheel meets the chamfer of a 0.15 m kerb. The bevel supplies a forward contact-normal component.
        using var vertices = new NativeArray<float3>(new[] { new float3(-0.3f, 0f, 0f), new float3(-0.3f, 0.15f, 0.2f),
            new float3(0.3f, 0.15f, 0.2f), new float3(0.3f, 0f, 0f) }, Allocator.Temp);
        using var triangles = new NativeArray<int3>(new[] { new int3(0, 1, 2), new int3(0, 2, 3) }, Allocator.Temp);
        using var kerb = MeshCollider.Create(vertices, triangles, CollisionFilter.Default, Material.Default);
        using var ground = Box(new float3(20f, 1f, 20f));
        var edge = Body(kerb, new float3(-h.WheelX, 0f, 0f));
        var floor = Body(ground, new float3(0f, -0.5f, 0f));
        float3 velocity = new float3(0f, 0f, 50f / 3.6f);
        var pose = new RigidTransform(quaternion.identity, new float3(0f, rideHeight, 0.11f - h.WheelZFront) - velocity * Dt);
        var before = Sample(h, pose, velocity, edge, floor);
        pose.pos += velocity * Dt;
        var strike = Sample(h, pose, velocity, edge, floor);

        float cap = FrontCornerCap(h);
        Assert.AreEqual(15, strike.Surfaces.GroundedMask);
        Assert.That(before.Load.x, Is.LessThan(cap));
        Assert.That(strike.Position.c0.y, Is.EqualTo(0.0825f).Within(1e-5f));
        Assert.That(strike.Position.c1.y, Is.EqualTo(0f).Within(1e-5f));
        Assert.That(strike.Load.x, Is.EqualTo(cap).Within(0.01f));
    }

    [Test]
    public void SavedDamperFieldsRoundTripAndOverrideLegacySlowRates()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vice-suspension-{System.Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{\n  \"VehicleHandling.Damper\": 3999.5\n}\n");
            var values = TuningStore.ReadValues(path);
            var h = VehicleHandling.ArcadeSedan;
            TuningStore.Apply(ref h, values);
            Assert.AreEqual(3999.5f, h.BumpDamperSlow);
            Assert.AreEqual(3999.5f, h.ReboundDamperSlow);

            values["VehicleHandling.BumpDamperSlow"] = 3700.25f;
            values["VehicleHandling.BumpDamperFast"] = 2200.5f;
            values["VehicleHandling.ReboundDamperSlow"] = 3890.5f;
            values["VehicleHandling.ReboundDamperFast"] = 3000.75f;
            values["VehicleHandling.DamperKnee"] = 0.625f;
            values["VehicleHandling.Model"] = 1f;
            TuningStore.WriteValues(path, values);
            var loaded = VehicleHandling.ArcadeSedan;
            TuningStore.Apply(ref loaded, TuningStore.ReadValues(path));
            Assert.AreEqual(3700.25f, loaded.BumpDamperSlow);
            Assert.AreEqual(2200.5f, loaded.BumpDamperFast);
            Assert.AreEqual(3890.5f, loaded.ReboundDamperSlow);
            Assert.AreEqual(3000.75f, loaded.ReboundDamperFast);
            Assert.AreEqual(0.625f, loaded.DamperKnee);
            Assert.AreEqual(0, loaded.Model);
        }
        finally { File.Delete(path); }
    }

    // Chassis-centre heights measured with the Item 2 solver in this fixture.
    [TestCase(0, 0.826f, 0.825530f)]
    [TestCase(1, 0.719f, 0.683417f)]
    public void DropOnFlatGroundPreservesRideHeightAndSettlesInTwoSeconds(byte model, float dropBase, float oldHeight)
    {
        var h = model == 0 ? VehicleHandling.ArcadeSedan : VehicleHandling.RccSkyline;
        using var world = new World("suspension-drop");
        var em = world.EntityManager;
        var car = VehicleFactory.CreateCar(em, VehicleBackend.Own, new float3(0f, dropBase + 0.4f, 0f), quaternion.identity, h);
        em.AddComponent<Simulate>(car);
        var ground = VehicleFactory.CreateStaticBox(em, new float3(0f, -0.5f, 0f), new float3(10f, 0.5f, 10f), quaternion.identity);
        var physics = new PhysicsWorld(1, 1, 0);
        var simulation = new SimulationContext();
        try
        {
            var bodies = physics.Bodies;
            var motion = physics.MotionDatas;
            var velocities = physics.MotionVelocities;
            var mass = em.GetComponentData<PhysicsMass>(car);
            var pose = em.GetComponentData<LocalTransform>(car);
            var damping = em.GetComponentData<PhysicsDamping>(car);
            bodies[0] = new RigidBody { Entity = car, Collider = em.GetComponentData<PhysicsCollider>(car).Value, WorldFromBody = new RigidTransform(pose.Rotation, pose.Position), Scale = 1f };
            bodies[1] = new RigidBody { Entity = ground, Collider = em.GetComponentData<PhysicsCollider>(ground).Value, WorldFromBody = new RigidTransform(quaternion.identity, new float3(0f, -0.5f, 0f)), Scale = 1f };
            motion[0] = new MotionData
            {
                BodyFromMotion = mass.Transform, WorldFromMotion = math.mul(bodies[0].WorldFromBody, mass.Transform),
                LinearDamping = damping.Linear, AngularDamping = damping.Angular,
            };
            velocities[0] = new MotionVelocity { InverseMass = mass.InverseMass, InverseInertia = mass.InverseInertia, GravityFactor = 1f };
            physics.UpdateIndexMaps();
            physics.CollisionWorld.BuildBroadphase(ref physics, Dt, Gravity);
            em.CreateSingleton(new PhysicsWorldSingleton { PhysicsWorld = physics });
            var tick = world.GetOrCreateSystem<OwnCarSystem>();
            var step = new SimulationStepInput
            {
                World = physics, TimeStep = Dt, Gravity = Gravity, NumSolverIterations = 4, SynchronizeCollisionWorld = true,
            };
            float minHeight = float.PositiveInfinity, maxHeight = float.NegativeInfinity, maxVerticalSpeed = 0f, maxAngularSpeed = 0f;
            for (int i = 1; i <= 240; i++)
            {
                world.SetTime(new Unity.Core.TimeData(i * Dt, Dt));
                tick.Update(world.Unmanaged);
                em.CompleteAllTrackedJobs();
                simulation.Reset(step);
                Simulation.StepImmediate(step, ref simulation);
                if (i < 120) continue;

                float height = bodies[0].WorldFromBody.pos.y;
                minHeight = math.min(minHeight, height);
                maxHeight = math.max(maxHeight, height);
                maxVerticalSpeed = math.max(maxVerticalSpeed, math.abs(velocities[0].LinearVelocity.y));
                maxAngularSpeed = math.max(maxAngularSpeed, math.length(velocities[0].AngularVelocity));
            }

            float settled = bodies[0].WorldFromBody.pos.y;
            TestContext.WriteLine($"Model {model}: ride height {settled:F6} m, travel after 2 s {maxHeight - minHeight:F6} m, peak vertical speed {maxVerticalSpeed:F6} m/s, peak angular speed {maxAngularSpeed:F6} rad/s");
            Assert.That(settled, Is.EqualTo(oldHeight).Within(0.02f));
            Assert.That(maxHeight - minHeight, Is.LessThan(0.001f));
            Assert.That(maxVerticalSpeed, Is.LessThan(0.01f));
            Assert.That(maxAngularSpeed, Is.LessThan(0.01f));
            Assert.AreEqual(15, em.GetComponentData<VehicleTelemetry>(car).WheelSurfaces.GroundedMask);
        }
        finally
        {
            em.CompleteAllTrackedJobs();
            simulation.Dispose();
            physics.Dispose();
        }
    }

    static float FrontCornerCap(in VehicleHandling h) =>
        5f * h.Mass * -Gravity.y * 0.5f * (h.CenterOfMass.z - h.WheelZRear) / (h.WheelZFront - h.WheelZRear);

    static RigidTransform PoseAtMount(in VehicleHandling h, quaternion rot, float3 mount) =>
        new RigidTransform(rot, mount - math.rotate(rot, WheelContact.Mount(h, 0)));

    static BlobAssetReference<Collider> Box(float3 size, uint layer = VehicleLayers.Static,
        CollisionResponsePolicy response = CollisionResponsePolicy.Collide)
    {
        var material = Material.Default;
        material.CollisionResponse = response;
        return BoxCollider.Create(new BoxGeometry { Size = size, Orientation = quaternion.identity },
            new CollisionFilter { BelongsTo = layer, CollidesWith = ~0u }, material);
    }

    static RigidBody Body(BlobAssetReference<Collider> collider, float3 position, quaternion? rotation = null) =>
        new RigidBody { Collider = collider, WorldFromBody = new RigidTransform(rotation ?? quaternion.identity, position), Scale = 1f };

    static WheelContact Sample(in VehicleHandling h, RigidTransform pose, float3 velocity, params RigidBody[] supports)
    {
        var physics = new PhysicsWorld(supports.Length, 0, 0);
        try
        {
            var bodies = physics.Bodies;
            for (int i = 0; i < supports.Length; i++) bodies[i] = supports[i];
            physics.CollisionWorld.BuildBroadphase(ref physics, Dt, Gravity);
            return WheelContact.Sample(h, physics.CollisionWorld, -1, pose, math.rotate(pose.rot, math.up()), velocity, 0f,
                math.transform(pose, h.CenterOfMass), h.Mass, -Gravity.y);
        }
        finally { physics.Dispose(); }
    }
}
