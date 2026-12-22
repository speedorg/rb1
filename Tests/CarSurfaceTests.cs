using System.Reflection;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using BoxCollider = Unity.Physics.BoxCollider;
using Collider = Unity.Physics.Collider;
using Material = Unity.Physics.Material;
using RaycastHit = Unity.Physics.RaycastHit;

public class CarSurfaceTests
{
    const float Dt = 1f / 60f;

    [Test]
    public void TagDecodeRequiresExplicitBitAndPreservesCharacterTags()
    {
        const byte characterTags = CharAct.LadderTag | CharAct.WaterTag | CharAct.ClimbTag;
        for (byte surface = 0; surface < 8; surface++)
        {
            Assert.IsFalse(WheelSurface.TryDecode((byte)(characterTags | (surface << 4)), out _));
            byte tags = WheelSurface.WithTag((byte)(characterTags | 0xF0), surface);
            Assert.AreEqual(characterTags, tags & 0x0F);
            Assert.IsTrue(WheelSurface.TryDecode(tags, out byte decoded));
            Assert.AreEqual(surface, decoded);
        }
        Assert.AreEqual(0x80, WheelSurface.WithTag(0, WheelSurface.Asphalt));
    }

    [TestCase(0f, 100f, WheelSurface.Asphalt)]        // road centre
    [TestCase(-461f, 0f, WheelSurface.Asphalt)]      // pavement beyond the outer road centre
    [TestCase(-463f, 0f, WheelSurface.Grass)]         // grass verge
    [TestCase(458f, 470f, WheelSurface.Grass)]       // outside town on only one axis
    [TestCase(900f, 900f, WheelSurface.Grass)]       // outside town
    [TestCase(-439f, -439f, WheelSurface.Asphalt)]   // cut kerb corner exposes the ground
    public void SurfaceAtMatchesTownGround(float x, float z, byte expected) =>
        Assert.AreEqual(expected, CityLayout.SurfaceAt(x, z));

    [TestCase(0, 1.00f, 1f)]
    [TestCase(1, 0.95f, 1f)]
    [TestCase(2, 0.65f, 3f)]
    [TestCase(3, 0.60f, 1f)]
    [TestCase(4, 0.70f, 1f)]
    [TestCase(5, 0.50f, 6f)]
    [TestCase(6, 0.15f, 1f)]
    [TestCase(7, 0.80f, 1f)]
    public void TableRows(byte id, float grip, float rolling)
    {
        var row = WheelSurface.Get(id);
        Assert.AreEqual(grip, row.LongGrip);
        Assert.AreEqual(grip, row.LatGrip);
        Assert.AreEqual(rolling, row.Rolling);
        Assert.AreEqual(1f, row.SlipStretch);
        Assert.AreEqual(id, row.Fx);
        Assert.AreEqual(id, row.Audio);
    }

    [Test]
    public void ResolveUsesTheHitLeafAndHonorsPriority()
    {
        using var ground = MakeBox(new float3(CityLayout.CellSize, 1f, CityLayout.CellSize), VehicleLayers.Static);
        using var metal = MakeBox(new float3(10f, 1f, 10f), VehicleLayers.Dummy);
        using var tagged = MakeBox(new float3(10f, 1f, 10f), VehicleLayers.Car, WheelSurface.WithTag(0, WheelSurface.Asphalt));
        using var boxes = new NativeArray<CompoundCollider.ColliderBlobInstance>(new[]
        {
            MakeLeaf(ground, new float3(500f, -0.5f, 100f)),
            MakeLeaf(metal, new float3(500f, 1f, 100f)),
            MakeLeaf(tagged, new float3(500f, 1f, 120f)),
        }, Allocator.Temp);
        using var collider = CompoundCollider.Create(boxes);
        var body = new RigidBody { Collider = collider, WorldFromBody = RigidTransform.identity, Scale = 1f };

        Assert.AreEqual(WheelSurface.Asphalt, RaySurface(body, 455f, 100f));
        Assert.AreEqual(WheelSurface.Grass, RaySurface(body, 470f, 100f));
        Assert.AreEqual(WheelSurface.Metal, RaySurface(body, 500f, 100f));
        Assert.AreEqual(WheelSurface.Asphalt, RaySurface(body, 500f, 120f));
    }

    [TestCase(WorldFlags.GameServer)]
    [TestCase(WorldFlags.GameClient)]
    public void SplitKerbBakesWithTagsInTheCollisionSection(WorldFlags flags)
    {
        using var store = new BlobAssetStore(128);
        using var world = new World("surface-bake", flags);
        var source = new GameObject("kerb source");
        var root = new GameObject("Collision") { isStatic = true };
        try
        {
            root.AddComponent<SceneSectionComponent>().SectionIndex = CityLayout.SectionCollision;
            var kerb = source.AddComponent<UnityEngine.BoxCollider>();
            kerb.size = new Vector3(133f, 0.15f, 121f);
            var marker = source.AddComponent<CitySurfaceBoxAuthoring>();
            marker.CustomTags = WheelSurface.WithTag(CharAct.ClimbTag, WheelSurface.Concrete);
            var copy = new GameObject("kerb copy") { isStatic = true };
            copy.transform.SetParent(root.transform);
            CitySplitter.CopySurfaceBox(copy, kerb, marker.CustomTags);

            var asm = typeof(Baker<>).Assembly;
            var utility = asm.GetType("Unity.Entities.BakingUtility");
            var settingsType = asm.GetType("Unity.Entities.BakingSettings");
            var options = System.Enum.ToObject(utility.GetNestedType("BakingFlags"), 0);
            var settings = System.Activator.CreateInstance(settingsType, new[] { options, store });
            settingsType.GetField("SceneGUID").SetValue(settings, new Unity.Entities.Hash128(1, 0, 0, 0));
            utility.GetMethod("BakeGameObjects", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { world, new[] { root }, settings });

            var em = world.EntityManager;
            using var query = em.CreateEntityQuery(typeof(PhysicsCollider));
            var entity = query.GetSingletonEntity();
            Assert.AreEqual(CityLayout.SectionCollision, em.GetSharedComponent<SceneSection>(entity).Section);
            var body = new RigidBody
            {
                Collider = em.GetComponentData<PhysicsCollider>(entity).Value,
                WorldFromBody = RigidTransform.identity,
                Scale = 1f,
            };
            Assert.AreEqual(marker.CustomTags, Ray(body, 0f, 0f).Material.CustomTags);
            Assert.AreEqual(WheelSurface.Concrete, RaySurface(body, 0f, 0f));
        }
        finally
        {
            Object.DestroyImmediate(source);
            Object.DestroyImmediate(root);
        }
    }

    [TestCase(0)]
    [TestCase(1)]
    public void SaturatedBrakesFrom60KmhNeedAtLeast30PercentMoreDistanceOnGrass(byte model)
    {
        float asphalt = RunWheelTicks(model, WheelSurface.Asphalt, 1f, 600);
        float grass = RunWheelTicks(model, WheelSurface.Grass, 1f, 600);
        TestContext.WriteLine($"Model {model}: asphalt {asphalt:F2} m, grass {grass:F2} m, ratio {grass / asphalt:F2}");
        Assert.That(grass, Is.GreaterThanOrEqualTo(1.3f * asphalt));
    }

    [TestCase(0)]
    [TestCase(1)]
    public void GrassCoastDownAddsThePerWheelRollingResistance(byte model)
    {
        float asphalt = RunWheelTicks(model, WheelSurface.Asphalt, 0f, 1);
        float grass = RunWheelTicks(model, WheelSurface.Grass, 0f, 1);
        var h = model == 0 ? VehicleHandling.ArcadeSedan : VehicleHandling.RccSkyline;
        float rolling = model == 0 ? h.RollingResistance * h.Mass * 9.81f : h.RollingForce;
        Assert.That(asphalt - grass, Is.EqualTo(2f * rolling / h.Mass * Dt * Dt * 0.5f).Within(1e-7f));
    }

    static float RunWheelTicks(byte model, byte surface, float brake, int maxTicks)
    {
        using var world = new World("surface-stop");
        var em = world.EntityManager;
        var h = model == 0 ? VehicleHandling.ArcadeSedan : VehicleHandling.RccSkyline;
        h.BrakeForce *= 2f; // Saturate the arcade tyres on both surfaces.
        h.AeroDrag = h.Downforce = 0f;
        float height = h.RestLength + h.WheelRadius - h.WheelY - h.Mass * 9.81f / (4f * h.Spring);
        float3 pos = new float3(0, height, 0);
        var car = em.CreateEntity(typeof(VehicleState), typeof(VehicleTelemetry), typeof(VehicleInput), typeof(VehicleHandling),
            typeof(VehicleBackendTag), typeof(PhysicsVelocity), typeof(LocalTransform), typeof(Simulate));
        em.SetComponentData(car, h);
        em.SetComponentData(car, new VehicleInput { Brake = brake });
        em.SetComponentData(car, LocalTransform.FromPosition(pos));
        using var ground = MakeBox(new float3(100f, 1f, 100f), VehicleLayers.Static, WheelSurface.WithTag(0, surface));
        var physics = new PhysicsWorld(1, 1, 0);
        try
        {
            var bodies = physics.Bodies;
            var motionDatas = physics.MotionDatas;
            var velocities = physics.MotionVelocities;
            bodies[0] = new RigidBody { Entity = car, WorldFromBody = new RigidTransform(quaternion.identity, pos), Scale = 1f };
            bodies[1] = new RigidBody { Collider = ground, WorldFromBody = new RigidTransform(quaternion.identity, new float3(0, -0.5f, 0)), Scale = 1f };
            motionDatas[0] = new MotionData { WorldFromMotion = new RigidTransform(quaternion.identity, pos + h.CenterOfMass) };
            velocities[0] = new MotionVelocity { InverseMass = 1f / h.Mass };
            physics.UpdateIndexMaps();
            physics.CollisionWorld.BuildBroadphase(ref physics, Dt, new float3(0, -9.81f, 0));
            em.CreateSingleton(new PhysicsWorldSingleton { PhysicsWorld = physics });
            var tick = world.GetOrCreateSystem<OwnCarSystem>();

            float speed = 60f / 3.6f;
            float distance = 0f;
            for (int i = 0; i < maxTicks && speed > 0.01f; i++)
            {
                world.SetTime(new Unity.Core.TimeData((i + 1) * Dt, Dt));
                // Hold ride height and pitch at equilibrium. Integrate the actual wheel solver's forward velocity.
                var motion = velocities[0];
                motion.LinearVelocity = new float3(0, 0, speed);
                velocities[0] = motion;
                tick.Update(world.Unmanaged);
                em.CompleteAllTrackedJobs();
                float next = velocities[0].LinearVelocity.z;
                distance += (speed + next) * (0.5f * Dt);
                speed = next;
            }
            if (brake > 0f) Assert.That(speed, Is.LessThanOrEqualTo(0.01f));
            var samples = em.GetComponentData<VehicleTelemetry>(car).WheelSurfaces;
            Assert.AreEqual(15, samples.GroundedMask);
            for (int wheel = 0; wheel < 4; wheel++) Assert.AreEqual(surface, samples.SurfaceAt(wheel));
            return distance;
        }
        finally
        {
            em.CompleteAllTrackedJobs();
            physics.Dispose();
        }
    }

    static BlobAssetReference<Collider> MakeBox(float3 size, uint layer, byte tags = 0)
    {
        var material = Material.Default;
        material.CustomTags = tags;
        return BoxCollider.Create(new BoxGeometry { Size = size, Orientation = quaternion.identity },
            new CollisionFilter { BelongsTo = layer, CollidesWith = ~0u }, material);
    }

    static CompoundCollider.ColliderBlobInstance MakeLeaf(BlobAssetReference<Collider> collider, float3 center) =>
        new CompoundCollider.ColliderBlobInstance { Collider = collider, CompoundFromChild = new RigidTransform(quaternion.identity, center) };

    static RaycastHit Ray(RigidBody body, float x, float z)
    {
        var ray = new RaycastInput { Start = new float3(x, 3f, z), End = new float3(x, -1f, z), Filter = CollisionFilter.Default };
        Assert.IsTrue(body.CastRay(ray, out RaycastHit hit));
        return hit;
    }

    static byte RaySurface(RigidBody body, float x, float z) => WheelSurface.Resolve(body, Ray(body, x, z));
}
