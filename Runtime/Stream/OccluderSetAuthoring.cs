using System;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

/// One section's occluders: world-space oriented boxes (centre + half axes). Written by CitySplitter (from the box
/// colliders of the cell's buildings) into the detail and far sections, so occluders stream with what they stand for.
/// The GameObject must sit at the identity transform.
public class OccluderSetAuthoring : MonoBehaviour
{
    [Serializable]
    public struct Box
    {
        public Vector3 Center, AxisX, AxisY, AxisZ;
    }

    public Box[] Boxes = Array.Empty<Box>();

    class Baker : Baker<OccluderSetAuthoring>
    {
        public override void Bake(OccluderSetAuthoring a)
        {
            if (a.Boxes == null || a.Boxes.Length == 0) return;
            var e = GetEntity(TransformUsageFlags.None);
            var buf = AddBuffer<OccluderBox>(e);
            float3 mn = float.MaxValue, mx = float.MinValue;
            foreach (var b in a.Boxes)
            {
                buf.Add(new OccluderBox { Center = b.Center, AxisX = b.AxisX, AxisY = b.AxisY, AxisZ = b.AxisZ });
                float3 ext = math.abs((float3)b.AxisX) + math.abs((float3)b.AxisY) + math.abs((float3)b.AxisZ);
                mn = math.min(mn, (float3)b.Center - ext);
                mx = math.max(mx, (float3)b.Center + ext);
            }
            AddComponent(e, new OccluderSet { Min = mn, Max = mx });
        }
    }
}
