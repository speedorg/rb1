using Unity.Burst;
using Unity.Mathematics;
using Unity.Burst.Intrinsics;
using Unity.CharacterController;
using Unity.Entities;
using Unity.Physics;
using Unity.Transforms;
using System.Collections.Generic;
using Unity.Netcode;

/// Character Controller update (stock ThirdPerson processor) for players and pedestrians. Guarded to physics world 0: the ragdoll world's
/// CustomPhysicsSystemGroup clones AfterPhysicsSystemGroup, which would otherwise run the character a second time.
[UpdateInGroup(typeof(KinematicCharacterPhysicsUpdateGroup))]
[BurstCompile]
public partial struct CharacterPhysicsUpdateSystem : ISystem
{
    EntityQuery m_CharacterQuery;
    ThirdPersonCharacterUpdateContext m_Context;
    KinematicCharacterUpdateContext m_BaseContext;

    [BurstCompile]
    public void OnCreate(ref SystemState state)
    {
        m_CharacterQuery = KinematicCharacterUtilities.GetBaseCharacterQueryBuilder()
            .WithAll<ThirdPersonCharacterComponent, ThirdPersonCharacterControl>()
            .Build(ref state);
        m_Context = new ThirdPersonCharacterUpdateContext();
        m_Context.OnSystemCreate(ref state);
        m_BaseContext = new KinematicCharacterUpdateContext();
        m_BaseContext.OnSystemCreate(ref state);
        state.RequireForUpdate(m_CharacterQuery);
        state.RequireForUpdate<PhysicsWorldSingleton>();
    }

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var pw = SystemAPI.GetSingleton<PhysicsWorldSingleton>();
        if (pw.PhysicsWorldIndex.Value != 0) return;
        m_Context.OnSystemUpdate(ref state);
        m_BaseContext.OnSystemUpdate(ref state, SystemAPI.Time, pw);
        new Job { Context = m_Context, BaseContext = m_BaseContext, TraceL = SystemAPI.GetBufferLookup<AbilityTrace>(false), HeadL = SystemAPI.GetComponentLookup<AbilityTraceHead>(false) }.ScheduleParallel();
    }

    [BurstCompile]
    [WithAll(typeof(Simulate))]
    public partial struct Job : IJobEntity, IJobEntityChunkBeginEnd
    {
        public ThirdPersonCharacterUpdateContext Context;
        public KinematicCharacterUpdateContext BaseContext;
        [Unity.Collections.NativeDisableParallelForRestriction] public BufferLookup<AbilityTrace> TraceL;        // each entity writes only its own ring
        [Unity.Collections.NativeDisableParallelForRestriction] public ComponentLookup<AbilityTraceHead> HeadL;

        public void Execute(Entity entity, RefRW<LocalTransform> localTransform, RefRW<KinematicCharacterProperties> characterProperties,
            RefRW<KinematicCharacterBody> characterBody, RefRW<PhysicsCollider> physicsCollider,
            RefRW<ThirdPersonCharacterComponent> characterComponent, RefRW<ThirdPersonCharacterControl> characterControl,
            DynamicBuffer<KinematicCharacterHit> characterHitsBuffer, DynamicBuffer<StatefulKinematicCharacterHit> statefulHitsBuffer,
            DynamicBuffer<KinematicCharacterDeferredImpulse> deferredImpulsesBuffer, DynamicBuffer<KinematicVelocityProjectionHit> velocityProjectionHits)
        {
            var p = new ThirdPersonCharacterProcessor
            {
                CharacterDataAccess = new KinematicCharacterDataAccess(entity, localTransform, characterProperties, characterBody, physicsCollider,
                    characterHitsBuffer, statefulHitsBuffer, deferredImpulsesBuffer, velocityProjectionHits),
                CharacterComponent = characterComponent,
                CharacterControl = characterControl,
            };
            if (TraceL.TryGetBuffer(entity, out var tb) && HeadL.HasComponent(entity)) { p.Trace = tb; p.TraceHead = HeadL.GetRefRW(entity); p.HasTrace = true; }
            p.PhysicsUpdate(ref Context, ref BaseContext);
        }

        public bool OnChunkBegin(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            BaseContext.EnsureCreationOfTmpCollections();
            return true;
        }

        public void OnChunkEnd(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask, bool chunkWasExecuted) { }
    }
}

/// Rotation toward the move direction (variable rate). Rotation is part of the replicated LocalTransform, so it is
/// predicted too: it runs inside the predicted group, after the fixed physics step.
[UpdateInGroup(typeof(PredictedSimulationSystemGroup))]
[UpdateAfter(typeof(PredictedFixedStepSimulationSystemGroup))]
[BurstCompile]
public partial struct CharacterVariableUpdateSystem : ISystem
{
    EntityQuery m_CharacterQuery;
    ThirdPersonCharacterUpdateContext m_Context;
    KinematicCharacterUpdateContext m_BaseContext;

    [BurstCompile]
    public void OnCreate(ref SystemState state)
    {
        m_CharacterQuery = KinematicCharacterUtilities.GetBaseCharacterQueryBuilder()
            .WithAll<ThirdPersonCharacterComponent, ThirdPersonCharacterControl>()
            .Build(ref state);
        m_Context = new ThirdPersonCharacterUpdateContext();
        m_Context.OnSystemCreate(ref state);
        m_BaseContext = new KinematicCharacterUpdateContext();
        m_BaseContext.OnSystemCreate(ref state);
        state.RequireForUpdate(m_CharacterQuery);
        state.RequireForUpdate<PhysicsWorldSingleton>();
    }

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        m_Context.OnSystemUpdate(ref state);
        m_BaseContext.OnSystemUpdate(ref state, SystemAPI.Time, SystemAPI.GetSingleton<PhysicsWorldSingleton>());
        new Job { Context = m_Context, BaseContext = m_BaseContext }.ScheduleParallel();
    }

    [BurstCompile]
    [WithAll(typeof(Simulate))]
    public partial struct Job : IJobEntity, IJobEntityChunkBeginEnd
    {
        public ThirdPersonCharacterUpdateContext Context;
        public KinematicCharacterUpdateContext BaseContext;

        public void Execute(Entity entity, RefRW<LocalTransform> localTransform, RefRW<KinematicCharacterProperties> characterProperties,
            RefRW<KinematicCharacterBody> characterBody, RefRW<PhysicsCollider> physicsCollider,
            RefRW<ThirdPersonCharacterComponent> characterComponent, RefRW<ThirdPersonCharacterControl> characterControl,
            DynamicBuffer<KinematicCharacterHit> characterHitsBuffer, DynamicBuffer<StatefulKinematicCharacterHit> statefulHitsBuffer,
            DynamicBuffer<KinematicCharacterDeferredImpulse> deferredImpulsesBuffer, DynamicBuffer<KinematicVelocityProjectionHit> velocityProjectionHits)
        {
            var p = new ThirdPersonCharacterProcessor
            {
                CharacterDataAccess = new KinematicCharacterDataAccess(entity, localTransform, characterProperties, characterBody, physicsCollider,
                    characterHitsBuffer, statefulHitsBuffer, deferredImpulsesBuffer, velocityProjectionHits),
                CharacterComponent = characterComponent,
                CharacterControl = characterControl,
            };
            p.VariableUpdate(ref Context, ref BaseContext);
        }

        public bool OnChunkBegin(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            BaseContext.EnsureCreationOfTmpCollections();
            return true;
        }

        public void OnChunkEnd(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask, bool chunkWasExecuted) { }
    }
}

/// KinematicCharacterBody replication (the package has no netcode variant built in).
[GhostComponentVariation(typeof(KinematicCharacterBody), "KinematicCharacterBody - Vice")]
[GhostComponent]
public struct KinematicCharacterBody_ViceVariant
{
    [GhostField] public bool IsGrounded;
    [GhostField(Quantization = 1000)] public float3 RelativeVelocity;
    [GhostField] public Entity ParentEntity;
    [GhostField(Quantization = 1000)] public float3 ParentLocalAnchorPoint;
    [GhostField(Quantization = 1000)] public float3 ParentVelocity;
}

sealed partial class ViceDefaultVariantSystem : DefaultVariantSystemBase
{
    protected override void RegisterDefaultVariants(Dictionary<ComponentType, Rule> defaultVariants)
    {
        defaultVariants.Add(typeof(KinematicCharacterBody), Rule.ForAll(typeof(KinematicCharacterBody_ViceVariant)));
    }
}

/// The capsule for the ghosted stance on every character before physics builds (Sol slice-1 review): rollback restores
/// Crouched but not the collider, and remote (interpolated) players never run the processor.
[BurstCompile]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup))]
[UpdateBefore(typeof(Unity.Physics.Systems.PhysicsSystemGroup))]
public partial struct StanceColliderSystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        foreach (var (ctl, cc, pc) in SystemAPI.Query<RefRO<ThirdPersonCharacterControl>, RefRO<ThirdPersonCharacterComponent>, RefRW<Unity.Physics.PhysicsCollider>>())
        {
            var c = cc.ValueRO;
            if (!c.StandCollider.IsCreated || !c.CrouchCollider.IsCreated) continue;
            var target = ctl.ValueRO.Crouched != 0 ? c.CrouchCollider : c.StandCollider;
            if (pc.ValueRO.Value != target) pc.ValueRW.Value = target;
        }
    }
}
