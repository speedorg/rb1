using Unity.Entities;
using UnityEngine;
#if UNITY_EDITOR
using Rukhanka.Hybrid;
#endif

/// In the bench SubScene.
public class PedSpawnerAuthoring : MonoBehaviour
{
    public GameObject Ped;
    public GameObject StaticPed;
    public GameObject Player, GunPistol, GunRifle, GunLauncher;
}

#if UNITY_EDITOR
class PedSpawnerBaker : Baker<PedSpawnerAuthoring>
{
    public override void Bake(PedSpawnerAuthoring a)
    {
        var e = GetEntity(a, TransformUsageFlags.None);
        AddComponent(e, new PedSpawner
        {
            Ped = GetEntity(a.Ped, TransformUsageFlags.Dynamic),
            StaticPed = a.StaticPed ? GetEntity(a.StaticPed, TransformUsageFlags.Dynamic) : Entity.Null,
            Player = a.Player ? GetEntity(a.Player, TransformUsageFlags.Dynamic) : Entity.Null,
            GunPistol = a.GunPistol ? GetEntity(a.GunPistol, TransformUsageFlags.Dynamic) : Entity.Null,
            GunRifle = a.GunRifle ? GetEntity(a.GunRifle, TransformUsageFlags.Dynamic) : Entity.Null,
            GunLauncher = a.GunLauncher ? GetEntity(a.GunLauncher, TransformUsageFlags.Dynamic) : Entity.Null,
        });
    }
}
#endif
