using Unity.Entities;
using UnityEngine;
#if UNITY_EDITOR
using Rukhanka.Hybrid;
#endif

/// On the static (baked pose, no rig) far ped prefab.
public class PedStaticAuthoring : MonoBehaviour { }

#if UNITY_EDITOR
class PedStaticBaker : Baker<PedStaticAuthoring>
{
    public override void Bake(PedStaticAuthoring a)
    {
        var e = GetEntity(a, TransformUsageFlags.Dynamic);
        AddComponent(e, new PedAnim { Lod = PedLod.Static });
        AddComponent<PedTag>(e);
        AddComponent<PedMover>(e);
    }
}
#endif
