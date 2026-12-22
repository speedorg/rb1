using Unity.Entities;
using UnityEngine;

public class ProbeAuthoring : MonoBehaviour
{
    class Baker : Baker<ProbeAuthoring>
    {
        public override void Bake(ProbeAuthoring a)
        {
            var e = GetEntity(TransformUsageFlags.Dynamic);
            AddComponent<WaitForCollision>(e);
            AddComponent<ProbeInfo>(e);
        }
    }
}
