using System;
using Unity.Entities;
using Unity.Mathematics;
using Unity.CharacterController;
using Unity.Netcode;
using Unity.Scripting.LifecycleManagement;

[Serializable]
public struct ThirdPersonCharacterComponent : IComponentData
{
    public float RotationSharpness;
    public float GroundMaxSpeed;
    public float SprintMaxSpeed;
    public float GroundedMovementSharpness;
    public float AirAcceleration;
    public float AirMaxSpeed;
    public float AirDrag;
    public float JumpSpeed;
    public float3 Gravity;
    public bool PreventAirAccelerationAgainstUngroundedHits;
    public BasicStepAndSlopeHandlingParameters StepAndSlopeHandling;
    public float KnockGroundSharpness; // ground friction while knocked
    public float CrouchSpeedScale;     // ground speed factor while crouched (V stealth walk ~2 m/s)
    public Unity.Entities.BlobAssetReference<Unity.Physics.Collider> StandCollider, CrouchCollider;   // immutable, one per stance
    /// Scripted-move sweeps (vault, cover, hang): the same capsules on a filter that meets static geometry and cars but not
    /// other characters (remote capsules are interpolated on the owner, so they must not decide a predicted move; Sol slice-8).
    public Unity.Entities.BlobAssetReference<Unity.Physics.Collider> SweepStand, SweepCrouch;
    public byte Agile;   // players: ledge grab / drop-to-hang (peds never jump or let go)
}

/// Per-tick control. MoveVector/Jump/Sprint come from input every tick; Knocked and Seated are server decisions,
/// replicated so the owner's prediction follows them.
/// Ability actions. Durations at 60 Hz (BSCharacter main's 30 Hz numbers doubled).
/// Sustained modes (code, exclusive; ledger 1). Bit (1 << mode) in AbilityRules state masks.
public static class CharMode
{
    // step C: ladder and free-climb wall are one SurfaceHold mode (variant 1 ladder, 2 wall; their numbers are AbilityTable data)
    public const byte None = 0, Cover = 1, Hang = 2, Surface = 3, Swim = 4, Para = 5, Zip = 6, Push = 7, Count = 8;
    public const byte SurfLadder = 1, SurfWall = 2;
    [NoAutoStaticsCleanup]
    public static readonly string[] Names = { "none", "cover", "hang", "surface", "swim", "para", "zip", "push" };
}

public static class CharAct
{
    public const byte None = 0, Roll = 1, LandRoll = 2, HardLand = 3, Vault = 4, CarIn = 5, CarOut = 6, CoverIn = 7, Bail = 8, HangIn = 9, PullUp = 10, HangShift = 11, Jacked = 12, LadderOn = 13, LadderOff = 14, Takedown = 15, TakenDown = 16, Pickup = 17, Slide = 18, Shuffle = 19, Count = 20;
    // timing comes from the AbilityTable rows (step B): these read the baked table (AbilityDefs), never constants
    static ActDef R(byte a) => AbilityDefs.Act(a);
    public static uint BailTicks => R(Bail).Ticks;                 // airborne after a bail-out; becomes a landing roll on touchdown
    public const float BailSpeed = 6f, BailRagdollSpeed = 16f;   // m/s car speed: below = normal exit, above = ragdoll
    public static uint CoverInTicks => R(CoverIn).Ticks;
    // ledge hang (slice 8; UCC Agility Hang offsets and clips): feet hang HangDrop below the ledge top, HangGap off the wall face
    public static uint HangInTicks => R(HangIn).Ticks; public static uint DropHangTicks => R(HangIn).AltTicks; public static uint PullUpTicks => R(PullUp).Ticks; public static uint HangShiftTicks => R(HangShift).Ticks;
    public const float HangDrop = 2.05f, HangGap = 0.36f, HangSpeed = 1.1f, HangMinH = 0.5f, HangMaxH = 2.4f, HangShimmy = 0.45f;
    public const float CoverReach = 2.5f, CoverGap = 0.38f, CoverLowRow = 0.6f, CoverHighRow = 1.5f, CoverSpeed = 2.2f, CoverPeek = 0.65f;
    public static uint CarAlignTicks => R(CarIn).PhaseA; public static uint CarInTicks => R(CarIn).Ticks; public static uint CarOutTicks => R(CarOut).Ticks;   // the clips (2.1 s / 2.3 s) at <= 1.3x   // walk to the door, then the enter clip; the exit clip
    // slice 9: moving cars (<= 5 m/s) can be entered (the door walk follows the car); an occupied one is jacked: the
    // jacker kicks the driver out at the door (AMGT KickOut / GetKickedOut clips, 100 ticks), then gets in
    public static uint JackTicks => R(Jacked).PhaseA;
    // slice 9 part 2: the passenger seat (right side) is the driver seat mirrored through the car's centre line; the
    // right door path and its enter / exit clips are the driver's mirrored (humanoid mirror at import); G shuffles over
    // to a free driver seat (ShuffleTicks, sliding across). SeatSide picks the side (0 left, 1 right).
    public static uint ShuffleTicks => R(Shuffle).Ticks;
    // bike / boat pass: door and seat come from the AbilityTable seat rows (SeatId: 0 driver, 1 passenger, 2 rider, 3 helm)
    public static float3 DoorLocalOf(byte side) => AbilityDefs.Seat(side).Door;
    public static float3 SeatLocalOf(byte side) => AbilityDefs.Seat(side).Seat;
    public static float RideOf(byte side) => AbilityDefs.Seat(side).Ride;
    // slice 11 part 3: push / pull a crate (Invector PushAction): F facing a crate side grabs it (server), the stick along
    // the push axis pushes (1 m/s) or pulls (0.8 m/s); the crate rides PushHold ahead of the player's centre (server
    // moves the crate ghost from the player's pose); a static wall or an edge ahead of the crate stops a push
    public const float PushReach = 1.0f, PushHold = 0.85f, PushSpeed = 1.0f, PullSpeed = 0.8f, CrateHalf = 0.5f;
    public static uint PushAlign => AbilityDefs.Modes.PushAlign;
    public static readonly float3 PassengerSeatLocal = new float3(0.4f, -0.3f, 0.1f);
    // ladders (slice 10; UCC Climbing LadderClimb clips): static bodies whose material carries LadderTag
    public const byte LadderTag = 1 << 1;
    public static uint LadderOnTicks => R(LadderOn).Ticks; public static uint LadderTopOnTicks => R(LadderOn).AltTicks; public static uint LadderOffTicks => R(LadderOff).Ticks;
    // swimming (slice 10 part 2; UCC Swimming numbers): water = non-colliding static volumes tagged WaterTag
    public const byte WaterTag = 1 << 2;
    public const float SwimStartDepth = 1.5f, SwimFloat = 1.2f, SwimStopDepth = 1.3f, SwimSpeed = 1.8f, SwimFast = 3f, DiveDepth = 3f, DiveMin = 1.6f, DiveDead = 0.2f;
    public const float LadderGap = 0.42f, LadderSpeed = 1.6f, LadderRung = 0.4f;
    public const float CarEntrySpeed = 5f;
    public const uint CoyoteTicks = 7, JumpBufferTicks = 8;   // feel pass (Celeste / most platformers): ~0.12 s late jump off an edge, ~0.13 s early press before landing
    // fall damage (traversal pass): HP per m/s of touchdown speed past FallDamageFrom (~6 m drop); ~24 m/s (~30 m) kills 100 HP
    public const float FallDamageFrom = 11f, FallDamagePerMs = 7.5f;
    // stealth takedown (slice 11; Invector StealthKill paired clips, 3.25 s): crouched + unarmed attack from
    // behind an unaware body within reach; the attacker steps to TakedownBehind behind it, the victim dies at TakedownKill
    public static uint TakedownTicks => R(Takedown).Ticks; public static uint TakedownKill => R(Takedown).PhaseB; public static uint TakedownAlign => R(Takedown).PhaseA;
    public const float TakedownBehind = 0.55f, TakedownReach = 1.5f;
    // pickup (slice 11 part 2; UCC PickupItemFloor): F next to a pickup: step to PickupStand in front of it, bend, take it at PickupGrab
    public static uint PickupTicks => R(Pickup).Ticks; public static uint PickupGrab => R(Pickup).PhaseB; public static uint PickupAlign => R(Pickup).PhaseA;
    public const uint PickupRespawn = 1800;   // world rule, not an ability timing
    public const float PickupReach = 1.3f, PickupStand = 0.45f;
    // parachute (slice 12; GTA V numbers, Invector Parachute clips): jump while falling fast with 12 m of air below opens it;
    // steady sink, glide along the stick (forward dives faster), crouch cuts it away, touching ground lands
    // free climb (slice 12 part 3; Invector FreeClimb clips): walls whose material carries ClimbTag; jump at one = cling
    // ClimbGap off it; the stick climbs (toward the wall = up) and shimmies; past the top = pull up; feet on ground = off
    public const byte ClimbTag = 1 << 3;
    public const float ClimbGap = 0.4f, ClimbSpeed = 1.0f, ClimbReach = 0.9f;
    // zipline (slice 12 part 2; Invector Zipline numbers): cables are static data (ZipA high -> ZipB low); jump with the
    // hands near one = hang ZipDrop under it and ride; speed grows with the distance ridden up to ZipMax; crouch drops
    [NoAutoStaticsCleanup]
    public static readonly float3[] ZipA = { new float3(-13.2f, 7.2f, 61f) }, ZipB = { new float3(6f, 2.75f, 61f) };
    public const float ZipDrop = 2.05f, ZipGrab = 0.75f, ZipMax = 10f, ZipStart = 2f, ZipAccel = 0.9f;
    public static float ZipSpeed(float s) => math.min(ZipMax, ZipStart + ZipAccel * s);
    public const float ParaMinOpen = 6f;   // the canopy needs this much clear air to open (Sol slice-13)
    public const float ParaMinFall = 4f, ParaMinAir = 12f, ParaSink = 4.5f, ParaSinkDive = 7f, ParaGlide = 5f, ParaDive = 9f, ParaIdleGlide = 3f;
    public static readonly float3 SeatLocal = new float3(-0.4f, -0.3f, 0.1f), DoorLocal = new float3(-1.3f, 0f, 0.1f);   // driver side (left)
    public static uint RollTicks => R(Roll).Ticks; public static uint HardLandTicks => R(HardLand).Ticks; public static uint VaultTicks => R(Vault).Ticks;
    // sprint slide (slice 12): crouch while sprinting; keeps the entry speed (ActH) and bleeds it to SlideEnd over the act
    public static uint SlideTicks => R(Slide).Ticks;
    public static float SlideMin => R(Slide).MinSpeed; public static float SlideMax => R(Slide).MaxSpeed; public static float SlideEnd => R(Slide).ExitSpeed;   // AbilityTable "slide" row
    public const float VaultMinH = 0.45f, VaultMaxH = 1.3f, VaultMaxDepth = 0.9f, VaultReach = 1.2f, VaultExitSpeed = 4f;
    public const float RollSpeed = 5.5f, LandRollSpeed = 8f, HardLandSpeed = 10.5f;   // BSCharacter main thresholds (m/s)
    // feel pass (agent default, owner may overrule): ground sharpness multipliers when speeding up / braking, sprint turn rate,
    // the fall speed that costs run speed on touchdown and the share kept
    public const float AccelSharp = 0.6f, BrakeSharp = 1.4f, SprintTurn = 0.45f, SoftLandSpeed = 5f, SoftLandKeep = 0.6f;
    public static uint Ticks(byte a) => a == None ? 0u : R(a).Ticks;
    public static bool Busy(byte a) => a != None;        // no fire, no jump, no new action
    /// Running at this tick: the processor clears an act after input ran, so input checks the expiry itself (Sol slice-2).
    /// Hanging counts as running for guns, melee and use (the hands are on the ledge).
    public static bool Running(in ThirdPersonCharacterControl c, uint tick) => (c.Mode != CharMode.None && c.Mode != CharMode.Cover) || ActRunning(c, tick);
    public static bool ActRunning(in ThirdPersonCharacterControl c, uint tick) => c.Act != None && (tick == 0 || tick - c.ActTick < TicksOf(c));
    public static uint TicksOf(in ThirdPersonCharacterControl c)
    {
        if (c.Act == CarIn && c.ActLen >= 1) return CarInTicks + JackTicks;
        if (c.Act == Jacked) return CarAlignTicks + JackTicks;
        var d = R(c.Act);
        return c.ActLen >= 1 && d.AltTicks != 0 ? d.AltTicks : (c.Act == None ? 0u : d.Ticks);
    }
    /// Guns: a running mode or act blocks the trigger unless its row allows fire (row permission, GAS-style).
    public static bool FireBlocked(in ThirdPersonCharacterControl c, uint tick)
        => (c.Mode != CharMode.None && c.Mode != CharMode.Cover) || (ActRunning(c, tick) && (R(c.Act).Flags & ActFlags.AllowFire) == 0);
}

[Serializable]
public struct ThirdPersonCharacterControl : IComponentData
{
    public float3 MoveVector;
    public bool Jump;
    public bool CoverPress;                 // this tick: take or leave cover
    public bool LetGo;                      // this tick, hanging: drop off the ledge (crouch)
    public bool CoverPop;                   // in cover and aiming / firing: low cover stands up, high cover steps out at its edge
    public bool Sprint;
    [GhostField] public byte Knocked;  // control lost (ragdoll); the capsule slides with friction
    [GhostField] public byte Seated;   // in a car: no character update
    [GhostField] public byte SeatSide; // SeatId: 0 driver, 1 passenger, 2 bike rider, 3 boat helm (+ FarSide: off by the mirrored door)
    public byte Frozen;                // collision under it not loaded yet (client streaming): hold still
    public byte Forced;                // melee lunge / dodge: ground velocity is ForcedVelocity this tick
    public float3 ForcedVelocity;
    public byte Strafe;                // guns / first person: face FaceYaw instead of the move direction
    public float FaceYaw;              // radians, 0 = +Z
    public float SpeedScale;           // ground speed factor (aim walk, backwards); 0 = 1
    [GhostField] public byte WantCrouch;  // the player's crouch toggle (predicted)
    [GhostField] public byte Crouched;    // the stance the capsule has (stands up only with head room)
    // ability action (slice 2+): one at a time, started at ActTick; ticks, not timers (rollback-safe)
    [GhostField] public byte Act;         // CharAct
    [GhostField] public uint ActTick;
    [GhostField(Quantization = 100)] public float3 ActDir;
    [GhostField(Quantization = 100)] public float PeakFall;
    [GhostField(Quantization = 1000)] public float3 ActPos;   // vault: start feet position
    [GhostField(Quantization = 1000)] public float ActH, ActLen;   // vault: obstacle top above the feet, horizontal travel
    // cover (slice 6): 0 none, 1 low (crouched behind, pops up to shoot), 2 high (steps out at an edge to shoot)
    [GhostField] public byte CoverSide;                             // side: 0 facing right along the wall, 1 left
    [GhostField] public Entity ActCar;                              // car in / jacked: the car whose door the path follows
    public Entity PushOn;                                           // server: the crate held
    [GhostField(Quantization = 100)] public float Depth;             // diving (Swim 2): the target depth under the surface (the stick along the camera pitch steers it)
    [GhostField] public uint GroundTick, JumpBufTick;               // feel: last grounded tick (coyote jump), last unspent air jump press (jump buffer)
    public float Pitch;                                             // input: the aim pitch (radians, + = up); the dive follows it
    // Step A of the ability system (docs/archive/reviews/2026-12-08-ability-system/ledger.md, Unreal Mover modes): the
    // sustained modes are one exclusive id + its variant, not one byte flag each. The old flag names stay as accessors:
    // reading gives the variant when that mode is on, writing non-zero switches to that mode, writing 0 ends it only if
    // it is the current mode.
    [GhostField] public byte Mode, ModeV;                            // CharMode, its variant (Swim 1 surface / 2 dive, Para 2 sky dive / 1 canopy, Zip cable + 1, Cover 1 low / 2 high)
    public byte Cover  { readonly get => Get(CharMode.Cover);  set => Set(CharMode.Cover, value); }
    public byte Hang   { readonly get => Get(CharMode.Hang);   set => Set(CharMode.Hang, value); }
    public byte Ladder { readonly get => Mode == CharMode.Surface && ModeV == CharMode.SurfLadder ? (byte)1 : (byte)0; set => SetV(CharMode.SurfLadder, value); }
    public byte Climb  { readonly get => Mode == CharMode.Surface && ModeV == CharMode.SurfWall ? (byte)1 : (byte)0;   set => SetV(CharMode.SurfWall, value); }
    void SetV(byte variant, byte v) { if (v != 0) { Mode = CharMode.Surface; ModeV = variant; } else if (Mode == CharMode.Surface && ModeV == variant) { Mode = CharMode.None; ModeV = 0; } }
    public byte Swim   { readonly get => Get(CharMode.Swim);   set => Set(CharMode.Swim, value); }
    public byte Para   { readonly get => Get(CharMode.Para);   set => Set(CharMode.Para, value); }
    public byte Zip    { readonly get => Get(CharMode.Zip);    set => Set(CharMode.Zip, value); }
    public byte Push   { readonly get => Get(CharMode.Push);   set => Set(CharMode.Push, value); }
    readonly byte Get(byte m) => Mode == m ? ModeV : (byte)0;
    void Set(byte m, byte v) { if (v != 0) { Mode = m; ModeV = v; } else if (Mode == m) { Mode = CharMode.None; ModeV = 0; } }
    public readonly bool Is(byte m) => Mode == m;
    [GhostField(Quantization = 1000)] public float3 CoverN;          // the wall's outward normal (flat)   // peak downward speed while airborne (landing roll / hard land)
}
