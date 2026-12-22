using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Systems;

/// Cheap fix for Unity Physics having no swept collision: for fast bodies only, cast the body's collider along this
/// tick's motion against static geometry; if it would cross a surface, remove the part of the approach velocity that
/// passes it, so the body arrives at the surface and the normal contact takes over next tick.
public struct AntiTunnelConfig : IComponentData
{
    public byte Enabled;
    public float MinTravel;   // m per tick before the sweep runs (slow bodies skip it)
    public int Sweeps;        // stats: sweeps run
    public int Clamps;        // stats: velocity clamps applied
}

public struct StaticOnlyClosestHit : ICollector<ColliderCastHit>
{
    public int NumDynamic;
    public bool EarlyOutOnFirstHit => false;
    public float MaxFraction { get; private set; }
    public int NumHits { get; private set; }
    public ColliderCastHit Hit;
    public StaticOnlyClosestHit(int numDynamic) { NumDynamic = numDynamic; MaxFraction = 1f; NumHits = 0; Hit = default; }
    public bool AddHit(ColliderCastHit hit)
    {
        if (hit.RigidBodyIndex < NumDynamic || hit.Fraction <= 0f || math.dot(hit.SurfaceNormal, math.up()) > 0.5f) return false;
        MaxFraction = hit.Fraction; Hit = hit; NumHits = 1;
        return true;
    }
}

[BurstCompile]
[UpdateInGroup(typeof(PhysicsSystemGroup))]
[UpdateAfter(typeof(OwnCarSystem))]
[UpdateBefore(typeof(PhysicsSimulationGroup))]
public partial struct AntiTunnelSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<AntiTunnelConfig>();

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pwGuard) || pwGuard.PhysicsWorldIndex.Value != 0) return; // not in the ragdoll world clone
        ref var world = ref SystemAPI.GetSingletonRW<PhysicsWorldSingleton>().ValueRW.PhysicsWorld;
        var counts = new NativeArray<int2>(JobsUtility.ThreadIndexCount, Allocator.TempJob);
        Entity configEntity = SystemAPI.GetSingletonEntity<AntiTunnelConfig>();
        var sweep = new SweepJob
        {
            World = world.CollisionWorld, MotionVelocities = world.MotionVelocities,
            Config = SystemAPI.GetComponentLookup<AntiTunnelConfig>(true), ConfigEntity = configEntity,
            Counts = counts, Dt = SystemAPI.Time.DeltaTime, NumDynamic = world.NumDynamicBodies,
        }.Schedule(world.NumDynamicBodies, 32, state.Dependency);
        var sum = new StatsJob
        {
            Counts = counts, Config = SystemAPI.GetComponentLookup<AntiTunnelConfig>(), ConfigEntity = configEntity,
        }.Schedule(sweep);
        state.Dependency = counts.Dispose(sum);
    }

    [BurstCompile]
    struct SweepJob : IJobParallelFor
    {
        [ReadOnly] public CollisionWorld World;
        public NativeArray<MotionVelocity> MotionVelocities;
        [ReadOnly] public ComponentLookup<AntiTunnelConfig> Config;
        public Entity ConfigEntity;
        [NativeDisableParallelForRestriction] public NativeArray<int2> Counts;
        [Unity.Collections.LowLevel.Unsafe.NativeSetThreadIndex] int m_ThreadIndex;
        public float Dt;
        public int NumDynamic;

        public void Execute(int rb)
        {
            var cfg = Config[ConfigEntity];
            if (cfg.Enabled == 0) return;
            var mv = MotionVelocities[rb];
            if (mv.IsKinematic) return;
            float3 v = mv.LinearVelocity;
            float travel = math.length(v) * Dt;
            if (travel < cfg.MinTravel) return;
            var body = World.Bodies[rb];
            if (!body.Collider.IsCreated) return;
            Counts[m_ThreadIndex] += new int2(1, 0);
            var input = new ColliderCastInput(body.Collider, body.WorldFromBody.pos, body.WorldFromBody.pos + v * Dt, body.WorldFromBody.rot);
            var col = new StaticOnlyClosestHit(NumDynamic);
            if (!World.CastCollider(input, ref col)) return;
            float3 n = col.Hit.SurfaceNormal;
            float approach = -math.dot(v, n);
            if (approach <= 0f) return;
            v += n * approach * (1f - col.Hit.Fraction);
            mv.LinearVelocity = v;
            MotionVelocities[rb] = mv;
            Counts[m_ThreadIndex] += new int2(0, 1);
        }
    }

    [BurstCompile]
    struct StatsJob : IJob
    {
        [ReadOnly] public NativeArray<int2> Counts;
        public ComponentLookup<AntiTunnelConfig> Config;
        public Entity ConfigEntity;

        public void Execute()
        {
            int2 total = 0;
            for (int i = 0; i < Counts.Length; i++) total += Counts[i];
            var cfg = Config[ConfigEntity];
            cfg.Sweeps += total.x; cfg.Clamps += total.y;
            Config[ConfigEntity] = cfg;
        }
    }
}
