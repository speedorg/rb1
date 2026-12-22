using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Physics;
using Unity.Transforms;

/// Bike and boat ghosts (first drafts): server-side spawning for the console, the lab and the net check.
public static class BikeBoat
{
    /// The lab's own bike (open ground east of the spawn street's crate) and boat (south end of the boat basin, by its west
    /// wall, bow north: about 12 m of water ahead).
    public static readonly float3 LabBike = new float3(2.5f, 1.0f, 18f),
        LabBoat = new float3(-7.9f, LabPropsSystem.PoolWater + 0.2f, LabPropsSystem.BasinC.z - LabPropsSystem.BasinHalfZ + 2.5f);

    /// Server: a free bike / boat ghost at pos (no owner until someone gets on; ViceCar Kind 1 = world vehicle).
    public static Entity Spawn(EntityManager em, byte type, float3 pos, quaternion rot)
    {
        using var pq = em.CreateEntityQuery(ComponentType.ReadOnly<GamePrefabs>());
        if (pq.IsEmpty) return Entity.Null;
        var prefabs = pq.GetSingleton<GamePrefabs>();
        var prefab = type == VehicleType.Boat ? prefabs.Boat : prefabs.Bike;
        if (prefab == Entity.Null) return Entity.Null;
        var e = em.Instantiate(prefab);
        em.SetComponentData(e, LocalTransform.FromPositionRotation(pos, rot));
        em.SetComponentData(e, new PhysicsVelocity());
        em.SetComponentData(e, new ViceCar { Kind = 1, Color = 0 });
        em.SetComponentData(e, new GhostOwner { NetworkId = -1 });
        return e;
    }
}

/// Server, CharLab only (not in the net check, which spawns its own): one bike and one boat to try.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
public partial class LabVehiclesSystem : SystemBase
{
    bool m_Done;
    protected override void OnCreate() => RequireForUpdate<GamePrefabs>();

    protected override void OnUpdate()
    {
        if (m_Done || ViceArgs.Lab <= 0) return;
        m_Done = true;
        if (GunScenario.Active) return;
        BikeBoat.Spawn(EntityManager, VehicleType.Bike, BikeBoat.LabBike, quaternion.identity);
        BikeBoat.Spawn(EntityManager, VehicleType.Boat, BikeBoat.LabBoat, quaternion.identity);
    }
}
