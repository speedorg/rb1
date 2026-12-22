using Unity.Collections;
using Unity.Mathematics;
using Unity.Physics;

/// The RCC-style model (VehicleHandling.Model = 1), ported as maths from Realistic Car Controller Pro 3.5.1 and the
/// Unity WheelCollider it drives (docs/archive/rcc-handling-model.md). Same raycast wheels and impulse solver as the
/// arcade car; what changes is the feel: torque curve x gears x final drive with an auto clutch and auto shifts,
/// per-wheel brake torques with ABS, Unity-style slip curves x stiffness, and RCC's yaw-moment ESP.
/// Called from OwnCarJob (Burst, one car per thread). Wheels: 0 FL, 1 FR, 2 RL, 3 RR.
public static class RccCar
{
    /// Unity WheelFrictionCurve shape: (0,0) -> (extremumSlip, extremumValue) -> (asymptoteSlip, asymptoteValue), flat after.
    public static float Curve(float4 c, float slip)
    {
        slip = math.abs(slip);
        if (slip <= c.x) { float t = slip / math.max(1e-4f, c.x); return c.y * t * (2f - t); }
        if (slip <= c.z) { float t = (slip - c.x) / math.max(1e-4f, c.z - c.x); return math.lerp(c.y, c.w, t * t * (3f - 2f * t)); }
        return c.w;
    }

    public static float Ratio(in VehicleHandling h, int gear)
    {
        int g = gear < 0 ? 1 : math.clamp(gear, 1, h.GearCount);
        return g <= 4 ? h.Gear1to4[g - 1] : h.Gear5to6[g - 5];
    }

    /// RCC TargetSpeeds: top speed of a gear (km/h) = maximumSpeed x lastRatio / ratio.
    public static float GearTopKmh(in VehicleHandling h, int gear) => h.TopSpeedKmh * Ratio(h, h.GearCount) / Ratio(h, gear);

    public static int NextGear(in VehicleHandling h, int gear, float rpm, float kmh)
    {
        if (gear <= 0) return gear;
        float ratio = Ratio(h, gear);
        if (rpm >= h.ShiftUpRpm && gear < h.GearCount && kmh >= h.ShiftSpeedRatio * GearTopKmh(h, gear)
            && rpm * Ratio(h, gear + 1) / ratio > h.ShiftDownRpm + 300f) return gear + 1;
        if (rpm <= h.ShiftDownRpm && gear > 1 && kmh < GearTopKmh(h, gear - 1)
            && rpm * Ratio(h, gear - 1) / ratio < h.ShiftUpRpm - 300f) return gear - 1;
        return gear;
    }

    public static float TorqueAt(in VehicleHandling h, float rpm)
    {
        if (rpm <= h.RpmIdle) return h.TorqueIdle;
        if (rpm <= h.TorqueRpm.x) return math.lerp(h.TorqueIdle, h.TorqueNm.x, (rpm - h.RpmIdle) / math.max(1f, h.TorqueRpm.x - h.RpmIdle));
        if (h.TorqueRpm2.x <= 0f || rpm <= h.TorqueRpm.w) return VehicleSteerFilterSystem.Curve4(h.TorqueRpm, h.TorqueNm, rpm);
        if (rpm <= h.TorqueRpm2.x) return math.lerp(h.TorqueNm.w, h.TorqueNm2.x, (rpm - h.TorqueRpm.w) / math.max(1f, h.TorqueRpm2.x - h.TorqueRpm.w));
        return VehicleSteerFilterSystem.Curve4(h.TorqueRpm2, h.TorqueNm2, rpm);
    }

    public static WheelSurfaceState Step(ref VehicleState st, in VehicleInput inp, in VehicleHandling h, int rb, in CollisionWorld world,
        ref NativeArray<MotionVelocity> mvs, in NativeArray<MotionData> mds, float dt, float3 gravity)
    {
        var md = mds[rb];
        var mv = mvs[rb];
        var xf = world.Bodies[rb].WorldFromBody;
        float3 up = math.rotate(xf.rot, math.up());
        float3 fwdBody = math.rotate(xf.rot, new float3(0, 0, 1));
        float3 rightBody = math.rotate(xf.rot, new float3(1, 0, 0));
        float3 com = md.WorldFromMotion.pos;
        float mass = mv.InverseMass > 0 ? 1f / mv.InverseMass : h.Mass;
        float3 linV = mv.LinearVelocity;
        float fwdSpeed = math.dot(linV, fwdBody);
        float kmh = math.abs(fwdSpeed) * 3.6f;

        float throttle = math.clamp(inp.Throttle, -1f, 1f);
        bool noThrottle = throttle == 0f;
        float brake = math.saturate(inp.Brake);
        bool handbrake = inp.Handbrake != 0;
        // reverse input while rolling forward brakes until nearly stopped; forward throttle while rolling back
        // engages gear 1 at once (drive torque then opposes the motion), never reverse torque
        if (throttle < 0f && fwdSpeed > 0.8f) { brake = math.max(brake, -throttle); throttle = 0f; }

        // ---------------------------------------------------------------- gearbox, clutch, engine
        if (st.Gear == 0) st.Gear = 1;
        if (throttle < 0f && st.Gear > 0 && fwdSpeed < 0.8f) { st.Gear = -1; st.ShiftTimer = h.ShiftTime; }
        else if (throttle > 0f && st.Gear < 0) { st.Gear = 1; st.ShiftTimer = h.ShiftTime; }
        float thr = math.abs(throttle);
        st.ShiftTimer = math.max(0f, st.ShiftTimer - dt);
        bool shifting = st.ShiftTimer > h.ShiftCooldown || (st.Gear < 0 && st.ShiftTimer > 0f);
        float ratio = Ratio(h, st.Gear);
        float wheelRpm = math.abs(fwdSpeed) / h.WheelRadius * 9.5493f;
        float eqRpm = wheelRpm * ratio * h.FinalDrive;
        if (st.Gear > 0 && st.ShiftTimer <= 0f)
        {
            int target = NextGear(h, st.Gear, st.Rpm, kmh);
            if (target != st.Gear) { st.Gear = (sbyte)target; st.ShiftTimer = h.ShiftTime + h.ShiftCooldown; shifting = true; }
            ratio = Ratio(h, st.Gear);
            eqRpm = wheelRpm * ratio * h.FinalDrive;
        }
        // auto clutch: closes with throttle, always closed above ~15 km/h, open while shifting or on the handbrake
        float clutchTarget = 1f - math.saturate(thr * 10f);
        float sf = math.min(math.saturate((kmh - 5f) / 10f), math.saturate((eqRpm - 350f) / 850f));
        clutchTarget = math.lerp(clutchTarget, 0f, sf);
        if (shifting || handbrake) st.Clutch = 1f;
        else
        {
            st.Clutch += math.clamp(clutchTarget - st.Clutch, -h.ClutchRate * dt, h.ClutchRate * dt);
            if (st.Clutch > 0.98f) st.Clutch = 1f; else if (st.Clutch < 0.02f) st.Clutch = 0f;
        }
        float freeRpm = thr > 0.1f ? math.lerp(1200f, h.LaunchRpm, thr) : h.RpmIdle;
        float rpm = math.lerp(math.max(eqRpm, h.RpmIdle), math.max(freeRpm, eqRpm), st.Clutch);
        rpm = math.min(rpm, h.RpmMax + 100f);
        st.Rpm = rpm;
        bool fuelCut = eqRpm >= h.RpmMax || (st.Gear > 0 && kmh > h.TopSpeedKmh) || (st.Gear < 0 && kmh > GearTopKmh(h, 1));
        float driveAxle = 0f; // N·m at the driven axle, signed along the car
        if (thr > 0f && !shifting && !fuelCut)
            driveAxle = TorqueAt(h, rpm) * thr * (1f - st.Clutch) * ratio * h.FinalDrive * (st.Gear < 0 ? -1f : 1f);
        float engineBrakeAxle = 0f;
        if (thr < 0.05f && st.Clutch < 0.9f && !shifting)
            engineBrakeAxle = h.EngineBrakeNm * math.saturate((rpm - 1200f) / math.max(1f, h.RpmMax - 1200f)) * ratio * h.FinalDrive;

        // ---------------------------------------------------------------- suspension (same as the arcade car)
        float steer = VehicleSteerFilterSystem.SteerRadians(h, st.SteerSmoothed, math.length(linV));
        float2 frontAngles = WheelTyre.FrontAngles(h, steer);
        float3 wWorld0 = math.rotate(md.WorldFromMotion.rot, mv.AngularVelocity);
        var contacts = WheelContact.Sample(h, world, rb, xf, up, linV, wWorld0, com, mass, math.length(gravity));
        int grounded = st.GroundedMask = contacts.Surfaces.GroundedMask;
        st.Compression = contacts.Compression;
        float4 fz = contacts.Load;
        float fzSum = math.csum(fz);

        // ---------------------------------------------------------------- tyres
        float3 linImp = 0, angImpW = 0;
        for (int w = 0; w < 4; w++)
        {
            if ((grounded & (1 << w)) == 0 || fz[w] <= 0f) continue;
            bool front = w < 2;
            var surface = WheelSurface.Get(contacts.Surfaces.SurfaceAt(w));
            float3 p = contacts.Position[w], n = contacts.Normal[w];
            float3 v = linV + math.cross(wWorld0, p - com);
            WheelTyre.ContactAxes(xf.rot, front ? frontAngles[w] : 0f, n, out float3 wf, out float3 wr);
            float2 contactSpeed = new float2(math.dot(v, wf), math.dot(v, wr));
            float effMass = mass * fz[w] / math.max(1f, fzSum);
            float stiffLoad = (front ? h.StiffFront : h.StiffRear) * WheelTyre.GripLoad(fz[w], contacts.ReferenceLoad[w]);
            float4 side = front ? h.SideCurveFront : h.SideCurveRear;
            float4 fwdC = front ? h.FwdCurveFront : h.FwdCurveRear;
            bool locked = handbrake && !front;
            float sideLoad = stiffLoad * surface.LatGrip * (locked ? h.HandbrakeSideMul * h.HandbrakeGrip : 1f);
            float longLoad = stiffLoad * surface.LongGrip;
            float2 peak = new float2(fwdC.y * longLoad, math.max(side.y, side.w) * sideLoad) * dt;
            float2 gravityStep = new float2(math.dot(gravity, wf), math.dot(gravity, wr)) * dt;
            if (!WheelTyre.TryHold(noThrottle, contactSpeed, gravityStep, effMass, peak, out float2 impulse))
                impulse = TyreImpulse(h, surface, front, locked, contactSpeed, effMass, side, sideLoad,
                    fwdC.w * longLoad, peak, driveAxle, engineBrakeAxle, brake, dt);

            float3 tyreImp = wf * impulse.x + wr * impulse.y;
            float3 suspImp = n * fz[w] * dt;
            float3 tyrePoint = p + n * (h.TireForceLift * math.dot(com - p, n));
            linImp += tyreImp + suspImp;
            angImpW += math.cross(tyrePoint - com, tyreImp) + math.cross(p - com, suspImp);
        }

        // ---------------------------------------------------------------- ESP (RCC Sport mode: yaw moment, speed kept)
        if (h.EspGain > 0f && grounded != 0 && !handbrake && fwdSpeed >= h.EspMinSpeed && fwdSpeed > 0f)
        {
            float speed = math.abs(fwdSpeed);
            float yaw = math.dot(wWorld0, up);
            float yawSS = fwdSpeed * steer / (h.EspWheelbase + h.EspUndersteerGradient * speed * speed);
            float yawMax = h.EspMu * 9.81f / speed;
            st.YawRef = math.lerp(st.YawRef, math.clamp(yawSS, -yawMax, yawMax), dt / (h.EspTau + dt));
            float err = yaw - st.YawRef;
            float beta = math.degrees(math.atan2(math.dot(linV, rightBody), math.max(math.abs(fwdSpeed), 0.5f)));
            float thrDeg = st.EspOn != 0 ? h.EspOffDeg : h.EspOnDeg;
            bool on = math.degrees(math.abs(err)) >= thrDeg || math.abs(beta) > h.EspSlipDeg;
            st.EspOn = (byte)(on ? 1 : 0);
            float target = 0f;
            if (on)
            {
                float eff = math.max(math.abs(err) - math.radians(thrDeg), 0f);
                float derr = (err - st.PrevYawErr) / dt;
                target = -math.sign(err) * math.min(h.EspGain * mass * eff + h.EspDGain * mass * math.abs(derr), h.EspMaxMoment);
            }
            st.PrevYawErr = err;
            st.EspMoment = math.lerp(st.EspMoment, target, math.saturate(dt * h.EspSmoothing));
            angImpW += up * st.EspMoment * dt * (math.countbits((uint)grounded) * 0.25f);
        }
        else { st.EspMoment = 0f; st.EspOn = 0; st.YawRef = 0f; st.PrevYawErr = 0f; }

        mv.ApplyLinearImpulse(linImp);
        mv.ApplyAngularImpulse(math.rotate(math.inverse(md.WorldFromMotion.rot), angImpW));
        mvs[rb] = mv;
        return contacts.Surfaces;
    }

    static float2 TyreImpulse(in VehicleHandling h, WheelSurface.Properties surface, bool front, bool locked,
        float2 speed, float effMass, float4 side, float sideLoad, float asymF, float2 peak, float driveAxle,
        float engineBrakeAxle, float brake, float dt)
    {
        // Lateral slip curve, capped at what cancels the lateral velocity this tick.
        float slip = math.atan2(math.abs(speed.y), math.max(math.abs(speed.x), 1f)) * h.SideSlipScale / surface.SlipStretch;
        float latCap = Curve(side, slip) * sideLoad * dt;
        float jLat = math.clamp(-speed.y * effMass, -latCap, latCap);

        // Forward curve peak, reduced when the wheel is locked, spinning, or cycling ABS.
        float axleShare = (front ? h.DriveBiasFront : 1f - h.DriveBiasFront) * 0.5f;
        float driveF = driveAxle * axleShare / h.WheelRadius;
        float brakeT = brake * (front ? h.BrakeTorqueFront : h.BrakeTorqueRear) + (locked ? h.HandbrakeTorque : 0f);
        float brakeF = brakeT / h.WheelRadius;
        float damp = (math.abs(driveF) > 100f / h.WheelRadius ? h.WheelDampDriven : h.WheelDampFree) * math.abs(speed.x) / (h.WheelRadius * h.WheelRadius);
        float resistF = brakeF + h.RollingForce * 0.25f * surface.Rolling + damp + engineBrakeAxle * axleShare / h.WheelRadius;
        float cap = peak.x;
        if (locked) cap = asymF * dt;
        else if (brakeF * dt > peak.x) cap *= h.AbsGrip;
        else if (math.abs(driveF) * dt > peak.x) cap = math.lerp(peak.x, asymF * dt, h.SpinGrip);

        float jLong = driveF * dt;
        float speedAfterDrive = speed.x + jLong / math.max(1f, effMass);
        jLong -= math.sign(speedAfterDrive) * math.min(resistF * dt, math.abs(speedAfterDrive) * effMass);
        float2 impulse = new float2(math.clamp(jLong, -cap, cap), jLat);
        float use = math.lengthsq(impulse / math.max(peak, 1e-5f));
        return impulse * math.rsqrt(math.max(1f, use));
    }
}
