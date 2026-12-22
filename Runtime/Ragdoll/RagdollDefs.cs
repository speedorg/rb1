using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Ragdoll spike: data. One rig = 12 bodies + 18 joints in physics world 1.
// =====================================================================================

/// Animated = no rig (capsule + animation only). Puppet = rig on, pinned to the animation (PuppetMaster "Puppet").
/// Partial = flinch (pins lost locally, regaining). Stagger = balance kept by stepping (capture point inside reach).
/// Ragdoll = unpinned (PuppetMaster "Unpinned"). GetUp, Dead, Frozen as in PuppetMaster.
public enum RagdollState : byte { Animated, Puppet, Partial, Stagger, Ragdoll, GetUp, Dead, Frozen }
/// Wire values: append only. Contact = a physical collision measured by the rig (impulse already applied by physics).
/// KnockOut = the rig lost balance by itself (PuppetMaster knockOutDistance), local authority only.
public enum TriggerKind : byte { None, Hit, Shove, Car, Fall, Death, GetUp, Contact, KnockOut }
public enum RagdollAuthority : byte { Local, Server, Remote }

/// Live-tuning table (one singleton per world). Defaults = spike values.
public struct RagdollTuning : IComponentData
{
    // outcome thresholds (server-decidable)
    public float KnockdownImpulse;      // N·s at chest; region factors below
    public float HeadFactor, ChestFactor, LegFactor, ArmFactor;
    public float CarKnockdownSpeed;     // m/s
    public float FallRagdollSpeed;      // m/s downward while airborne
    public float HardLandSpeed;         // m/s landing speed that makes a leg flinch
    // pins / muscles (PuppetMaster equivalents)
    public float PinPow, PinDistanceFalloff, AngularPin;
    public float MuscleSpring;          // fraction of the angle error corrected per step (0..1)
    public float MuscleDamper;          // fraction of the relative angular velocity removed per step
    public float MaxMuscleDeltaW;       // rad/s clamp per step
    public float RagdollMuscle, DeadMuscle, FallMuscle;
    public float KillDuration;
    // partial (flinch)
    public float CollisionResistance, UnpinParents, UnpinChildren, RegainPinSpeed, FlinchImpulseScale;
    // knock / tether
    public float CharacterMass, KnockTransfer, KnockLift, CarTransfer, CarLift, CarSpin, CarMaxLaunch, KnockGroundSharpness;
    public float TetherRadius, TetherStiffness, TetherDamping;
    // settle / get-up
    public float SettleSpeed, SettleBodySpeed, SettleTime, MinRagdollTime, MaxRagdollTime;
    public float GetUpDuration, GetUpPinBlend, GetUpSnapMax, GetUpResistanceMult;
    public float FreezeDelay;
    // stability (PuppetMaster maxRigidbodyVelocity / PhysX maxAngularVelocity equivalents)
    public float MaxRelSpeed, MaxAngSpeed, MaxLocalHitDv;
    // PuppetMaster knock-out, fake-Euphoria balance / stagger / protective arms
    public float KnockOutDistance;      // m, a body with lost pin this far from its animated target = lost balance
    public float StaggerFraction;       // impulse >= StaggerFraction × knockdown (torso hits, shoves) → Stagger
    public float StaggerTransfer;       // capsule step-away speed per (impulse / mass)
    public float StaggerTime;           // s of stepping before control returns
    public float StaggerLegPin;         // leg pin while stepping
    public float ProtectMuscle, ProtectTime; // protective arms while falling (Euphoria catch-fall)
    public float MinContactImpulse;     // N·s, smaller physical contacts are ignored
    // joint projection (PhysX projection equivalent): applied after each step
    public float ProjectAngleDeg, ProjectDistance;
    // idle puppet sleep (ViceEcs): a fully pinned puppet this long in Puppet turns kinematic on its targets, joints off (0 = never)
    public float PuppetSleepAfter;
    // pool
    public int PoolSize;

    public static RagdollTuning Default => new RagdollTuning
    {
        KnockdownImpulse = 50f, HeadFactor = 0.8f, ChestFactor = 1f, LegFactor = 0.7f, ArmFactor = 1.5f,
        CarKnockdownSpeed = 3f, FallRagdollSpeed = 13.5f, HardLandSpeed = 6f,   // slice 2: 8..13.5 m/s lands as a roll or hard landing (CharAct); ragdoll only past ~9 m
        PinPow = 4f, PinDistanceFalloff = 5f, AngularPin = 1f,
        MuscleSpring = 0.25f, MuscleDamper = 0.5f, MaxMuscleDeltaW = 30f,
        RagdollMuscle = 0.3f, DeadMuscle = 0.05f, FallMuscle = 0.6f, KillDuration = 0.5f,
        CollisionResistance = 15f, UnpinParents = 0.5f, UnpinChildren = 0.7f, RegainPinSpeed = 1.5f, FlinchImpulseScale = 0.5f,
        CharacterMass = 80f, KnockTransfer = 1.0f, KnockLift = 1.0f, CarTransfer = 1.05f, CarLift = 0.2f, CarSpin = 0.5f, CarMaxLaunch = 9f, KnockGroundSharpness = 3f,
        TetherRadius = 1.0f, TetherStiffness = 40f, TetherDamping = 8f,
        SettleSpeed = 0.25f, SettleBodySpeed = 0.6f, SettleTime = 0.4f, MinRagdollTime = 1.0f, MaxRagdollTime = 8f,
        GetUpDuration = 1.4f, GetUpPinBlend = 0.4f, GetUpSnapMax = 2.0f, GetUpResistanceMult = 2f,
        FreezeDelay = 0.5f,
        MaxRelSpeed = 12f, MaxAngSpeed = 25f, MaxLocalHitDv = 5f,
        KnockOutDistance = 0.45f, StaggerFraction = 0.7f, StaggerTransfer = 3f, StaggerTime = 0.9f, StaggerLegPin = 0.6f,
        ProtectMuscle = 0.7f, ProtectTime = 1.0f, MinContactImpulse = 4f,
        ProjectAngleDeg = 8f, ProjectDistance = 0.03f,
        PuppetSleepAfter = 0.5f,
        PoolSize = 32,
    };
}

/// One event that takes control away. Whoever owns the character (local or server) writes it; Seq bumps per event.
/// Replicated in multiplayer (see RagdollNet): this is all the network carries for a knockdown.
/// The only ragdoll data on the wire: the server writes it, every client simulates its own rig from it.
[GhostComponent(PrefabType = GhostPrefabType.All)]
public struct RagdollTrigger : IComponentData
{
    [GhostField] public uint Seq;
    [GhostField] public TriggerKind Kind;
    [GhostField] public byte Body;                          // RigDef body index hit (Hit/Shove)
    [GhostField(Quantization = 100)] public float3 Impulse; // N·s world (Hit/Shove), car velocity m/s (Car)
    [GhostField(Quantization = 100)] public float3 Point;   // world hit point
    [GhostField] public uint Tick;                          // tick the event happened (multiplayer: server tick)
    [GhostField] public uint Seed;
    [GhostField] public RagdollState Outcome;               // decided by the owner (Animated = not decided: decide locally)
}

/// Per character ragdoll state. Lives on the Character Controller capsule entity.
public struct RagdollCharacter : IComponentData
{
    public RagdollAuthority Authority;
    public RagdollState State;
    public Entity Rig;             // Entity.Null = animated only
    public uint LastSeq;
    public float StateTime;        // seconds in current state
    public float SinceTrigger;
    public float SettleTimer;
    public float AnimTime;
    public float MuscleMul;        // current global muscle weight
    public byte Prone;             // get-up side
    public byte FallPose;          // brace / protect head active
    public byte Knocked;           // capsule control locked
    public uint Seed;
    public float3 GetUpYawDir;     // facing chosen at get-up
    public float AirMaxDownSpeed;  // fall tracking
    public byte WasGrounded;
    public byte KeepRig;           // 1 = PuppetMaster style: the rig stays on (Puppet) between events
    public float3 StaggerVel;      // capsule step-away velocity while staggering
    public byte Asleep;            // idle puppet: bodies kinematic on their targets, joints disabled (RagdollTriggerSystem.Sleep)
}


/// Measurements for the course (one per character).
public struct RagdollMetrics : IComponentData
{
    public RagdollState Entered;      // highest state entered for the last trigger
    public float TriggerTime, SettleTime, GetUpStartTime, ReleaseTime, FreezeTime;
    public float HipsCapsuleBeforeSnap, HipsCapsuleAfterSnap, SnapDistance;
    public float MaxBodySpeed, MaxJointSeparation, MaxLimitOvershootDeg;
    public int ActiveFrames, LimitViolationFrames, NaNFrames;
    public int ProjectedFrames;       // frames where joint projection had to correct a joint
    public float MaxRawOvershootDeg;  // limit overshoot before projection
    public int AnimOnlyFallbacks;
    public float FastAt;              // StateTime when a body first went faster than 30 m/s (diagnostics)
    public int FastBody, FastFrame;
    public RagdollState FastState;
    public int ViolRagdoll, ViolGetUp, ViolOther;   // limit-violation frames by state
    public int WorstJoint;                          // body index with the most violation frames (last seen max)
    public float StartPoseErr;                      // m: animated start pose vs procedural pose at activation
    public byte Settled, GotUp, Released, Frozen;
    public float3 HipsAtSettle;
    public byte KoBody;               // 1 + body that triggered an emergent knock-out (0 = none), debug
    public float KoDist;
}

/// Rig root entity (not a physics body).
public struct RagdollRig : IComponentData
{
    public Entity Character;
    public int Index;          // pool index (collision group)
    public byte InUse;
    public float AcquireTime;  // for steal order
    public float FrozenAt;
}

[InternalBufferCapacity(12)]
public struct RigBody : IBufferElementData
{
    public Entity Body;
    public float Pin;          // 0..1 pin weight multiplier (PuppetMaster pinWeightMlp)
    public float3 TargetPos, PrevTargetPos;
    public quaternion TargetRot, PrevTargetRot;
}

[InternalBufferCapacity(18)]
public struct RigJoint : IBufferElementData { public Entity Joint; }

/// Marks a ragdoll body (for the monitor).
public struct RagdollBodyTag : IComponentData { public Entity Rig; public int Index; }

/// Pool singleton: rig root entities.
public struct RagdollPoolTag : IComponentData { }
[InternalBufferCapacity(0)]
public struct RagdollPoolEntry : IBufferElementData { public Entity Rig; }

/// Kinematic proxies in the ragdoll world (cars). Course moves them.
public struct RagdollKinematicProxy : IComponentData { public float3 Velocity; }

/// Rig definition: 80 kg humanoid, 1.8 m, faces +Z, left = -X. Bind pose: all bodies unrotated.
public static class RigDef
{
    public const int BodyCount = 12;
    public const int Pelvis = 0, Abdomen = 1, Chest = 2, Head = 3, UpperArmL = 4, ForearmL = 5, UpperArmR = 6, ForearmR = 7,
        ThighL = 8, ShinL = 9, ThighR = 10, ShinR = 11;
    public enum Shape : byte { Box, Capsule, Sphere }
    public enum JointType : byte { None, Cone, Hinge }

    public struct Body
    {
        public int Parent;
        public Shape Shape;
        public float3 Size;      // box half extents | capsule (radius, halfSegment, 0) | sphere (radius)
        public float Mass;
        public float3 Center;    // bind position of the body centre above the feet
        public float3 Pivot;     // bind position of the joint to the parent
        public JointType Joint;
        public float3 Axis;      // twist / hinge axis (parent frame = world frame in bind)
        public float Cone;       // degrees (cone joints)
        public float2 Twist;     // degrees, twist range (cone) or hinge range
        public byte Region;      // 0 head, 1 chest/abdomen/pelvis, 2 arms, 3 legs
    }

    [NoAutoStaticsCleanup]
    public static readonly Body[] Bodies =
    {
        new Body { Parent = -1, Shape = Shape.Box, Size = new float3(0.16f, 0.10f, 0.10f), Mass = 12f, Center = new float3(0, 0.95f, 0), Pivot = new float3(0, 0.95f, 0), Region = 1 },
        new Body { Parent = Pelvis, Shape = Shape.Capsule, Size = new float3(0.12f, 0.02f, 0), Mass = 10f, Center = new float3(0, 1.15f, 0), Pivot = new float3(0, 1.05f, 0), Joint = JointType.Cone, Axis = new float3(0, 1, 0), Cone = 35, Twist = new float2(-20, 20), Region = 1 },
        new Body { Parent = Abdomen, Shape = Shape.Box, Size = new float3(0.17f, 0.13f, 0.11f), Mass = 15f, Center = new float3(0, 1.38f, 0), Pivot = new float3(0, 1.25f, 0), Joint = JointType.Cone, Axis = new float3(0, 1, 0), Cone = 25, Twist = new float2(-20, 20), Region = 1 },
        new Body { Parent = Chest, Shape = Shape.Sphere, Size = new float3(0.11f, 0, 0), Mass = 5.5f, Center = new float3(0, 1.63f, 0), Pivot = new float3(0, 1.51f, 0), Joint = JointType.Cone, Axis = new float3(0, 1, 0), Cone = 45, Twist = new float2(-45, 45), Region = 0 },
        new Body { Parent = Chest, Shape = Shape.Capsule, Size = new float3(0.05f, 0.09f, 0), Mass = 2.5f, Center = new float3(-0.21f, 1.32f, 0), Pivot = new float3(-0.21f, 1.46f, 0), Joint = JointType.Cone, Axis = new float3(0, -1, 0), Cone = 110, Twist = new float2(-60, 60), Region = 2 },
        new Body { Parent = UpperArmL, Shape = Shape.Capsule, Size = new float3(0.045f, 0.12f, 0), Mass = 2f, Center = new float3(-0.21f, 1.01f, 0), Pivot = new float3(-0.21f, 1.18f, 0), Joint = JointType.Hinge, Axis = new float3(1, 0, 0), Twist = new float2(-140, 0), Region = 2 },
        new Body { Parent = Chest, Shape = Shape.Capsule, Size = new float3(0.05f, 0.09f, 0), Mass = 2.5f, Center = new float3(0.21f, 1.32f, 0), Pivot = new float3(0.21f, 1.46f, 0), Joint = JointType.Cone, Axis = new float3(0, -1, 0), Cone = 110, Twist = new float2(-60, 60), Region = 2 },
        new Body { Parent = UpperArmR, Shape = Shape.Capsule, Size = new float3(0.045f, 0.12f, 0), Mass = 2f, Center = new float3(0.21f, 1.01f, 0), Pivot = new float3(0.21f, 1.18f, 0), Joint = JointType.Hinge, Axis = new float3(1, 0, 0), Twist = new float2(-140, 0), Region = 2 },
        new Body { Parent = Pelvis, Shape = Shape.Capsule, Size = new float3(0.075f, 0.13f, 0), Mass = 9f, Center = new float3(-0.1f, 0.69f, 0), Pivot = new float3(-0.1f, 0.90f, 0), Joint = JointType.Cone, Axis = new float3(0, -1, 0), Cone = 100, Twist = new float2(-30, 30), Region = 3 },
        new Body { Parent = ThighL, Shape = Shape.Capsule, Size = new float3(0.06f, 0.15f, 0), Mass = 5f, Center = new float3(-0.1f, 0.26f, 0), Pivot = new float3(-0.1f, 0.48f, 0), Joint = JointType.Hinge, Axis = new float3(1, 0, 0), Twist = new float2(0, 140), Region = 3 },
        new Body { Parent = Pelvis, Shape = Shape.Capsule, Size = new float3(0.075f, 0.13f, 0), Mass = 9f, Center = new float3(0.1f, 0.69f, 0), Pivot = new float3(0.1f, 0.90f, 0), Joint = JointType.Cone, Axis = new float3(0, -1, 0), Cone = 100, Twist = new float2(-30, 30), Region = 3 },
        new Body { Parent = ThighR, Shape = Shape.Capsule, Size = new float3(0.06f, 0.15f, 0), Mass = 5f, Center = new float3(0.1f, 0.26f, 0), Pivot = new float3(0.1f, 0.48f, 0), Joint = JointType.Hinge, Axis = new float3(1, 0, 0), Twist = new float2(0, 140), Region = 3 },
    };

    /// The default rig scaled to a skeleton: pivots placed at the given bind joint positions (feet at y = 0, faces +Z,
    /// arms hanging down). Index order = body order; joint[i] = the bone where body i starts (pelvis: hips centre).
    /// head top = y of the head top. Shapes keep their default radii scaled by height.
    public static Body[] FromJoints(float3[] joint, float3 handEndL, float3 handEndR, float3 footEndL, float3 footEndR, float headTop)
    {
        var r = (Body[])Bodies.Clone();
        float k = headTop / 1.8f;
        for (int i = 0; i < BodyCount; i++) { r[i].Size *= k; r[i].Mass = Bodies[i].Mass; r[i].Pivot = joint[i]; }
        float3 End(int i) => i switch
        {
            Pelvis => joint[Abdomen],
            Abdomen => joint[Chest],
            Chest => joint[Head],
            Head => new float3(joint[Head].x, headTop, joint[Head].z),
            UpperArmL => joint[ForearmL], ForearmL => handEndL,
            UpperArmR => joint[ForearmR], ForearmR => handEndR,
            ThighL => joint[ShinL], ShinL => footEndL,
            ThighR => joint[ShinR], _ => footEndR,
        };
        for (int i = 0; i < BodyCount; i++)
        {
            float3 a = joint[i], b = End(i);
            if (i == Pelvis) { r[i].Center = (joint[ThighL] + joint[ThighR]) * 0.5f * new float3(1, 0, 1) + new float3(0, (joint[ThighL].y + joint[Abdomen].y) * 0.5f, 0); r[i].Pivot = r[i].Center; continue; }
            r[i].Center = (a + b) * 0.5f;
            float len = math.length(b - a);
            if (r[i].Shape == Shape.Capsule) r[i].Size.y = math.max(0.01f, len * 0.5f - r[i].Size.x);
            else if (r[i].Shape == Shape.Sphere) r[i].Size.x = len * 0.5f;
            else r[i].Size.y = len * 0.5f;
        }
        // limb axes stay vertical in the bind (arms down): snap x/z of the limb ends to the pivot
        foreach (int i in new[] { UpperArmL, ForearmL, UpperArmR, ForearmR, ThighL, ShinL, ThighR, ShinR })
        {
            r[i].Center.x = r[i].Pivot.x; r[i].Center.z = r[i].Pivot.z;
        }
        return r;
    }

    public static int JointCount
    {
        get { int n = 0; for (int i = 1; i < BodyCount; i++) n += Bodies[i].Joint == JointType.Cone ? 2 : 1; return n; }
    }

    /// Burst-friendly copy.
    public struct Blob
    {
        public BlobArray<Body> Bodies;
    }

    public static BlobAssetReference<Blob> CreateBlob(Body[] src = null)
    {
        src ??= Bodies;
        var b = new BlobBuilder(Allocator.Temp);
        ref var root = ref b.ConstructRoot<Blob>();
        var arr = b.Allocate(ref root.Bodies, BodyCount);
        for (int i = 0; i < BodyCount; i++) arr[i] = src[i];
        var r = b.CreateBlobAssetReference<Blob>(Allocator.Persistent);
        b.Dispose();
        return r;
    }

    /// Hops between two bodies in the tree (for unpin falloff), and whether j is an ancestor of i.
    public static int Hops(ref BlobArray<Body> bodies, int a, int b, out bool bIsAncestorOfA)
    {
        bIsAncestorOfA = false;
        int da = 0; for (int x = a; x >= 0; x = bodies[x].Parent) { if (x == b) { bIsAncestorOfA = true; return da; } da++; }
        int db = 0; for (int y = b; y >= 0; y = bodies[y].Parent)
        {
            int dd = 0; for (int x = a; x >= 0; x = bodies[x].Parent) { if (x == y) return dd + db; dd++; }
            db++;
        }
        return 99;
    }
}

public struct RigDefBlob : IComponentData { public BlobAssetReference<RigDef.Blob> Value; }
