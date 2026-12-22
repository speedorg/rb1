using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Physics;
using Unity.Transforms;
using Unity.Scripting.LifecycleManagement;

/// Client switch "small predicted-physics world" (ViceArgs.SmallPhysics, console: net smallphysics 1). The prediction
/// loop steps physics world 0 once per (re)simulated tick, and that cost grows with every body in it, mostly the
/// streamed city's static colliders. With the switch on, every static collider and every non-predicted body farther
/// than SmallPhysicsRadius from the local player (AABB distance) moves to physics world 2, which nothing steps; it moves
/// back when the player comes near. Predicted ghosts and lane bodies stay in world 0. Off = everything back in world 0.
/// Design, not a netcode fork change: NfE only steps whatever PhysicsWorldIndex 0 holds.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateBefore(typeof(PredictedSimulationSystemGroup))]
public partial class SmallPhysicsSystem : SystemBase
{
    public const uint FarWorld = 2;
    int m_Frame;
    EntityQuery m_Near, m_Far;
    [AutoStaticsCleanup]
    public static int InWorld0, Parked;

    protected override void OnCreate()
    {
        if (World.IsHost()) { Enabled = false; return; }
        m_Near = new EntityQueryBuilder(Allocator.Temp).WithAll<PhysicsCollider, PhysicsWorldIndex>().WithNone<PredictedGhost, LaneBody, ThirdPersonCharacterControl>().Build(this);
        m_Near.SetSharedComponentFilter(new PhysicsWorldIndex(0));
        m_Far = new EntityQueryBuilder(Allocator.Temp).WithAll<PhysicsCollider, PhysicsWorldIndex>().Build(this);
        m_Far.SetSharedComponentFilter(new PhysicsWorldIndex(FarWorld));
    }

    protected override void OnUpdate()
    {
        if (++m_Frame % 15 != 0) return;
        var em = EntityManager;
        if (!ViceArgs.SmallPhysics)
        {
            if (!m_Far.IsEmpty) em.SetSharedComponent(m_Far, new PhysicsWorldIndex(0));
            Parked = 0;
            return;
        }
        float3 p = 0; bool have = false;
        foreach (var (xf, seat) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<PlayerSeat>>().WithAll<PlayerTag, GhostOwnerIsLocal>())
        {
            p = xf.ValueRO.Position; have = true;
            var car = seat.ValueRO.Car;
            if (car != Entity.Null && SystemAPI.HasComponent<LocalTransform>(car)) p = SystemAPI.GetComponent<LocalTransform>(car).Position;
        }
        if (!have) return;
        float r = ViceArgs.SmallPhysicsRadius, rIn = r * 0.8f;
        var toFar = new NativeList<Entity>(Allocator.Temp);
        var toNear = new NativeList<Entity>(Allocator.Temp);
        Classify(m_Near, p, r, true, toFar);
        Classify(m_Far, p, rIn, false, toNear);
        foreach (var e in toFar) em.SetSharedComponent(e, new PhysicsWorldIndex(FarWorld));
        foreach (var e in toNear) em.SetSharedComponent(e, new PhysicsWorldIndex(0));
        InWorld0 = m_Near.CalculateEntityCount();
        Parked = m_Far.CalculateEntityCount();
    }

    void Classify(EntityQuery q, float3 p, float radius, bool beyond, NativeList<Entity> output)
    {
        var ents = q.ToEntityArray(Allocator.Temp);
        var cols = q.ToComponentDataArray<PhysicsCollider>(Allocator.Temp);
        var ltws = SystemAPI.GetComponentLookup<LocalToWorld>(true);
        for (int i = 0; i < ents.Length; i++)
        {
            if (!cols[i].IsValid) continue;
            var t = ltws.HasComponent(ents[i]) ? new RigidTransform(ltws[ents[i]].Value) : RigidTransform.identity;
            var aabb = cols[i].Value.Value.CalculateAabb(t);
            float d = math.length(math.max(0, math.max(aabb.Min - p, p - aabb.Max)));
            if (beyond ? d > radius : d <= radius) output.Add(ents[i]);
        }
    }
}
