using Rukhanka;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using Hash128 = Unity.Entities.Hash128;
using Unity.Scripting.LifecycleManagement;

/// Fills Rukhanka's submission buffer from PedAnim (scripted animator: no controller blob, no state machine cost).
[UpdateInGroup(typeof(RukhankaAnimationSystemGroup))]
[UpdateBefore(typeof(AnimationProcessSystem))]
[BurstCompile]
public partial struct PedAnimSystem : ISystem
{
    [BurstCompile]
    partial struct DriveJob : IJobEntity
    {
        [ReadOnly] public NativeHashMap<Hash128, BlobAssetReference<AnimationClipBlob>> Db;
        public float Dt;

        void Execute(ref PedAnim a, ref DynamicBuffer<AnimationToProcessComponent> atps, in PedClips clips)
        {
            ScriptedAnimator.ResetAnimationState(ref atps);
            if (!Db.TryGetValue(clips.Clips[a.ClipA], out var ca)) return;
            float len = math.max(ca.Value.length, 0.01f);
            a.Time += Dt * a.Speed / len;
            if (a.Mode == 0) a.Time = math.frac(a.Time);
            else a.Time = math.min(a.Time, 1f);
            if (a.Mode == 0 && a.Blend > 0.001f && Db.TryGetValue(clips.Clips[a.ClipB], out var cb))
                ScriptedAnimator.BlendTwoAnimations(ref atps, ca, cb, a.Time, a.Blend);
            else
                ScriptedAnimator.PlayAnimation(ref atps, ca, a.Time);
        }
    }

    public void OnCreate(ref SystemState state) => state.RequireForUpdate<BlobDatabaseSingleton>();

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var db = SystemAPI.GetSingleton<BlobDatabaseSingleton>();
        state.Dependency = new DriveJob { Db = db.animations, Dt = SystemAPI.Time.DeltaTime }.ScheduleParallel(state.Dependency);
    }
}

/// Walks every ped along +X and wraps, so all levels pay the same transform cost.
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateBefore(typeof(RukhankaAnimationSystemGroup))]
[BurstCompile]
public partial struct PedMoverSystem : ISystem
{
    [BurstCompile]
    partial struct MoveJob : IJobEntity
    {
        public float Dt;
        void Execute(ref LocalTransform xf, in PedMover m)
        {
            if (math.lengthsq(m.Velocity) == 0) return;
            xf.Position += m.Velocity * Dt;
            if (xf.Position.x > m.MaxX) xf.Position.x = m.MinX;
        }
    }

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
        => state.Dependency = new MoveJob { Dt = SystemAPI.Time.DeltaTime }.ScheduleParallel(state.Dependency);
}

// ---- profiling: wall time of a group with all jobs completed at both ends (includes worker threads)

public static partial class CrowdProfile
{
    [AutoStaticsCleanup]
    public static bool Enabled;
    [AutoStaticsCleanup]
    public static double AnimMs, DeformMs, RagdollMs;
    [AutoStaticsCleanup]
    public static long AnimBegin, DeformBegin;
    public static void Reset() { AnimMs = DeformMs = RagdollMs = 0; }
    public static double Ms(long from) => (System.Diagnostics.Stopwatch.GetTimestamp() - from) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
}

[UpdateInGroup(typeof(RukhankaAnimationSystemGroup), OrderFirst = true)]
public partial class AnimProfileBegin : SystemBase
{
    protected override void OnUpdate()
    {
        if (!CrowdProfile.Enabled) return;
        EntityManager.CompleteAllTrackedJobs();
        CrowdProfile.AnimBegin = System.Diagnostics.Stopwatch.GetTimestamp();
    }
}

[UpdateInGroup(typeof(RukhankaAnimationSystemGroup), OrderLast = true)]
public partial class AnimProfileEnd : SystemBase
{
    protected override void OnUpdate()
    {
        if (!CrowdProfile.Enabled) return;
        EntityManager.CompleteAllTrackedJobs();
        CrowdProfile.AnimMs += CrowdProfile.Ms(CrowdProfile.AnimBegin);
    }
}

[UpdateInGroup(typeof(RukhankaDeformationSystemGroup), OrderFirst = true)]
public partial class DeformProfileBegin : SystemBase
{
    protected override void OnUpdate()
    {
        if (!CrowdProfile.Enabled) return;
        EntityManager.CompleteAllTrackedJobs();
        CrowdProfile.DeformBegin = System.Diagnostics.Stopwatch.GetTimestamp();
    }
}

[UpdateInGroup(typeof(RukhankaDeformationSystemGroup), OrderLast = true)]
public partial class DeformProfileEnd : SystemBase
{
    protected override void OnUpdate()
    {
        if (!CrowdProfile.Enabled) return;
        EntityManager.CompleteAllTrackedJobs();
        CrowdProfile.DeformMs += CrowdProfile.Ms(CrowdProfile.DeformBegin);
    }
}
