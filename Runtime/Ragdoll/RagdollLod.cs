using Rukhanka;
using Unity.Burst;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;

// =====================================================================================
// Simulation LOD (EcsRagdollSpike RagdollLod.cs, DECISIONS 27/29; scheme from EcsCrowdSpike):
//   Far  : GPU animation, no physics body.
//   Mid  : GPU animation, kinematic hit capsule in physics world 0.
//   Near : CPU animation + the pinned rig (PuppetMaster puppet) from the pool.
// A ped that is hit, or still owns a rig, is near whatever the tier says.
// ViceEcs: rigs are client-only, so each client decides its own near set around its local players (RagdollLodFocus);
// the GPU switch acts on the character's ped visual (HandoffLink.Ped); netcode character capsules are never parked.
// =====================================================================================

public enum RagdollTier : byte { Far, Mid, Near }

public struct RagdollLod : IComponentData
{
    public RagdollTier Tier;      // decided by the owner of the near set
    public RagdollTier Applied;   // what this world currently runs
    public float CpuHold;         // s of CPU animation left after the rig let go (the mapping weight fades out)
    public byte Init;
}

/// A point the near set is chosen around (local player, camera).
public struct RagdollLodFocus : IComponentData { }

public struct RagdollLodSettings : IComponentData
{
    public float NearDist, MidDist, Hysteresis, HitHold, CpuHoldTime;
    public int NearCap;
    public static RagdollLodSettings Default => new RagdollLodSettings
    { NearDist = 15f, MidDist = 40f, Hysteresis = 3f, HitHold = 4f, CpuHoldTime = 0.4f, NearCap = 12 };
}

/// Physics world index that is never stepped: far peds park their capsule there.
public static class RagdollLodWorlds { public const uint Parked = 7; }

[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(Unity.Entities.SimulationSystemGroup))]
[UpdateAfter(typeof(Unity.Entities.FixedStepSimulationSystemGroup))]
[UpdateBefore(typeof(RagdollTickGroup))]
[BurstCompile]
public partial struct RagdollLodDecideSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RagdollLodSettings>();

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var s = SystemAPI.GetSingleton<RagdollLodSettings>();
        uint tick = SystemAPI.TryGetSingleton<RagdollTickControl>(out var tc) ? tc.Tick : 0;
        float dt = tc.Dt > 0 ? tc.Dt : 1f / 60f;
        var focus = new NativeList<float3>(4, Allocator.Temp);
        foreach (var xf in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<RagdollLodFocus>()) focus.Add(xf.ValueRO.Position);

        // near candidates: hit recently (always), else nearest within NearDist (+ hysteresis when already near)
        var cand = new NativeList<float2>(64, Allocator.Temp); // x = sort key, y = entity slot
        var ents = new NativeList<Entity>(64, Allocator.Temp);
        foreach (var (lod, tr, xf, e) in SystemAPI.Query<RefRW<RagdollLod>, RefRO<RagdollTrigger>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            float d = float.MaxValue;
            for (int i = 0; i < focus.Length; i++) d = math.min(d, math.distance(focus[i], xf.ValueRO.Position));
            // signed: on a netcode client the trigger carries the server tick, the ragdoll tick runs on the interpolation tick
            bool hit = tr.ValueRO.Seq != 0 && math.abs((int)(tick - tr.ValueRO.Tick)) * dt < s.HitHold;
            float near = s.NearDist + (lod.ValueRO.Tier == RagdollTier.Near ? s.Hysteresis : 0f);
            float mid = s.MidDist + (lod.ValueRO.Tier >= RagdollTier.Mid ? s.Hysteresis : 0f);
            lod.ValueRW.Tier = d < mid ? RagdollTier.Mid : RagdollTier.Far;
            if (hit || d < near) { cand.Add(new float2(hit ? -1f : d, ents.Length)); ents.Add(e); }
        }
        cand.Sort(new ByX());
        var lods = SystemAPI.GetComponentLookup<RagdollLod>();
        for (int i = 0; i < cand.Length && i < s.NearCap; i++)
        {
            var e = ents[(int)cand[i].y];
            var l = lods[e]; l.Tier = RagdollTier.Near; lods[e] = l;
        }
    }

    struct ByX : System.Collections.Generic.IComparer<float2> { public int Compare(float2 a, float2 b) => a.x.CompareTo(b.x); }
}

/// Client side: runs the tier. Near = KeepRig + CPU animation; mid/far = GPU animation once the rig is gone and the
/// mapping weight has faded; far parks a plain hit capsule outside the stepped physics worlds (structural, only on change;
/// never a character controller capsule).
[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(Unity.Entities.SimulationSystemGroup))]
[UpdateAfter(typeof(RagdollLodDecideSystem))]
[UpdateBefore(typeof(RagdollTickGroup))]
[BurstCompile]
public partial struct RagdollLodApplySystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        float dt = SystemAPI.Time.DeltaTime;
        var ecb = new EntityCommandBuffer(Allocator.Temp);
        var gpuTags = SystemAPI.GetComponentLookup<GPUAnimationEngineTag>();
        var links = SystemAPI.GetComponentLookup<HandoffLink>(true);
        var disps = SystemAPI.GetComponentLookup<HandoffDisplay>();
        var hold = SystemAPI.TryGetSingleton<RagdollLodSettings>(out var s) ? s.CpuHoldTime : 0.4f;
        var park = new NativeList<Entity>(8, Allocator.Temp);
        foreach (var (lod, rc, tr, e) in SystemAPI.Query<RefRW<RagdollLod>, RefRW<RagdollCharacter>, RefRO<RagdollTrigger>>().WithEntityAccess())
        {
            ref var l = ref lod.ValueRW;
            ref var c = ref rc.ValueRW;
            // a frozen corpse without a rig (stolen) is just an animated body to the LOD
            bool busy = c.State != RagdollState.Animated && c.State != RagdollState.Puppet && !(c.State == RagdollState.Frozen && c.Rig == Entity.Null)
                        || tr.ValueRO.Seq != c.LastSeq;
            var want = busy ? RagdollTier.Near : l.Tier;

            c.KeepRig = (byte)(want == RagdollTier.Near ? 1 : 0);
            if (want != RagdollTier.Near && c.State == RagdollState.Puppet && c.Rig != Entity.Null)
            {
                // idle puppet leaving the near set: the rig goes back to the pool, the bones fade back to the animation
                park.Add(c.Rig);
                c.Rig = Entity.Null; c.State = RagdollState.Animated;
            }
            if (c.Rig != Entity.Null || want == RagdollTier.Near) l.CpuHold = hold; else l.CpuHold = math.max(0f, l.CpuHold - dt);

            var ped = links.HasComponent(e) ? links[e].Ped : e;
            if (gpuTags.HasComponent(ped))
            {
                bool gpu = l.CpuHold <= 0f;
                if (gpuTags.IsComponentEnabled(ped) != gpu)
                {
                    gpuTags.SetComponentEnabled(ped, gpu);
                    if (gpu && disps.HasComponent(e)) { var d = disps[e]; d.TargetsValid = 0; disps[e] = d; }
                }
            }

            if (l.Init == 0 || (want == RagdollTier.Far) != (l.Applied == RagdollTier.Far))
            {
                if (SystemAPI.HasComponent<PhysicsCollider>(e) && !SystemAPI.HasComponent<KinematicCharacterBody>(e))
                    ecb.SetSharedComponent(e, new PhysicsWorldIndex(want == RagdollTier.Far ? RagdollLodWorlds.Parked : 0u));
            }
            l.Applied = want; l.Init = 1;
        }
        for (int i = 0; i < park.Length; i++) RagdollTriggerSystem.Park(state.EntityManager, park[i]);
        ecb.Playback(state.EntityManager);
    }
}
