using System.Collections.Generic;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using Unity.Scripting.LifecycleManagement;

/// Creates spike content by code (no baking): rig pool, Character Controller capsules, statics, kinematic proxies.
public static partial class RagdollFactory
{
    public const uint LayerStatic = Layers.Static, LayerCapsule = Layers.Capsule, LayerRagdoll = Layers.Ragdoll, LayerProxy = Layers.Proxy;

    public static void SetupWorld(EntityManager em, RagdollTuning tuning, bool carProxies, RigDef.Body[] defs = null)
    {
        defs ??= RigDef.Bodies;
        var owner = em.World.GetOrCreateSystemManaged<RagdollBlobOwner>();
        var def = RigDef.CreateBlob(defs);
        owner.Defs.Add(def);
        var s = em.CreateEntity();
        em.AddComponentData(s, tuning);
        em.AddComponentData(s, new RigDefBlob { Value = def });
        em.AddComponentData(s, new RagdollWorldConfig { CarProxies = (byte)(carProxies ? 1 : 0) });
        em.AddComponentData(s, new RagdollTickControl { Dt = 1f / 60f });
        em.AddComponentData(s, new RagdollProfile { NoSplit = 1 });   // timers fence every job: off in the game, a bench turns them on
        em.AddComponent<RagdollPoolTag>(s);
        var pool = em.AddBuffer<RagdollPoolEntry>(s);
        var rigs = new NativeList<Entity>(tuning.PoolSize, Allocator.Temp);
        for (int i = 0; i < tuning.PoolSize; i++) rigs.Add(CreateRig(em, i, owner, defs));
        pool = em.GetBuffer<RagdollPoolEntry>(s);
        foreach (var r in rigs) pool.Add(new RagdollPoolEntry { Rig = r });
    }

    static BlobAssetReference<Collider> BodyCollider(in RigDef.Body b, CollisionFilter f, Material m)
    {
        switch (b.Shape)
        {
            case RigDef.Shape.Box:
                return BoxCollider.Create(new BoxGeometry { Center = 0, Orientation = quaternion.identity, Size = b.Size * 2f, BevelRadius = 0.02f }, f, m);
            case RigDef.Shape.Capsule:
                return CapsuleCollider.Create(new CapsuleGeometry { Vertex0 = new float3(0, -b.Size.y, 0), Vertex1 = new float3(0, b.Size.y, 0), Radius = b.Size.x }, f, m);
            default:
                return SphereCollider.Create(new SphereGeometry { Center = 0, Radius = b.Size.x }, f, m);
        }
    }

    /// Dynamic mass with the inertia "fattened": every axis at least InertiaFloor × the largest axis. Thin limbs have a
    /// tiny inertia about their long axis, which the solver cannot hold against the joint limits.
    [AutoStaticsCleanup]
    public static float InertiaFloor = 0f; // fattening made lying ragdolls flip through limits (probe 2026-12-02)
    public static PhysicsMass BodyMass(BlobAssetReference<Collider> col, float mass)
    {
        var pm = PhysicsMass.CreateDynamic(col.Value.MassProperties, mass);
        if (InertiaFloor > 0f)
        {
            float3 I = 1f / pm.InverseInertia;
            float floor = math.cmax(I) * InertiaFloor;
            pm.InverseInertia = 1f / math.max(I, floor);
        }
        return pm;
    }

    public static Entity CreateRig(EntityManager em, int index, RagdollBlobOwner owner, RigDef.Body[] defs)
    {
        var filter = new CollisionFilter { BelongsTo = LayerRagdoll, CollidesWith = ~LayerCapsule, GroupIndex = -(index + 1) };
        var mat = Material.Default;
        mat.Friction = 0.7f; mat.Restitution = 0f;

        var rig = em.CreateEntity();
        em.AddComponentData(rig, new RagdollRig { Index = index });
        var bodies = new NativeArray<Entity>(RigDef.BodyCount, Allocator.Temp);
        for (int i = 0; i < RigDef.BodyCount; i++)
        {
            var d = defs[i];
            var col = BodyCollider(d, filter, mat);
            owner.Colliders.Add(col);
            var e = em.CreateEntity();
            em.AddComponentData(e, LocalTransform.FromPosition(new float3(0, -100 - index * 3, 0) + d.Center));
            em.AddComponentData(e, new PhysicsCollider { Value = col });
            em.AddComponentData(e, new PhysicsVelocity());
            em.AddComponentData(e, BodyMass(col, d.Mass));
            em.AddComponentData(e, new PhysicsDamping { Linear = 0.02f, Angular = 0.1f });
            em.AddComponentData(e, new PhysicsGravityFactor { Value = 1f });
            em.AddComponentData(e, new RagdollBodyTag { Rig = rig, Index = i });
            em.AddSharedComponent(e, new PhysicsWorldIndex(1));
            bodies[i] = e;
        }
        var bb = em.AddBuffer<RigBody>(rig);
        for (int i = 0; i < RigDef.BodyCount; i++) bb.Add(new RigBody { Body = bodies[i], TargetRot = quaternion.identity, PrevTargetRot = quaternion.identity });

        var joints = new NativeList<Entity>(RigDef.JointCount, Allocator.Temp);
        for (int i = 1; i < RigDef.BodyCount; i++)
        {
            var d = defs[i];
            var p = defs[d.Parent];
            float3 axis = d.Axis;
            float3 perp = math.abs(axis.z) > 0.9f ? new float3(1, 0, 0) : new float3(0, 0, 1);
            var fa = new BodyFrame { Position = d.Pivot - p.Center, Axis = axis, PerpendicularAxis = perp };
            var fb = new BodyFrame { Position = d.Pivot - d.Center, Axis = axis, PerpendicularAxis = perp };
            if (d.Joint == RigDef.JointType.Hinge)
            {
                var j = PhysicsJoint.CreateLimitedHinge(fa, fb, new Math.FloatRange(-math.radians(d.Twist.y), -math.radians(d.Twist.x)));
                // Unity Physics measures the hinge angle with the opposite sign to RigDef (checked by the monitor)
                joints.Add(CreateJoint(em, bodies[d.Parent], bodies[i], j));
            }
            else
            {
                float cone = math.radians(d.Cone);
                PhysicsJoint.CreateRagdoll(fa, fb, cone, new Math.FloatRange(-math.min(cone, math.PI / 2 - 0.01f), math.min(cone, math.PI / 2 - 0.01f)),
                    new Math.FloatRange(math.radians(d.Twist.x), math.radians(d.Twist.y)), out var j0, out var j1);
                joints.Add(CreateJoint(em, bodies[d.Parent], bodies[i], j0));
                joints.Add(CreateJoint(em, bodies[d.Parent], bodies[i], j1));
            }
        }
        em.AddBuffer<RigLocalTarget>(rig);
        var jb = em.AddBuffer<RigJoint>(rig);
        foreach (var j in joints) jb.Add(new RigJoint { Joint = j });

        // parked: Disabled bodies and joints are not in any physics world
        em.AddComponent<Disabled>(bodies);
        em.AddComponent<Disabled>(joints.AsArray());
        return rig;
    }

    static Entity CreateJoint(EntityManager em, Entity a, Entity b, PhysicsJoint j)
    {
        var e = em.CreateEntity();
        em.AddComponentData(e, new PhysicsConstrainedBodyPair(a, b, false));
        em.AddComponentData(e, j);
        em.AddSharedComponent(e, new PhysicsWorldIndex(1));
        return e;
    }

    [NoAutoStaticsCleanup]
    public static BlobAssetReference<Collider> s_CapsuleShape;

    public static Entity CreateCharacter(EntityManager em, float3 pos, quaternion rot, RagdollAuthority auth, bool withCC = true)
    {
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.FromPositionRotation(pos, rot));
        em.AddComponentData(e, new RagdollTrigger());
        AddCharacter(em, e, auth, withCC);
        return e;
    }

    /// Adds the capsule (Character Controller, if withCC) and ragdoll character data to an entity that has LocalTransform + RagdollTrigger.
    public const float StandTop = 1.8f, CrouchTop = 1.15f;   // capsule tops (m above the feet)

    public static void AddCharacter(EntityManager em, Entity e, RagdollAuthority auth, bool withCC)
    {
        var owner = em.World.GetOrCreateSystemManaged<RagdollBlobOwner>();
        if (withCC)
        {
            var filter = new CollisionFilter { BelongsTo = LayerCapsule, CollidesWith = Layers.CapsuleCollides };
            var col = CapsuleCollider.Create(new CapsuleGeometry { Vertex0 = new float3(0, 0.3f, 0), Vertex1 = new float3(0, 1.5f, 0), Radius = 0.3f }, filter);
            owner.Colliders.Add(col);
            var crouch = CapsuleCollider.Create(new CapsuleGeometry { Vertex0 = new float3(0, 0.3f, 0), Vertex1 = new float3(0, CrouchTop - 0.3f, 0), Radius = 0.3f }, filter);
            owner.Colliders.Add(crouch);
            var sweepF = new CollisionFilter { BelongsTo = Layers.Dummy, CollidesWith = Layers.Static | Layers.Car };
            var sweepS = CapsuleCollider.Create(new CapsuleGeometry { Vertex0 = new float3(0, 0.3f, 0), Vertex1 = new float3(0, 1.5f, 0), Radius = 0.3f }, sweepF);
            var sweepC = CapsuleCollider.Create(new CapsuleGeometry { Vertex0 = new float3(0, 0.3f, 0), Vertex1 = new float3(0, CrouchTop - 0.3f, 0), Radius = 0.3f }, sweepF);
            owner.Colliders.Add(sweepS); owner.Colliders.Add(sweepC);
            em.AddComponentData(e, new PhysicsCollider { Value = col });
            em.AddSharedComponent(e, new PhysicsWorldIndex(0));
            var props = AuthoringKinematicCharacterProperties.GetDefault();
            props.InterpolatePosition = false; props.InterpolateRotation = false;
            KinematicCharacterUtilities.CreateCharacter(em, e, props);
            em.AddComponentData(e, new ThirdPersonCharacterComponent
            {
                RotationSharpness = 25f, GroundMaxSpeed = MoveSpeeds.Walk, SprintMaxSpeed = MoveSpeeds.Sprint, GroundedMovementSharpness = 15f, AirAcceleration = 0f, AirMaxSpeed = 6f,
                AirDrag = 0f, JumpSpeed = 6f, Gravity = new float3(0, -9.81f, 0), PreventAirAccelerationAgainstUngroundedHits = true,
                StepAndSlopeHandling = BasicStepAndSlopeHandlingParameters.GetDefault(),
                KnockGroundSharpness = 3f,
                CrouchSpeedScale = 0.4f, StandCollider = col, CrouchCollider = crouch, SweepStand = sweepS, SweepCrouch = sweepC,
            });
            em.AddComponentData(e, new ThirdPersonCharacterControl());
        }
        em.AddComponentData(e, new RagdollCharacter { Authority = auth, MuscleMul = 1f });
        em.AddComponentData(e, new RagdollMetrics());
    }

    /// Kinematic hit capsule in physics world 0 (what a netcode client has for a ghost ped): rays and cars hit it,
    /// the owner turns the hit into a trigger. The LOD parks it outside the stepped worlds for far peds.
    public static void AddHitCapsule(EntityManager em, Entity e)
    {
        var owner = em.World.GetOrCreateSystemManaged<RagdollBlobOwner>();
        var filter = new CollisionFilter { BelongsTo = LayerCapsule, CollidesWith = ~LayerRagdoll };
        var col = CapsuleCollider.Create(new CapsuleGeometry { Vertex0 = new float3(0, 0.3f, 0), Vertex1 = new float3(0, 1.5f, 0), Radius = 0.3f }, filter);
        owner.Colliders.Add(col);
        em.AddComponentData(e, new PhysicsCollider { Value = col });
        em.AddComponentData(e, new PhysicsVelocity());
        em.AddComponentData(e, PhysicsMass.CreateKinematic(col.Value.MassProperties));
        em.AddSharedComponent(e, new PhysicsWorldIndex(0));
    }

    public static Entity CreateStaticBox(EntityManager em, float3 center, float3 halfExtents, quaternion rot)
    {
        var owner = em.World.GetOrCreateSystemManaged<RagdollBlobOwner>();
        var mat = Material.Default; mat.Friction = 0.8f;
        var col = BoxCollider.Create(new BoxGeometry { Center = 0, Orientation = quaternion.identity, Size = halfExtents * 2f, BevelRadius = 0.01f },
            new CollisionFilter { BelongsTo = LayerStatic, CollidesWith = ~0u }, mat);
        owner.Colliders.Add(col);
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.FromPositionRotation(center, rot));
        em.AddComponentData(e, new PhysicsCollider { Value = col });
        em.AddSharedComponent(e, new PhysicsWorldIndex(0));
        return e;
    }

    /// Kinematic box in the ragdoll world (e.g. a car); the course moves it with RagdollKinematicProxy.Velocity.
    public static Entity CreateProxyBox(EntityManager em, float3 center, float3 halfExtents, bool collide = true)
    {
        var owner = em.World.GetOrCreateSystemManaged<RagdollBlobOwner>();
        var mat = Material.Default; mat.Friction = 0.5f;
        mat.CollisionResponse = CollisionResponsePolicy.CollideRaiseCollisionEvents;
        var col = BoxCollider.Create(new BoxGeometry { Center = 0, Orientation = quaternion.identity, Size = halfExtents * 2f, BevelRadius = 0.05f },
            new CollisionFilter { BelongsTo = LayerProxy, CollidesWith = collide ? LayerRagdoll : 0u }, mat);
        owner.Colliders.Add(col);
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.FromPosition(center));
        em.AddComponentData(e, new PhysicsCollider { Value = col });
        em.AddComponentData(e, new PhysicsVelocity());
        em.AddComponentData(e, PhysicsMass.CreateKinematic(col.Value.MassProperties));
        em.AddComponentData(e, new RagdollKinematicProxy());
        em.AddSharedComponent(e, new PhysicsWorldIndex(1));
        return e;
    }
}

public static class RagdollProjectiles
{
    /// Dynamic ball in the ragdoll world that really collides (PuppetMaster-style hit): the rig measures the contact impulse.
    public static Entity CreateBall(EntityManager em, float3 pos, float3 vel, float radius = 0.11f, float mass = 1f)
    {
        var owner = em.World.GetOrCreateSystemManaged<RagdollBlobOwner>();
        var mat = Material.Default; mat.Friction = 0.4f; mat.Restitution = 0.5f;
        mat.CollisionResponse = CollisionResponsePolicy.CollideRaiseCollisionEvents;
        var col = SphereCollider.Create(new SphereGeometry { Center = 0, Radius = radius },
            new CollisionFilter { BelongsTo = RagdollFactory.LayerProxy, CollidesWith = RagdollFactory.LayerRagdoll | RagdollFactory.LayerStatic }, mat);
        owner.Colliders.Add(col);
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.FromPosition(pos));
        em.AddComponentData(e, new PhysicsCollider { Value = col });
        em.AddComponentData(e, new PhysicsVelocity { Linear = vel });
        em.AddComponentData(e, PhysicsMass.CreateDynamic(col.Value.MassProperties, mass));
        em.AddComponentData(e, new PhysicsDamping { Linear = 0.01f, Angular = 0.05f });
        em.AddComponentData(e, new RagdollProjectile());
        em.AddSharedComponent(e, new PhysicsWorldIndex(1));
        return e;
    }
}

/// A body in the ragdoll world whose contacts with rigs become Contact triggers.
public struct RagdollProjectile : IComponentData { }

public struct RagdollWorldConfig : IComponentData { public byte CarProxies; }

/// Owns collider and definition blobs created by code; disposes them with the world.
[DisableAutoCreation]
public partial class RagdollBlobOwner : SystemBase
{
    public readonly List<BlobAssetReference<Collider>> Colliders = new();
    public readonly List<BlobAssetReference<RigDef.Blob>> Defs = new();
    protected override void OnUpdate() { }
    protected override void OnDestroy()
    {
        foreach (var c in Colliders) if (c.IsCreated) c.Dispose();
        foreach (var d in Defs) if (d.IsCreated) d.Dispose();
        Colliders.Clear(); Defs.Clear();
    }
}
