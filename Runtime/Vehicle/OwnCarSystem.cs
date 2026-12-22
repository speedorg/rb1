using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Physics.Systems;

/// Steering filter and shared handling helpers (speed-sensitive max angle, rate-limited). Pure functions, called
/// from the fused car job (OwnCarSystem).
public static class VehicleSteerFilterSystem
{
    public static float Filter(in VehicleHandling h, float steerInput, float s, in Unity.Transforms.LocalTransform xf, in PhysicsVelocity vel, float dt)
    {
        float target = math.clamp(steerInput, -1f, 1f);
        if (h.Model == 1) return RccSteer(h, target, s, xf, vel, dt);
        float maxStep = h.SteerRate * dt;
        return s + math.clamp(target - s, -maxStep, maxStep);
    }


    /// RCC input path: counter-steer from the front wheels' side slip, speed curve on the input, then the axle's
    /// slew limit (deg/s). Returns the steer angle as a share of SteerMaxDeg.
    static float RccSteer(in VehicleHandling h, float input, float current, in Unity.Transforms.LocalTransform xf, in PhysicsVelocity vel, float dt)
    {
        float3 fwd = math.rotate(xf.Rotation, new float3(0, 0, 1)), right = math.rotate(xf.Rotation, new float3(1, 0, 0));
        float3 w = math.rotate(xf.Rotation, vel.Angular);
        float3 frontArm = math.rotate(xf.Rotation, new float3(0, 0, h.WheelZFront));
        float3 vF = vel.Linear + math.cross(w, frontArm);
        float gripRadians = GripSteerLimit(h, math.length(vel.Linear));
        float a = math.clamp(math.radians(current * h.SteerMaxDeg), -gripRadians, gripRadians);
        math.sincos(a, out float sin, out float cos);
        float3 wf = fwd * cos + right * sin, wr = right * cos - fwd * sin;
        float vLong = math.dot(vF, wf), vLat = math.dot(vF, wr);
        float speedKmh = math.abs(math.dot(vel.Linear, fwd)) * 3.6f;
        float slip = 0f;
        if (h.CounterSteer > 0f && speedKmh > 1f)
        {
            slip = math.atan2(vLat, math.max(math.abs(vLong), 1f)) * h.SideSlipScale;
            input += math.clamp(slip * h.CounterSteer, -1f, 1f) * (1f - math.abs(input));
            if (math.abs(input) < 0.02f) input = 0f;
            if (speedKmh > 15f)
            {
                // RCC steering limiter: no more steer into a slide than (1 - |slip rad|).
                float lim = 1f - math.saturate(math.abs(slip));
                if (slip < 0f) input = math.clamp(input, -1f, lim);
                else if (slip > 0f) input = math.clamp(input, -lim, 1f);
            }
        }
        float steerMax = math.max(1f, h.SteerMaxDeg);
        float maxInput = math.min(math.degrees(gripRadians) / steerMax,
            Hermite4(h.SteerCurveKmh, h.SteerCurveMul, h.SteerCurveSlope, speedKmh));
        float target = math.clamp(input, -1f, 1f) * maxInput;
        return SlewRccSteer(h, current, target, slip, dt);
    }

    internal static float SlewRccSteer(in VehicleHandling h, float current, float target, float slip, float dt)
    {
        float delta = target - current;
        // With no slide, use the return rate when unwinding the steering.
        bool towardSlide = math.abs(slip) > 0.02f ? delta * slip > 0f : math.abs(target) > math.abs(current);
        float rate = towardSlide || h.SteerSlewBackDeg <= 0f ? h.SteerSlewDeg : h.SteerSlewBackDeg;
        float maxStep = rate / math.max(1f, h.SteerMaxDeg) * dt;
        return current + math.clamp(delta, -maxStep, maxStep);
    }

    /// Unity AnimationCurve through 4 keys (cubic Hermite with the keys' slopes, clamped at both ends).
    public static float Hermite4(float4 x, float4 y, float4 m, float v)
    {
        if (v <= x.x) return y.x;
        if (v >= x.w) return y.w;
        int i = v <= x.y ? 0 : v <= x.z ? 1 : 2;
        float x0 = x[i], x1 = x[i + 1], dx = math.max(1e-4f, x1 - x0), t = (v - x0) / dx, t2 = t * t, t3 = t2 * t;
        return (2f * t3 - 3f * t2 + 1f) * y[i] + (t3 - 2f * t2 + t) * dx * m[i] + (3f * t2 - 2f * t3) * y[i + 1] + (t3 - t2) * dx * m[i + 1];
    }

    /// Piecewise-linear lookup through 4 keys (clamped at both ends).
    public static float Curve4(float4 x, float4 y, float v)
    {
        if (v <= x.x) return y.x;
        if (v <= x.y) return math.lerp(y.x, y.y, (v - x.x) / math.max(1e-4f, x.y - x.x));
        if (v <= x.z) return math.lerp(y.y, y.z, (v - x.y) / math.max(1e-4f, x.z - x.y));
        if (v <= x.w) return math.lerp(y.z, y.w, (v - x.z) / math.max(1e-4f, x.w - x.z));
        return y.w;
    }

    public static float SteerRadians(in VehicleHandling h, float steer01, float speed)
    {
        float gripRadians = GripSteerLimit(h, speed);
        if (h.Model == 1) return math.clamp(math.radians(steer01 * h.SteerMaxDeg), -gripRadians, gripRadians);
        float speedRadians = math.radians(math.lerp(h.SteerLowDeg, h.SteerHighDeg, math.saturate(speed / h.SteerFadeSpeed)));
        return math.min(speedRadians, gripRadians) * steer01;
    }

    static float GripSteerLimit(in VehicleHandling h, float speed) => h.SteerGripLimit > 0f && speed > 1f
        ? math.atan(h.SteerGripLimit * (h.WheelZFront - h.WheelZRear) / (speed * speed))
        : math.PI;

    public static float EngineForceAt(in VehicleHandling h, float forwardSpeed)
    {
        float r = math.saturate(math.abs(forwardSpeed) / h.TopSpeed);
        return h.EngineForce * (1f - r * r);
    }
}

/// The whole per-car tick as one parallel job, no main-thread sync: steer filter, then the raycast-wheel car
/// (Own backend), then the chassis assists (every backend). Writes velocity changes straight into the physics world
/// after it is built and before it is stepped (same tick, works inside netcode prediction too). The physics world
/// dependency comes with GetSingletonRW<PhysicsWorldSingleton>, so the step waits for this job.
[BurstCompile(CompileSynchronously = true)]
[UpdateInGroup(typeof(PhysicsSystemGroup))]
[UpdateAfter(typeof(PhysicsInitializeGroup))]
[UpdateBefore(typeof(PhysicsSimulationGroup))]
public partial struct OwnCarSystem : ISystem
{
    [BurstCompile(CompileSynchronously = true)]
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pwGuard) || pwGuard.PhysicsWorldIndex.Value != 0) return; // not in the ragdoll world clone
        ref var world = ref SystemAPI.GetSingletonRW<PhysicsWorldSingleton>().ValueRW.PhysicsWorld;
        var g = SystemAPI.TryGetSingleton<PhysicsStep>(out var step) ? step.Gravity : new float3(0, -9.81f, 0);
        state.Dependency = new VehicleTickJob
        {
            World = world.CollisionWorld,
            MotionVelocities = world.MotionVelocities,
            MotionDatas = world.MotionDatas,
            NumDynamic = world.NumDynamicBodies,
            Dt = SystemAPI.Time.DeltaTime,
            Gravity = g,
            PublishSurfaces = !SystemAPI.TryGetSingleton<NetworkTime>(out var time) ||
                !time.IsInPredictionLoop || time.IsFinalFullPredictionTick,
        }.ScheduleParallel(state.Dependency);
    }

    [BurstCompile(CompileSynchronously = true)]
    [WithAll(typeof(Simulate))]
    partial struct VehicleTickJob : IJobEntity
    {
        [ReadOnly] public CollisionWorld World;
        [NativeDisableParallelForRestriction] public NativeArray<MotionVelocity> MotionVelocities;
        [ReadOnly] public NativeArray<MotionData> MotionDatas;
        public int NumDynamic;
        public float Dt;
        public float3 Gravity;
        public bool PublishSurfaces;

        void Execute(Entity entity, ref VehicleState st, ref VehicleTelemetry telemetry, in VehicleInput inp, in VehicleHandling h, in VehicleBackendTag tag,
            in Unity.Transforms.LocalTransform xf, in PhysicsVelocity vel)
        {
            st.SteerSmoothed = VehicleSteerFilterSystem.Filter(h, inp.Steer, st.SteerSmoothed, xf, vel, Dt);
            int rb = World.GetRigidBodyIndex(entity);
            if (rb < 0 || rb >= NumDynamic) return;
            if (tag.Backend == VehicleBackend.Own)
            {
                var surfaces = OwnCarJob.Drive(ref st, inp, h, rb, World, ref MotionVelocities, MotionDatas, Dt, Gravity);
                if (PublishSurfaces) telemetry.WheelSurfaces = surfaces;
            }
            ChassisAssist(ref st, h, rb, World, ref MotionVelocities, MotionDatas, Dt);
        }
    }

    /// Car physics alone (the car lab's cost probe schedules it on its own; Drive is the shared body).
    [BurstCompile(CompileSynchronously = true)]
    [WithAll(typeof(Simulate))]
    internal partial struct OwnCarJob : IJobEntity
    {
        [ReadOnly] public CollisionWorld World;
        [NativeDisableParallelForRestriction] public NativeArray<MotionVelocity> MotionVelocities;
        [ReadOnly] public NativeArray<MotionData> MotionDatas;
        public int NumDynamic;
        public float Dt;
        public float3 Gravity;

        void Execute(Entity entity, ref VehicleState st, in VehicleInput inp, in VehicleHandling h, in VehicleBackendTag tag)
        {
            if (tag.Backend != VehicleBackend.Own) return;
            int rb = World.GetRigidBodyIndex(entity);
            if (rb < 0 || rb >= NumDynamic) return;
            Drive(ref st, inp, h, rb, World, ref MotionVelocities, MotionDatas, Dt, Gravity);
        }

        public static WheelSurfaceState Drive(ref VehicleState st, in VehicleInput inp, in VehicleHandling h, int rb, in CollisionWorld World,
            ref NativeArray<MotionVelocity> MotionVelocities, in NativeArray<MotionData> MotionDatas, float Dt, float3 Gravity)
        {
            if (h.Model == 1) return RccCar.Step(ref st, inp, h, rb, World, ref MotionVelocities, MotionDatas, Dt, Gravity);
            var md = MotionDatas[rb];
            var mv = MotionVelocities[rb];
            var body = World.Bodies[rb];
            var xf = body.WorldFromBody;
            float3 up = math.rotate(xf.rot, math.up());
            float3 fwdBody = math.rotate(xf.rot, new float3(0, 0, 1));
            float3 com = md.WorldFromMotion.pos;
            float mass = mv.InverseMass > 0 ? 1f / mv.InverseMass : h.Mass;

            float3 linV = mv.LinearVelocity;
            float speed = math.length(linV);
            float fwdSpeed = math.dot(linV, fwdBody);
            float steer = VehicleSteerFilterSystem.SteerRadians(h, st.SteerSmoothed, speed);
            float2 frontAngles = WheelTyre.FrontAngles(h, steer);
            float throttle = math.clamp(inp.Throttle, -1f, 1f);
            bool noThrottle = throttle == 0f;
            float brake = math.saturate(inp.Brake);
            bool handbrake = inp.Handbrake != 0;
            // reverse: negative throttle drives backwards only when nearly stopped or already going back; otherwise brakes
            if (throttle < 0f && fwdSpeed > 1.0f) { brake = math.max(brake, -throttle); throttle = 0f; }

            float3 angular = math.rotate(md.WorldFromMotion.rot, mv.AngularVelocity);
            var contacts = WheelContact.Sample(h, World, rb, xf, up, linV, angular, com, mass, math.length(Gravity));
            int grounded = st.GroundedMask = contacts.Surfaces.GroundedMask;
            st.Compression = contacts.Compression;
            float4 fz = contacts.Load;
            float fzSum = math.csum(fz);
            float3 linImp = 0, angImpW = 0;

            for (int w = 0; w < 4; w++)
            {
                if ((grounded & (1 << w)) == 0 || fz[w] <= 0f) continue;
                bool front = w < 2;
                var surface = WheelSurface.Get(contacts.Surfaces.SurfaceAt(w));
                float3 p = contacts.Position[w], n = contacts.Normal[w];
                float3 v = linV + math.cross(angular, p - com);
                WheelTyre.ContactAxes(xf.rot, front ? frontAngles[w] : 0f, n, out float3 wf, out float3 wr);
                float2 contactSpeed = new float2(math.dot(v, wf), math.dot(v, wr));
                float share = fz[w] / math.max(1f, fzSum);
                float effMass = mass * share;
                bool locked = !front && handbrake;
                float grip = (front ? h.GripFront : h.GripRear) * (locked ? h.HandbrakeGrip : 1f);
                float gripLoad = WheelTyre.GripLoad(fz[w], contacts.ReferenceLoad[w]);
                // Preserve the straight-line allowance as part of the longitudinal ellipse axis.
                float2 peak = grip * gripLoad * Dt * new float2(surface.LongGrip * (locked ? 1f : 1.15f), surface.LatGrip);
                float2 gravityStep = new float2(math.dot(Gravity, wf), math.dot(Gravity, wr)) * Dt;
                if (!WheelTyre.TryHold(noThrottle, contactSpeed, gravityStep, effMass, peak, out float2 impulse))
                    impulse = ArcadeTyreImpulse(h, surface, front, locked, contactSpeed, effMass, fz[w], peak, throttle, brake, Dt);

                float3 tyreImp = wf * impulse.x + wr * impulse.y;
                float3 suspImp = n * fz[w] * Dt;
                // tyre forces act part-way up toward the CoM height: less body roll and pitch (arcade)
                float3 tyrePoint = p + n * (h.TireForceLift * math.dot(com - p, n));
                linImp += tyreImp + suspImp;
                angImpW += math.cross(tyrePoint - com, tyreImp) + math.cross(p - com, suspImp);
            }

            mv.ApplyLinearImpulse(linImp);
            mv.ApplyAngularImpulse(math.rotate(math.inverse(md.WorldFromMotion.rot), angImpW));

            // drift yaw damping: while the body slides, damp yaw rate a bit so a handbrake turn ends in a catchable drift
            if (grounded != 0)
            {
                float3 vBody = mv.LinearVelocity;
                float bodySlip = math.degrees(math.atan2(math.abs(math.dot(vBody, math.cross(up, fwdBody))), math.max(math.abs(math.dot(vBody, fwdBody)), 1f)));
                if (bodySlip > h.PeakSlipDeg && !handbrake)
                {
                    float3 wWorld = math.rotate(md.WorldFromMotion.rot, mv.AngularVelocity);
                    float yaw = math.dot(wWorld, up);
                    wWorld -= up * yaw * math.saturate(h.DriftYawDamping * Dt * 10f);
                    mv.AngularVelocity = math.rotate(math.inverse(md.WorldFromMotion.rot), wWorld);
                }
            }
            MotionVelocities[rb] = mv;
            return contacts.Surfaces;
        }

        static float2 ArcadeTyreImpulse(in VehicleHandling h, WheelSurface.Properties surface, bool front, bool locked,
            float2 speed, float effMass, float load, float2 peak, float throttle, float brake, float dt)
        {
            float slipDeg = math.degrees(math.atan2(math.abs(speed.y), math.max(math.abs(speed.x), 1f)));
            float peakSlip = h.PeakSlipDeg * surface.SlipStretch;
            float over = math.saturate((slipDeg - peakSlip) / (2f * peakSlip));
            float2 cap = peak * math.lerp(1f, h.SlideGrip, over);

            float drive = 0f;
            if (throttle > 0f) drive = throttle * VehicleSteerFilterSystem.EngineForceAt(h, speed.x);
            else if (throttle < 0f) drive = throttle * h.ReverseForce * math.saturate(1f - math.abs(speed.x) / 12f);
            float axleDrive = front ? h.DriveBiasFront : 1f - h.DriveBiasFront;
            float jLong = drive * axleDrive * 0.5f * dt;
            float brakeJ = brake * h.BrakeForce * (front ? h.BrakeBiasFront : 1f - h.BrakeBiasFront) * 0.5f * dt;
            if (locked) brakeJ = math.max(brakeJ, cap.x * 0.9f);
            brakeJ += h.RollingResistance * surface.Rolling * load * dt;
            jLong -= math.sign(speed.x) * math.min(brakeJ, math.abs(speed.x) * effMass);

            // Friction ellipse with lateral priority.
            float jLat = math.clamp(-speed.y * effMass, -cap.y, cap.y);
            float latUse = cap.y > 0f ? jLat / cap.y : 0f;
            float longCap = cap.x * math.sqrt(math.max(0f, 1f - latUse * latUse));
            return new float2(math.clamp(jLong, -longCap, longCap), jLat);
        }
    }

    public static float3 Mount(in VehicleHandling h, int w) => WheelContact.Mount(h, w);

    /// Chassis-level forces shared by every backend: downforce, aero drag, airborne stabilise, angular clamp, flip assist.
    static void ChassisAssist(ref VehicleState s, in VehicleHandling hh, int rb, in CollisionWorld world,
        ref NativeArray<MotionVelocity> mvs, in NativeArray<MotionData> mds, float dt)
    {
        var md = mds[rb];
        var mv = mvs[rb];
        var bodyRot = world.Bodies[rb].WorldFromBody.rot;
        float3 up = math.rotate(bodyRot, math.up());
        float3 v = mv.LinearVelocity;
        float speed = math.length(v);
        float mass = 1f / math.max(mv.InverseMass, 1e-6f);
        bool groundedAny = s.GroundedMask != 0; // own car: its rays; EWC: the adapter copies wheel outputs

        // aero
        float3 lin = -v * speed * hh.AeroDrag * dt / mass;
        if (groundedAny) lin += -up * hh.Downforce * speed * speed * dt / mass;
        mv.LinearVelocity += lin;

        float3 wWorld = math.rotate(md.WorldFromMotion.rot, mv.AngularVelocity);
        if (!groundedAny)
        {
            float yaw = math.dot(wWorld, math.up());
            float3 pr = wWorld - math.up() * yaw;
            wWorld -= pr * math.saturate(hh.AirStabilize * dt);
        }
        // flip assist (arcade self-righting): upside down / on the side and slow for FlipDelay seconds
        float upDot = math.dot(up, math.up());
        if (upDot < 0.45f && speed < 4f) s.UpsideDownTime += dt; else if (upDot > 0.9f) s.UpsideDownTime = 0f;
        if (s.UpsideDownTime > hh.FlipDelay && s.Flipping == 0) { s.Flipping = 1; mv.LinearVelocity += math.up() * 3.5f; }
        if (s.Flipping != 0)
        {
            float3 axis = math.cross(up, math.up());
            float len = math.length(axis);
            if (len < 1e-3f) axis = math.rotate(bodyRot, new float3(0, 0, 1)); else axis /= len;
            wWorld += axis * hh.FlipTorque * dt;
            if (upDot > 0.85f) { s.Flipping = 0; s.UpsideDownTime = 0f; wWorld *= 0.3f; }
        }
        if (hh.YawDamping > 0f && groundedAny)
        {
            float yaw = math.dot(wWorld, up);
            wWorld -= up * yaw * math.saturate(hh.YawDamping * dt);
        }
        float wl = math.length(wWorld);
        if (wl > hh.MaxAngularSpeed) wWorld *= hh.MaxAngularSpeed / wl;
        mv.AngularVelocity = math.rotate(math.inverse(md.WorldFromMotion.rot), wWorld);
        mvs[rb] = mv;
    }
}

/// Adapter output for every backend (after the physics step).
[BurstCompile(CompileSynchronously = true)]
[UpdateInGroup(typeof(AfterPhysicsSystemGroup), OrderLast = true)]
public partial struct VehicleTelemetrySystem : ISystem
{
    [BurstCompile(CompileSynchronously = true)]
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pwGuard) || pwGuard.PhysicsWorldIndex.Value != 0) return; // not in the ragdoll world clone
        state.Dependency = new TelemetryJob().ScheduleParallel(state.Dependency);
    }

    [BurstCompile(CompileSynchronously = true)]
    [WithAll(typeof(Simulate))]
    partial struct TelemetryJob : IJobEntity
    {
        void Execute(ref VehicleTelemetry tel, in VehicleState st, in Unity.Transforms.LocalTransform xf, in PhysicsVelocity vel)
        {
            float3 fwd = math.rotate(xf.Rotation, new float3(0, 0, 1));
            float3 right = math.rotate(xf.Rotation, new float3(1, 0, 0));
            float3 up = math.rotate(xf.Rotation, math.up());
            float3 v = vel.Linear;
            tel.Speed = math.length(v);
            tel.ForwardSpeed = math.dot(v, fwd);
            tel.SlipAngleDeg = math.length(v) > 1f ? math.degrees(math.atan2(math.dot(v, right), math.abs(math.dot(v, fwd)))) : 0f;
            tel.UpDot = math.dot(up, math.up());
            tel.Grounded = math.countbits(st.GroundedMask);
        }
    }
}
