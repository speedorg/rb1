using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using UnityEngine;
using BoxCollider = Unity.Physics.BoxCollider;
using Material = Unity.Physics.Material;

/// CityGen marks the source box; CitySplitter supplies the dimensions on the streamed copy.
public sealed class CitySurfaceBoxAuthoring : MonoBehaviour
{
    public byte CustomTags;
    public Vector3 Size;

#if UNITY_EDITOR
    class Baker : Baker<CitySurfaceBoxAuthoring>
    {
        public override void Bake(CitySurfaceBoxAuthoring a)
        {
            if (a.Size == Vector3.zero) return;
            int layer = GetLayer(a);
            uint collidesWith = 0;
            for (int i = 0; i < 32; i++)
                if (!UnityEngine.Physics.GetIgnoreLayerCollision(layer, i))
                    collidesWith |= 1u << i;

            // Match the stock bake of CityGen's default PhysX box material and bevel.
            var material = new Material
            {
                Friction = 0.6f,
                FrictionCombinePolicy = Material.CombinePolicy.ArithmeticMean,
                RestitutionCombinePolicy = Material.CombinePolicy.ArithmeticMean,
                CustomTags = a.CustomTags,
            };
            float3 size = math.abs((float3)a.Size);
            var box = BoxCollider.Create(new BoxGeometry
            {
                Size = size,
                Orientation = quaternion.identity,
                BevelRadius = math.min(ConvexHullGenerationParameters.Default.BevelRadius, math.cmin(size) * 0.1f),
            }, new CollisionFilter { BelongsTo = 1u << layer, CollidesWith = collidesWith }, material);
            AddBlobAsset(ref box, out _);
            var entity = GetEntity(TransformUsageFlags.Dynamic);
            AddComponent(entity, new PhysicsCollider { Value = box });
            AddSharedComponent(entity, new PhysicsWorldIndex());
        }
    }
#endif
}
