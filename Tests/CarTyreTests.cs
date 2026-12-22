using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;

public class CarTyreTests
{
    const float Dt = 1f / 60f;
    static readonly float3 Gravity = new float3(0f, -9.81f, 0f);

    [TestCase(0, -1f, 10.468390f)]
    [TestCase(0, 1f, 10.468390f)]
    [TestCase(1, -1f, 7.535121f)]
    [TestCase(1, 1f, 7.535121f)]
    public void FullLockTurningCircleStaysWithinTwoPercent(byte model, float steer, float oldDiameter)
    {
        var h = model == 0 ? VehicleHandling.ArcadeSedan : VehicleHandling.RccSkyline;
        using var course = new Course(h, quaternion.identity, 0f);
        float control = 0f, distance = 0f, yaw = 0f;
        for (int i = 0; i < 900; i++)
        {
            float error = 2f - math.length(course.Velocity.Linear.xz);
            control = math.clamp(control + 0.6f * Dt * error, -1f, 1f);
            float pedal = math.clamp(control + 0.6f * error, -1f, 1f);
            course.Step(new VehicleInput { Steer = steer, Throttle = math.max(0f, pedal), Brake = math.max(0f, -pedal) });
            if (i < 600) continue;
            distance += math.length(course.Velocity.Linear.xz) * Dt;
            yaw += course.Velocity.Angular.y * Dt;
        }
        float diameter = 2f * distance / math.abs(yaw);
        TestContext.WriteLine($"Model {model}, steer {steer}: turning diameter {diameter:F6} m");
        Assert.That(yaw * steer, Is.GreaterThan(1f));
        Assert.That(diameter / oldDiameter, Is.EqualTo(1f).Within(0.02f));
        Assert.AreEqual(15, course.GroundedMask);
    }

    [TestCase(0, 56.878441f)]
    [TestCase(1, 61.811192f)]
    public void StraightLineTopSpeedIsUnchanged(byte model, float oldSpeed)
    {
        var h = model == 0 ? VehicleHandling.ArcadeSedan : VehicleHandling.RccSkyline;
        using var course = new Course(h, quaternion.identity, 0f, 4000f);
        for (int i = 0; i < 3600; i++) course.Step(new VehicleInput { Throttle = 1f });
        TestContext.WriteLine($"Model {model}: top speed {course.Velocity.Linear.z:F6} m/s");
        Assert.That(course.Velocity.Linear.z, Is.EqualTo(oldSpeed).Within(0.02f));
        Assert.AreEqual(15, course.GroundedMask);
    }

    [TestCase(0, 0)]
    [TestCase(0, 2)]
    [TestCase(1, 0)]
    [TestCase(1, 2)]
    public void PeakForceIncreasesAndMuDecreasesOverTheLoadRange(byte model, int wheel)
    {
        var h = model == 0 ? VehicleHandling.ArcadeSedan : VehicleHandling.RccSkyline;
        float frontShare = (h.CenterOfMass.z - h.WheelZRear) / (h.WheelZFront - h.WheelZRear);
        float reference = h.Mass * -Gravity.y * 0.5f * (wheel < 2 ? frontShare : 1f - frontShare);
        float mu0 = model == 0 ? (wheel < 2 ? h.GripFront : h.GripRear) : (wheel < 2 ? h.StiffFront : h.StiffRear);
        float previousPeak = mu0 * WheelTyre.GripLoad(0f, reference);
        float previousMu = 1.1f * mu0;
        Assert.AreEqual(0f, previousPeak);
        for (int i = 1; i <= 400; i++)
        {
            float load = reference * (i / 100f);
            float peak = mu0 * WheelTyre.GripLoad(load, reference);
            float mu = peak / load;
            Assert.That(peak, Is.GreaterThan(previousPeak));
            Assert.That(mu, Is.LessThanOrEqualTo(previousMu + 1e-6f));
            if (i == 100) Assert.That(mu, Is.EqualTo(mu0).Within(1e-6f));
            previousPeak = peak;
            previousMu = mu;
        }
        Assert.That(previousMu, Is.EqualTo(0.85f * mu0).Within(1e-6f));
    }

    [TestCase(-1f)]
    [TestCase(1f)]
    public void AckermannBlendsBothLocksAndSharesTheBicycleTurnCentre(float sign)
    {
        var h = VehicleHandling.ArcadeSedan;
        float steer = math.radians(h.SteerLowDeg) * sign;
        float2 blended = WheelTyre.FrontAngles(h, steer);
        h.AckermannPct = 1f;
        float2 full = WheelTyre.FrontAngles(h, steer);
        int inner = sign > 0f ? 1 : 0;
        Assert.That(math.abs(full[inner]), Is.GreaterThan(math.abs(steer)));
        Assert.That(math.abs(full[1 - inner]), Is.LessThan(math.abs(steer)));
        float wheelbase = h.WheelZFront - h.WheelZRear;
        float centre = wheelbase / math.tan(steer);
        Assert.That(-h.WheelX + wheelbase / math.tan(full.x), Is.EqualTo(centre).Within(1e-5f));
        Assert.That(h.WheelX + wheelbase / math.tan(full.y), Is.EqualTo(centre).Within(1e-5f));
        Assert.That(math.distance(blended, math.lerp(new float2(steer), full, 0.8f)), Is.LessThan(1e-6f));
        Assert.AreEqual(float2.zero, WheelTyre.FrontAngles(h, 0f));
        Assert.AreEqual(new float2(steer), WheelTyre.FrontAngles(VehicleRows.Bike, steer));
    }

    [TestCase(0, false)]
    [TestCase(0, true)]
    [TestCase(1, false)]
    [TestCase(1, true)]
    public void ParkedCarHoldsForTenSecondsAndReleasesOnThrottle(byte model, bool crossSlope)
    {
        var h = model == 0 ? VehicleHandling.ArcadeSedan : VehicleHandling.RccSkyline;
        var slope = crossSlope ? quaternion.RotateZ(math.atan(0.10f)) : quaternion.RotateX(-math.atan(0.15f));
        using var course = new Course(h, slope, 0f);
        for (int i = 0; i < 120; i++) course.Step(); // settle the springs before measuring drift
        float3 start = course.Position;
        float drift = 0f;
        for (int i = 0; i < 600; i++)
        {
            course.Step();
            drift = math.max(drift, math.distance(start, course.Position));
        }
        Assert.AreEqual(15, course.GroundedMask);
        TestContext.WriteLine($"Model {model}, cross-slope {crossSlope}: drift {drift * 1000f:F3} mm in 10 s");
        Assert.That(drift, Is.LessThan(0.01f));
        for (int i = 0; i < 60; i++) course.Step(new VehicleInput { Throttle = 1f });
        Assert.That(math.dot(course.Position - start, math.rotate(slope, math.forward())), Is.GreaterThan(0.1f));
    }

    [Test]
    public void StaticHoldUsesPlanarSpeedAndBothEllipseAxesAndReleasesForReverse()
    {
        Assert.IsTrue(WheelTyre.TryHold(true, new float2(0.1f), new float2(0.01f, -0.01f), 100f, new float2(20f), out var impulse));
        Assert.That(impulse.x, Is.EqualTo(-11f).Within(1e-5f));
        Assert.That(impulse.y, Is.EqualTo(-9f).Within(1e-5f));
        Assert.IsFalse(WheelTyre.TryHold(true, new float2(0.4f), 0f, 100f, new float2(100f), out _));
        Assert.IsFalse(WheelTyre.TryHold(true, 0f, new float2(0.16f), 100f, new float2(20f), out _));
        Assert.IsFalse(WheelTyre.TryHold(false, 0f, new float2(0.01f), 100f, new float2(20f), out _));
    }

    [TestCase(-1f)]
    [TestCase(1f)]
    public void RccSteeringUsesTwoSlewRates(float sign)
    {
        var h = VehicleHandling.RccSkyline;
        h.SteerSlewDeg = 150f;
        h.SteerSlewBackDeg = 90f;
        float current = sign * 0.5f;
        float toward = VehicleSteerFilterSystem.SlewRccSteer(h, current, sign, sign * 0.2f, Dt);
        float away = VehicleSteerFilterSystem.SlewRccSteer(h, current, 0f, sign * 0.2f, Dt);
        Assert.That((toward - current) * sign * h.SteerMaxDeg, Is.EqualTo(2.5f).Within(1e-5f));
        Assert.That((current - away) * sign * h.SteerMaxDeg, Is.EqualTo(1.5f).Within(1e-5f));
    }

    [Test]
    public void RccSedanGripLimitAppliesToBicycleSteerBeforeAckermann()
    {
        var h = VehicleHandling.RccSedan;
        var velocity = new PhysicsVelocity { Linear = new float3(0f, 0f, 30f) };
        float limit = math.atan(h.SteerGripLimit * (h.WheelZFront - h.WheelZRear) / math.lengthsq(velocity.Linear));
        Assert.That(limit, Is.GreaterThan(0f));
        float steer = VehicleSteerFilterSystem.Filter(h, 1f, 0f, LocalTransform.Identity, velocity, 1f);
        Assert.That(math.radians(steer * h.SteerMaxDeg), Is.EqualTo(limit).Within(1e-6f));
        Assert.That(VehicleSteerFilterSystem.SteerRadians(h, 1f, 30f), Is.EqualTo(limit).Within(1e-6f));
        Assert.That(WheelTyre.FrontAngles(h, limit).y, Is.GreaterThan(limit));
    }

    // Run the production wheel job and Unity Physics step at 60 Hz on a single static support.
    sealed class Course : System.IDisposable
    {
        readonly World m_World = new World("car-tyre-course");
        readonly PhysicsWorld m_Physics = new PhysicsWorld(1, 1, 0);
        SimulationContext m_Simulation = new SimulationContext();
        readonly EntityManager m_Entities;
        readonly Entity m_Car;
        readonly SystemHandle m_Tick;
        readonly SimulationStepInput m_Step;
        int m_Frame;

        public float3 Position => m_Physics.Bodies[0].WorldFromBody.pos;
        public PhysicsVelocity Velocity => new PhysicsVelocity
        {
            Linear = m_Physics.MotionVelocities[0].LinearVelocity,
            Angular = m_Physics.MotionVelocities[0].AngularVelocity,
        };
        public int GroundedMask => m_Entities.GetComponentData<VehicleTelemetry>(m_Car).WheelSurfaces.GroundedMask;

        public Course(in VehicleHandling h, quaternion slope, float startSpeed, float halfLength = 30f)
        {
            m_Entities = m_World.EntityManager;
            float height = h.RestLength + h.WheelRadius - h.WheelY - h.Mass * -Gravity.y / (4f * h.Spring);
            float3 normal = math.rotate(slope, math.up());
            float3 position = normal * height;
            m_Car = VehicleFactory.CreateCar(m_Entities, VehicleBackend.Own, position, slope, h);
            m_Entities.AddComponent<Simulate>(m_Car);
            float3 groundPosition = normal * -0.5f;
            var ground = VehicleFactory.CreateStaticBox(m_Entities, groundPosition, new float3(30f, 0.5f, halfLength), slope);
            var bodies = m_Physics.Bodies;
            var motion = m_Physics.MotionDatas;
            var velocities = m_Physics.MotionVelocities;
            var mass = m_Entities.GetComponentData<PhysicsMass>(m_Car);
            var damping = m_Entities.GetComponentData<PhysicsDamping>(m_Car);
            bodies[0] = new RigidBody { Entity = m_Car, Collider = ColliderOf(m_Car), WorldFromBody = new RigidTransform(slope, position), Scale = 1f };
            bodies[1] = new RigidBody { Entity = ground, Collider = ColliderOf(ground), WorldFromBody = new RigidTransform(slope, groundPosition), Scale = 1f };
            motion[0] = new MotionData
            {
                BodyFromMotion = mass.Transform, WorldFromMotion = math.mul(bodies[0].WorldFromBody, mass.Transform),
                LinearDamping = damping.Linear, AngularDamping = damping.Angular,
            };
            velocities[0] = new MotionVelocity
            {
                InverseMass = mass.InverseMass, InverseInertia = mass.InverseInertia, GravityFactor = 1f,
                LinearVelocity = math.rotate(slope, new float3(0f, 0f, startSpeed)),
            };
            var physics = m_Physics;
            physics.UpdateIndexMaps();
            physics.CollisionWorld.BuildBroadphase(ref physics, Dt, Gravity);
            m_Entities.CreateSingleton(new PhysicsWorldSingleton { PhysicsWorld = physics });
            m_Tick = m_World.GetOrCreateSystem<OwnCarSystem>();
            m_Step = new SimulationStepInput
            {
                World = physics, TimeStep = Dt, Gravity = Gravity, NumSolverIterations = 4, SynchronizeCollisionWorld = true,
            };
        }

        BlobAssetReference<Collider> ColliderOf(Entity entity) => m_Entities.GetComponentData<PhysicsCollider>(entity).Value;

        public void Step(VehicleInput input = default)
        {
            var pose = m_Physics.Bodies[0].WorldFromBody;
            m_Entities.SetComponentData(m_Car, LocalTransform.FromPositionRotation(pose.pos, pose.rot));
            m_Entities.SetComponentData(m_Car, Velocity);
            m_Entities.SetComponentData(m_Car, input);
            m_World.SetTime(new Unity.Core.TimeData(++m_Frame * Dt, Dt));
            m_Tick.Update(m_World.Unmanaged);
            m_Entities.CompleteAllTrackedJobs();
            m_Simulation.Reset(m_Step);
            Simulation.StepImmediate(m_Step, ref m_Simulation);
        }

        public void Dispose()
        {
            m_Entities.CompleteAllTrackedJobs();
            m_Simulation.Dispose();
            m_Physics.Dispose();
            m_World.Dispose();
        }
    }
}
