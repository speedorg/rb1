using Unity.Entities;
using UnityEngine;

/// Bakes the probe prefab reference used by the streaming tests.
public class ProbePrefabAuthoring : MonoBehaviour
{
    public GameObject Prefab;

    class Baker : Baker<ProbePrefabAuthoring>
    {
        public override void Bake(ProbePrefabAuthoring a)
        {
            var e = GetEntity(TransformUsageFlags.None);
            AddComponent(e, new ProbePrefab { Value = GetEntity(a.Prefab, TransformUsageFlags.Dynamic) });
        }
    }
}
