using System.Collections.Generic;

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;


/// Closest ray hit that skips one rigid body (the car's own chassis).
public struct IgnoreBodyClosestHit : ICollector<RaycastHit>
{
    public int Ignore;
    public bool EarlyOutOnFirstHit => false;
    public float MaxFraction { get; private set; }
    public int NumHits { get; private set; }
    public RaycastHit Hit;
    public IgnoreBodyClosestHit(int ignore) { Ignore = ignore; MaxFraction = 1f; NumHits = 0; Hit = default; }
    public bool AddHit(RaycastHit hit)
    {
        if (hit.RigidBodyIndex == Ignore) return false;
        MaxFraction = hit.Fraction; Hit = hit; NumHits = 1;
        return true;
    }
}

/// Owns collider blobs made by code; disposes them with the world.
[DisableAutoCreation]
public partial class VehicleBlobOwner : SystemBase
{
    public readonly List<BlobAssetReference<Collider>> Colliders = new();
    public readonly Dictionary<string, BlobAssetReference<Collider>> Shared = new();
    protected override void OnUpdate() { }
    protected override void OnDestroy()
    {
        foreach (var c in Colliders) if (c.IsCreated) c.Dispose();
        Colliders.Clear(); Shared.Clear();
    }
}

/// Builds cars and course geometry by code (no baking), so the course and netcode use the exact same entities.
public static class VehicleFactory
{
    static VehicleBlobOwner Owner(EntityManager em) => em.World.GetOrCreateSystemManaged<VehicleBlobOwner>();

    public static BlobAssetReference<Collider> ChassisCollider(EntityManager em, in VehicleHandling h, uint belongs = VehicleLayers.Car)
    {
        var o = Owner(em);
        string key = $"chassis{h.HalfExtents}{belongs}";
        if (o.Shared.TryGetValue(key, out var c)) return c;
        var mat = Material.Default;
        mat.Friction = 0.35f; mat.Restitution = 0.05f;
        mat.CollisionResponse = CollisionResponsePolicy.CollideRaiseCollisionEvents;
        c = BoxCollider.Create(new BoxGeometry { Center = 0, Orientation = quaternion.identity, Size = h.HalfExtents * 2f, BevelRadius = 0.06f },
            new CollisionFilter { BelongsTo = belongs, CollidesWith = Layers.CarCollides }, mat);
        o.Colliders.Add(c); o.Shared[key] = c;
        return c;
    }

    public static PhysicsMass ChassisMass(BlobAssetReference<Collider> col, in VehicleHandling h)
    {
        var pm = PhysicsMass.CreateDynamic(col.Value.MassProperties, h.Mass);
        pm.InverseInertia /= math.max(0.1f, h.InertiaScale);
        pm.CenterOfMass = h.CenterOfMass;
        return pm;
    }

    /// The chassis: one dynamic box. Same for every backend.
    public static Entity CreateChassis(EntityManager em, float3 pos, quaternion rot, in VehicleHandling h, VehicleBackend backend, float3 velocity = default)
    {
        var col = ChassisCollider(em, h);
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.FromPositionRotation(pos, rot));
        em.AddComponentData(e, new LocalToWorld { Value = float4x4.TRS(pos, rot, 1f) });
        em.AddComponentData(e, new PhysicsCollider { Value = col });
        em.AddComponentData(e, new PhysicsVelocity { Linear = velocity });
        em.AddComponentData(e, ChassisMass(col, h));
        em.AddComponentData(e, h.Model == 1 ? new PhysicsDamping { Linear = h.LinearDrag, Angular = h.AngularDrag } : new PhysicsDamping { Linear = 0.01f, Angular = 0.05f });
        em.AddSharedComponent(e, new PhysicsWorldIndex(0));
        em.AddComponentData(e, new VehicleInput());
        em.AddComponentData(e, h);
        em.AddComponentData(e, new VehicleState());
        em.AddComponentData(e, new VehicleTelemetry());
        em.AddComponentData(e, new VehicleBackendTag { Backend = backend });
        AddDamage(em, e);
        return e;
    }

    public static void AddDamage(EntityManager em, Entity e)
    {
        if (em.HasComponent<DamageState>(e)) return;
        em.AddComponentData(e, DamageState.New);
        var g = em.AddBuffer<DeformNode>(e);
        g.ResizeUninitialized(DeformGrid.Count);
        for (int i = 0; i < DeformGrid.Count; i++) g[i] = default;
        em.AddBuffer<DamageHit>(e);
        em.AddComponentData(e, CarHealth.New);   // #15: health, fire, wreck (CarWreck.cs)
    }

    public static Entity CreateCar(EntityManager em, VehicleBackend backend, float3 pos, quaternion rot, in VehicleHandling h, float3 velocity = default)
    {
        var e = CreateChassis(em, pos, rot, h, backend, velocity);

        return e;
    }

    public static void DestroyCar(EntityManager em, Entity car)
    {
        em.DestroyEntity(car);
    }

    // ------------------------------------------------------------------ course geometry

    public static Entity CreateStaticBox(EntityManager em, float3 center, float3 halfExtents, quaternion rot, float friction = 1f)
    {
        var o = Owner(em);
        var mat = Material.Default; mat.Friction = friction; mat.Restitution = 0f;
        var col = BoxCollider.Create(new BoxGeometry { Center = 0, Orientation = quaternion.identity, Size = halfExtents * 2f, BevelRadius = 0.01f },
            new CollisionFilter { BelongsTo = VehicleLayers.Static, CollidesWith = ~0u }, mat);
        o.Colliders.Add(col);
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.FromPositionRotation(center, rot));
        em.AddComponentData(e, new LocalToWorld { Value = float4x4.TRS(center, rot, 1f) });
        em.AddComponentData(e, new PhysicsCollider { Value = col });
        em.AddSharedComponent(e, new PhysicsWorldIndex(0));
        return e;
    }

    public static void Ground(EntityManager em, float half = 2000f) =>
        CreateStaticBox(em, new float3(0, -0.5f, 0), new float3(half, 0.5f, half), quaternion.identity);
}
