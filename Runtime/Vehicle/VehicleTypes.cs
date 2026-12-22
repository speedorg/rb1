using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;

// =====================================================================================
// Bike and boat (first drafts). Both are ordinary vehicle ghosts (VehicleInput, VehicleHandling, VehicleState,
// owner-predicted like the car); one handling row per type. The bike drives on OwnCarSystem (its four rays sit on the
// centre line, so it is a two-track car) plus BikeLeanSystem; the boat has its own backend (BoatSystem: hull points
// in water volumes, prop thrust, rudder). Seats come from the AbilityTable seat rows (SeatSide 2 rider, 3 helm).
// Sources: GTA SA CBike (lean target from speed x yaw rate, balance torque, fLeanFwd / fLeanBak), GTA CBuoyancy
// (sampled hull points, force by submerged depth, prop out of water = no thrust), the handling rows' tuning.
// =====================================================================================

public static class VehicleType { public const byte Car = 0, Bike = 1, Boat = 2; }

/// Which kind of vehicle a ghost is (decides seat row, mesh, enter rules). Absent = car.
[GhostComponent(PrefabType = GhostPrefabType.All)]
public struct VehicleKind : IComponentData { [GhostField] public byte Type; }

/// Bike balance (GTA SA CBike idea): the lean follows the turn the bike is asked to make, a PD torque about the
/// bike's forward axis holds it there; near standstill it stays upright (kickstand assist).
public struct BikeHandling : IComponentData
{
    public float LeanMaxDeg;        // most lean
    public float LeanKp;            // 1/s² toward the target lean
    public float LeanKd;            // 1/s roll-rate damping
    public float UprightSpeed;      // m/s: below this the target fades to upright
    public float PitchKd;           // 1/s pitch-rate damping on the ground (no endless wheelies yet)

    // Ground-normal suspension adds an overturning moment at a lean. Keep the target and PD gains within recovery range.
    public static BikeHandling Default => new BikeHandling { LeanMaxDeg = 26f, LeanKp = 320f, LeanKd = 30f, UprightSpeed = 3f, PitchKd = 4f };
}

/// Boat hull and drive (GTA boat handling rows: thrust, rudder, drag; CBuoyancy: sampled hull points).
public struct BoatHandling : IComponentData
{
    public float3 HullHalf;         // hull sample box half size (bottom corners and mid sides are sampled)
    public float Draft;             // m of hull under water at rest (sets the spring)
    public float PointDamp;         // N·s/m per sample point, vertical
    public float DragFwd, DragSide, DragUp; // 1/s linear water drag along / across / up the hull, scaled by submersion
    public float AngDrag;           // 1/s angular water drag
    public float Thrust;            // N at the prop
    public float TopSpeed;          // m/s where thrust reaches zero
    public float Reverse;           // N astern
    public float PropZ, PropY;      // prop point, local to the box centre
    public float Rudder;            // rad/s² of yaw per (m/s) of flow, full lock
    public float RudderIdle;        // rad/s² of yaw at full lock with no way on (prop wash)
    public float BowLift;           // rad/s² nose-up per unit throttle while planing (looks)

    public static BoatHandling Default => new BoatHandling
    {
        HullHalf = new float3(0.75f, 0.3f, 1.7f), Draft = 0.22f, PointDamp = 900f,
        DragFwd = 0.25f, DragSide = 2.5f, DragUp = 1.5f, AngDrag = 1.6f,
        Thrust = 5200f, TopSpeed = 22f, Reverse = 2000f, PropZ = -1.6f, PropY = -0.35f,
        Rudder = 0.15f, RudderIdle = 1.5f, BowLift = 0.6f,
    };
}

/// The handling rows (one per type), same record the car uses.
public static class VehicleRows
{
    /// Bike: about a 600 cc sports bike with rider (GTA PCJ-600 row scaled to our tyre model). The four rays sit 0.1 m
    /// off the centre line: two tracks that act as one, the lean assist does the balancing.
    public static VehicleHandling Bike => new VehicleHandling
    {
        Mass = 260f, HalfExtents = new float3(0.18f, 0.33f, 0.95f), CenterOfMass = new float3(0, -0.05f, -0.05f), InertiaScale = 1.0f,
        WheelX = 0.1f, WheelZFront = 0.72f, WheelZRear = -0.72f, WheelY = -0.12f,
        RestLength = 0.3f, WheelRadius = 0.32f, Spring = 6500f, BumpStop = 8f,
        BumpDamperSlow = 750f, BumpDamperFast = 750f, ReboundDamperSlow = 750f, ReboundDamperFast = 750f, DamperKnee = 0.5f,
        AntiRollFront = 0f, AntiRollRear = 0f,
        GripFront = 1.4f, GripRear = 1.35f, PeakSlipDeg = 7f, SlideGrip = 0.85f, HandbrakeGrip = 0.4f, TireForceLift = 0.85f,
        RollingResistance = 0.015f,
        EngineForce = 2100f, TopSpeed = 52f, ReverseForce = 500f, DriveBiasFront = 0f,
        BrakeForce = 3400f, BrakeBiasFront = 0.65f,
        SteerLowDeg = 32f, SteerHighDeg = 3f, SteerFadeSpeed = 30f, SteerRate = 5f, SteerGripLimit = 10f, AckermannPct = 0f,
        Downforce = 0.15f, AeroDrag = 0.3f, AirStabilize = 2.5f, DriftYawDamping = 0.5f, MaxAngularSpeed = 10f,
        FlipDelay = 1.2f, FlipTorque = 8f,
    };

    /// Boat: a 3.6 m runabout (GTA SPEEDER-like, smaller so it fits the lab pool). No wheels: the box is the hull.
    public static VehicleHandling Boat => new VehicleHandling
    {
        Mass = 650f, HalfExtents = new float3(0.75f, 0.3f, 1.8f), CenterOfMass = new float3(0, -0.15f, -0.2f), InertiaScale = 1.3f,
        WheelX = 0.75f, WheelZFront = 1.2f, WheelZRear = -1.2f, WheelY = -0.3f,   // only the steer filter's wheelbase reads these
        RestLength = 0.1f, WheelRadius = 0.1f, Spring = 0f, BumpStop = 0f,
        AntiRollFront = 0f, AntiRollRear = 0f,
        GripFront = 0f, GripRear = 0f, PeakSlipDeg = 8f, SlideGrip = 1f, HandbrakeGrip = 1f, TireForceLift = 0f, RollingResistance = 0f,
        EngineForce = 0f, TopSpeed = 22f, ReverseForce = 0f, DriveBiasFront = 0f, BrakeForce = 0f, BrakeBiasFront = 0.5f,
        SteerLowDeg = 35f, SteerHighDeg = 35f, SteerFadeSpeed = 20f, SteerRate = 3f, SteerGripLimit = 0f,
        Downforce = 0f, AeroDrag = 0.2f, AirStabilize = 1.0f, DriftYawDamping = 0f, MaxAngularSpeed = 6f,
        FlipDelay = 2f, FlipTorque = 6f,
    };
}
