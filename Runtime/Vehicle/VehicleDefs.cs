using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;

// =====================================================================================
// Shared vehicle data. Every candidate sits behind the same adapter:
//   input in  = VehicleInput on the chassis entity,
//   state out = the chassis rigid body (LocalTransform + PhysicsVelocity) + VehicleTelemetry.
// =====================================================================================

public enum VehicleBackend : byte { Own = 0, Ewc = 1, Boat = 2 }   // Boat: BoatSystem (VehicleTypes.cs), no wheels

/// Driver input (adapter input). Throttle -1..1 (negative = reverse), Brake 0..1, Steer -1..1 (right +), Handbrake 0/1.
[GhostComponent(PrefabType = GhostPrefabType.AllPredicted)]
public struct VehicleInput : IInputComponentData
{
    [GhostField(Quantization = 100)] public float Throttle;
    [GhostField(Quantization = 100)] public float Brake;
    [GhostField(Quantization = 100)] public float Steer;
    [GhostField] public byte Handbrake;
}

public static class VehicleControls
{
    /// Pad triggers: RT held = throttle RT with brake LT (both at once = trail braking); LT alone = negative throttle,
    /// which the car turns into braking while rolling forward and reverse from a stop.
    public static void PadTriggers(float rt, float lt, out float throttle, out float brake)
    {
        if (rt > 0.05f) { throttle = rt; brake = lt; }
        else { throttle = -lt; brake = 0f; }
    }
}

public struct VehicleBackendTag : IComponentData { public VehicleBackend Backend; public int GroupIndex; }

/// Handling as one flat blittable record (GTA CHandlingData idea) shared by the server and predicting clients.
public struct VehicleHandling : IComponentData
{
    // body
    public float Mass;               // kg
    public float3 HalfExtents;       // chassis box half size, m
    public float3 CenterOfMass;      // local offset from the box centre (low = stable), m
    public float InertiaScale;       // multiplies the box inertia (higher = lazier rotation)
    // wheels and suspension
    public float WheelX, WheelZFront, WheelZRear, WheelY; // suspension top mounts, local to the box centre
    public float RestLength, WheelRadius;
    public float Spring;            // N/m
    public float BumpDamperSlow, BumpDamperFast, ReboundDamperSlow, ReboundDamperFast; // N·s/m
    public float DamperKnee;        // m/s of compression or rebound
    public float BumpStop;           // extra stiffness multiplier past RestLength
    public float AntiRollFront, AntiRollRear; // N/m of compression difference per axle
    // tyres
    public float GripFront, GripRear;   // peak friction coefficient
    public float PeakSlipDeg;           // slip angle where grip peaks
    public float SlideGrip;             // grip ratio once fully sliding (forgiving arcade: high)
    public float HandbrakeGrip;         // rear lateral grip ratio while the handbrake is held
    public float TireForceLift;         // 0..1 moves tyre forces toward CoM height (less body roll)
    public float RollingResistance;     // × normal load
    // engine and brakes
    public float EngineForce;           // N at the wheels at low speed
    public float TopSpeed;              // m/s where engine force reaches zero
    public float ReverseForce;          // N
    public float DriveBiasFront;        // 0 = RWD, 1 = FWD
    public float BrakeForce;            // N total
    public float BrakeBiasFront;
    // steering
    public float SteerLowDeg, SteerHighDeg, SteerFadeSpeed; // max steer at 0 and at/after SteerFadeSpeed (m/s)
    public float SteerRate;             // steer units per second toward the input
    public float SteerGripLimit;        // m/s^2: full lock never asks for more lateral accel than this (0 = off); kills high-speed twitch
    public float AckermannPct;          // 0..1 blend from bicycle steer to the individual front tyre headings
    // aero and assists (chassis level: same code for every backend)
    public float Downforce;             // N per (m/s)²
    public float AeroDrag;              // N per (m/s)²
    public float AirStabilize;          // 1/s angular damping of pitch and roll while airborne
    public float DriftYawDamping;       // yaw-rate damping while sliding (keeps drifts catchable)
    public float MaxAngularSpeed;       // rad/s clamp
    public float FlipDelay;             // s upside down and slow before the flip assist
    public float FlipTorque;            // rad/s² toward upright
    // ---- RCC-style model (Model = 1): drivetrain, Unity-WheelCollider-style tyre curves, RCC assists.
    // Model 0 = the arcade path above (ArcadeSedan); every field below is ignored there.
    public byte Model;
    public float LinearDrag, AngularDrag;         // body damping 1/s (Unity Rigidbody drag); 0 = factory default
    public float SpawnHeight;                     // box centre above flat ground at rest (spawn helper)
    public float3 ModelOffset;                    // visual prefab root relative to the box centre (proxy only)
    // engine: piecewise-linear torque curve, Nm at the crank, full throttle, warm engine
    public float RpmIdle, TorqueIdle;             // first key
    public float4 TorqueRpm, TorqueNm;            // four more keys (rising rpm)
    public float4 TorqueRpm2, TorqueNm2;          // and four more (0 rpm = unused)
    public float RpmMax;                          // fuel cut (rev limiter)
    public float LaunchRpm;                       // engine rpm held while the clutch slips at full throttle
    public float ClutchRate;                      // clutch travel per second (auto clutch)
    public float EngineBrakeNm;                   // crank drag at max rpm, throttle off
    // gearbox (automatic)
    public float4 Gear1to4; public float2 Gear5to6; public int GearCount; public float FinalDrive;
    public float ShiftUpRpm, ShiftDownRpm, ShiftTime, ShiftCooldown, ShiftSpeedRatio; // up needs speed >= ratio x gear top speed
    public float TopSpeedKmh;                     // drive cut above this (RCC maximumSpeed)
    // brakes, Nm per wheel
    public float BrakeTorqueFront, BrakeTorqueRear, HandbrakeTorque;
    public float AbsGrip;                         // share of peak forward grip kept while ABS cycles (1 = perfect ABS)
    public float SpinGrip;                        // forward grip of a spinning driven wheel, as a share of the curve's peak..asymptote (0 = peak, 1 = asymptote)
    // tyre curves (Unity WheelFrictionCurve: extremumSlip, extremumValue, asymptoteSlip, asymptoteValue) x stiffness
    public float4 FwdCurveFront, FwdCurveRear, SideCurveFront, SideCurveRear;
    public float StiffFront, StiffRear;           // ground stiffness x per-wheel grip
    public float SideSlipScale;                   // curve slip = slip angle (rad) x this
    public float HandbrakeSideMul;                // rear side stiffness while the handbrake is on (RCC: 1 - 1/5)
    // steering (RCC: speed curve on the input, max angle, slew in deg/s, counter-steer)
    public float4 SteerCurveKmh, SteerCurveMul, SteerCurveSlope; // RCC AnimationCurve keys (Hermite, slope per km/h)
    public float SteerMaxDeg, SteerSlewDeg, SteerSlewBackDeg, CounterSteer;
    // assists
    public float RollingForce;                    // N for four grounded wheels on asphalt
    public float WheelDampFree, WheelDampDriven;  // Unity WheelCollider wheelDampingRate (N·m·s/rad): drag = d·v/r² per wheel
    public float YawDamping;                      // 1/s (RCC steering helper)
    public float EspGain, EspDGain, EspOnDeg, EspOffDeg, EspSlipDeg, EspMaxMoment, EspSmoothing, EspMinSpeed; // yaw-moment ESP (0 gain = off)
    public float EspUndersteerGradient, EspMu, EspTau, EspWheelbase;

    /// RCC Pro 3.5.1 "RCCP_PrototypeVehicle_Skyline" ported as data (Model 1). Numbers from the prefab and RCC's own
    /// formulas (docs/archive/rcc-handling-model.md); geometry from the prefab's colliders, wheel colliders and COM
    /// (runs/dump.txt via CarLab). Calibrated knobs (measured against the PhysX car, see STATUS): AbsGrip, SpinGrip, SideSlipScale.
    public static VehicleHandling RccSkyline => new VehicleHandling
    {
        Model = 1,
        Mass = 1600f, HalfExtents = new float3(0.876f, 0.5425f, 2.0875f), CenterOfMass = new float3(0f, -0.298f, -0.197f), InertiaScale = 0.757f,
        LinearDrag = 0f, AngularDrag = 0.35f, SpawnHeight = 0.72f, ModelOffset = new float3(0f, -0.051f, 0f),
        WheelX = 0.72f, WheelZFront = 1.113f, WheelZRear = -1.203f, WheelY = -0.231f,
        RestLength = 0.24f, WheelRadius = 0.28342f, Spring = 55000f, BumpStop = 8f,
        BumpDamperSlow = 4500f, BumpDamperFast = 3600f, ReboundDamperSlow = 4500f, ReboundDamperFast = 4100f, DamperKnee = 0.5f,
        AntiRollFront = 1000f, AntiRollRear = 1000f,
        GripFront = 1.25f, GripRear = 1.28f, PeakSlipDeg = 20f, SlideGrip = 0.75f, HandbrakeGrip = 0.8f, TireForceLift = 0.26f,
        RollingResistance = 0f, RollingForce = 200f,
        EngineForce = 0f, TopSpeed = 72.2f, ReverseForce = 0f, DriveBiasFront = 0f, BrakeForce = 0f, BrakeBiasFront = 0.606f,
        SteerLowDeg = 40f, SteerHighDeg = 40f, SteerFadeSpeed = 1f, SteerRate = 3.75f, SteerGripLimit = 0f, AckermannPct = 0.8f,
        Downforce = 1.5f, AeroDrag = 0.25f, AirStabilize = 0f, DriftYawDamping = 0f, MaxAngularSpeed = 50f, FlipDelay = 1e6f, FlipTorque = 0f,
        RpmIdle = 700f, TorqueIdle = 100f,
        TorqueRpm = new float4(1500f, 2500f, 3000f, 3500f), TorqueNm = new float4(150f, 240f, 331f, 364f),
        TorqueRpm2 = new float4(4500f, 5500f, 6000f, 6500f), TorqueNm2 = new float4(379f, 297f, 235f, 211f),
        RpmMax = 8000f, LaunchRpm = 1300f, ClutchRate = 1.7f, EngineBrakeNm = 48f,
        Gear1to4 = new float4(4.35f, 2.50f, 1.66f, 1.23f), Gear5to6 = new float2(1.00f, 0.85f), GearCount = 6, FinalDrive = 3.8678f,
        ShiftUpRpm = 6500f, ShiftDownRpm = 3750f, ShiftTime = 0.2f, ShiftCooldown = 1.0f, ShiftSpeedRatio = 0.8f, TopSpeedKmh = 260f,
        BrakeTorqueFront = 2500f, BrakeTorqueRear = 1625f, HandbrakeTorque = 2500f, AbsGrip = 0.85f, SpinGrip = 0.5f,
        FwdCurveFront = new float4(0.35f, 1.00f, 0.8f, 0.60f), FwdCurveRear = new float4(0.35f, 0.95f, 0.8f, 0.60f),
        SideCurveFront = new float4(0.35f, 1.00f, 0.5f, 0.75f), SideCurveRear = new float4(0.35f, 1.05f, 0.5f, 0.80f),
        StiffFront = 1.25f, StiffRear = 1.25f, SideSlipScale = 1f, HandbrakeSideMul = 0.8f,
        // Calibrated at parking speed to retain the parallel-steer turning circle with Ackermann.
        SteerCurveKmh = new float4(0f, 24.6104f, 73.7327f, 260f), SteerCurveMul = new float4(0.92f, 0.69429f, 0.37022f, 0.10f), SteerCurveSlope = new float4(-0.013449f, -0.009862f, -0.0043291f, 0.0000335f),
        SteerMaxDeg = 40f, SteerSlewDeg = 150f, SteerSlewBackDeg = 100f, CounterSteer = 0.5f,
        YawDamping = 0.06f, WheelDampFree = 0.5f, WheelDampDriven = 0.25f,
        EspGain = 0.8f, EspDGain = 0.06f, EspOnDeg = 12f, EspOffDeg = 5f, EspSlipDeg = 10f, EspMaxMoment = 12600f, EspSmoothing = 2f, EspMinSpeed = 4f,
        EspUndersteerGradient = 0.01f, EspMu = 0.85f, EspTau = 0.25f, EspWheelbase = 2.55f,
    };

    public static VehicleHandling ArcadeSedan => new VehicleHandling
    {
        Mass = 1400f, HalfExtents = new float3(0.9f, 0.45f, 2.2f), CenterOfMass = new float3(0, -0.35f, 0.1f), InertiaScale = 1.2f,
        WheelX = 0.8f, WheelZFront = 1.35f, WheelZRear = -1.35f, WheelY = -0.25f,
        RestLength = 0.35f, WheelRadius = 0.34f, Spring = 30000f, BumpStop = 8f,
        BumpDamperSlow = 3200f, BumpDamperFast = 2600f, ReboundDamperSlow = 3200f, ReboundDamperFast = 2900f, DamperKnee = 0.5f,
        AntiRollFront = 17000f, AntiRollRear = 11000f,
        GripFront = 1.25f, GripRear = 1.2f, PeakSlipDeg = 8f, SlideGrip = 0.8f, HandbrakeGrip = 0.3f, TireForceLift = 0.5f,
        RollingResistance = 0.015f,
        EngineForce = 9500f, TopSpeed = 66f, ReverseForce = 5000f, DriveBiasFront = 0.3f,
        BrakeForce = 15000f, BrakeBiasFront = 0.62f,
        // Low-speed bicycle lock calibrated to retain the parallel-steer turning circle with Ackermann.
        SteerLowDeg = 32f, SteerHighDeg = 6f, SteerFadeSpeed = 40f, SteerRate = 4f, SteerGripLimit = 12f, AckermannPct = 0.8f,
        Downforce = 1.2f, AeroDrag = 0.42f, AirStabilize = 1.5f, DriftYawDamping = 0.35f, MaxAngularSpeed = 14f,
        FlipDelay = 1.0f, FlipTorque = 9f,
    };

    /// RCC drivetrain and tyre curves on the city sedan's chassis and suspension.
    public static VehicleHandling RccSedan
    {
        get
        {
            var h = RccSkyline;
            var sedan = ArcadeSedan;
            h.Mass = sedan.Mass;
            h.HalfExtents = sedan.HalfExtents;
            h.CenterOfMass = sedan.CenterOfMass;
            h.InertiaScale = sedan.InertiaScale;
            h.WheelX = sedan.WheelX;
            h.WheelZFront = sedan.WheelZFront;
            h.WheelZRear = sedan.WheelZRear;
            h.WheelY = sedan.WheelY;
            h.RestLength = sedan.RestLength;
            h.WheelRadius = sedan.WheelRadius;
            h.Spring = sedan.Spring;
            h.BumpDamperSlow = sedan.BumpDamperSlow;
            h.BumpDamperFast = sedan.BumpDamperFast;
            h.ReboundDamperSlow = sedan.ReboundDamperSlow;
            h.ReboundDamperFast = sedan.ReboundDamperFast;
            h.DamperKnee = sedan.DamperKnee;
            h.BumpStop = sedan.BumpStop;
            h.AntiRollFront = sedan.AntiRollFront;
            h.AntiRollRear = sedan.AntiRollRear;
            h.SpawnHeight = Lanes.CarRide;
            h.ModelOffset = sedan.ModelOffset;
            h.AirStabilize = sedan.AirStabilize;
            h.FlipDelay = sedan.FlipDelay;
            h.FlipTorque = sedan.FlipTorque;
            h.SteerGripLimit = sedan.SteerGripLimit;
            h.EspWheelbase = h.WheelZFront - h.WheelZRear;
            return h;
        }
    }
}

/// Per-car runtime state of the own car (and the shared steering filter). Predicted in netcode.
[GhostComponent(PrefabType = GhostPrefabType.AllPredicted)]
public struct VehicleState : IComponentData
{
    [GhostField(Quantization = 1000)] public float SteerSmoothed; // -1..1
    [GhostField(Quantization = 100)] public float UpsideDownTime;
    [GhostField] public byte Flipping;
    public float4 Compression;   // FL, FR, RL, RR (m)
    public int GroundedMask;     // bit per wheel
    // RCC-style model (Model 1)
    [GhostField] public sbyte Gear;                         // 1..N, -1 reverse
    [GhostField(Quantization = 100)] public float ShiftTimer; // s left of shift gap + cooldown
    [GhostField(Quantization = 100)] public float Clutch;     // 1 = open
    [GhostField(Quantization = 1)] public float EspMoment;    // smoothed yaw moment, N·m
    [GhostField(Quantization = 100)] public float YawRef;     // filtered reference yaw rate, rad/s
    [GhostField(Quantization = 100)] public float PrevYawErr;
    [GhostField] public byte EspOn;
    [GhostField(Quantization = 1)] public float Rpm;       // read next tick by the auto shift, so predicted
}

/// Adapter output read by tests, LOD and damage (written by VehicleTelemetrySystem for every backend).
public struct VehicleTelemetry : IComponentData
{
    public float Speed;         // m/s
    public float ForwardSpeed;  // m/s along the car
    public float SlipAngleDeg;  // body slip angle
    public float UpDot;         // dot(car up, world up)
    public int Grounded;        // wheels on the ground
    public WheelSurfaceState WheelSurfaces; // local output from the latest full wheel tick
}

/// Vehicle layer names kept for the spike code; values come from the project-wide table (Layers).
public static class VehicleLayers
{
    public const uint Static = Layers.Static, Car = Layers.Car, Dummy = Layers.Dummy, Part = Layers.Part;
    public const uint WheelHits = Static | Car | Dummy;
}
