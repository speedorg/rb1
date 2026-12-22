using Unity.Burst;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Extensions;
using Unity.Physics.Systems;
using Unity.Transforms;
using Unity.Core;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Tick plumbing: the ragdoll world steps N times per frame at a fixed 1/60 (N = 1 locally,
// N = interpolation ticks crossed on a netcode client).
// =====================================================================================

public struct RagdollTickControl : IComponentData
{
    public int PendingTicks;
    public uint Tick;
    public float Dt;
    public byte RealTime;   // local play: step by accumulated frame time (else one tick per update, the course)
    public float Accum;
    public int MaxTicksPerFrame;
}

public struct RagdollProfile : IComponentData
{
    public double TickSeconds;   // wall time spent in the ragdoll tick group
    public double PhysicsSeconds; // of which the Unity Physics step of world 1 (RagdollPhysicsGroup)
    public int Ticks;
    public long BeginStamp, PhysBeginStamp;
    public byte NoSplit;          // 1 = skip these timers (each fences all jobs; benchmark totals measure outside)
}

public class RagdollTickRateManager : IRateManager
{
    bool m_Pushed;
    public float Timestep { get; set; } = 1f / 60f;

    public bool ShouldGroupUpdate(ComponentSystemGroup group)
    {
        var w = group.World;
        if (m_Pushed) { w.PopTime(); m_Pushed = false; }
        var q = group.EntityManager.CreateEntityQuery(ComponentType.ReadWrite<RagdollTickControl>());
        if (!q.TryGetSingletonRW<RagdollTickControl>(out var ctl)) return false;
        if (ctl.ValueRO.PendingTicks <= 0) return false;
        ctl.ValueRW.PendingTicks--;
        ctl.ValueRW.Tick++;
        Timestep = ctl.ValueRO.Dt;
        w.PushTime(new TimeData(ctl.ValueRO.Tick * (double)ctl.ValueRO.Dt, ctl.ValueRO.Dt));
        m_Pushed = true;
        return true;
    }
}

[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(FixedStepSimulationSystemGroup))]
[UpdateBefore(typeof(TransformSystemGroup))]
[UpdateBefore(typeof(Rukhanka.RukhankaAnimationSystemGroup))] // crowd spike: physics step first, then the skeleton shows it
public partial class RagdollTickGroup : ComponentSystemGroup
{
    protected override void OnCreate()
    {
        base.OnCreate();
        RateManager = new RagdollTickRateManager();
    }
}

/// Ragdoll bodies live in physics world 1 (statics shared from world 0), out of netcode prediction.
[UpdateInGroup(typeof(RagdollTickGroup))]
[UpdateAfter(typeof(RagdollDriveSystem))]
public partial class RagdollPhysicsGroup : CustomPhysicsSystemGroup
{
    /// Ragdoll world solver (EcsRagdollSpike DECISIONS 30: 1 x 8 passes the course at 0.03 m joint separation, about half
    /// the cost of 2 x 12). Physics world 0 keeps its own PhysicsStep: the singleton is swapped for this group only.
    public const int SolverIterations = 8, Substeps = 1;
    PhysicsStep m_Saved;

    public RagdollPhysicsGroup() : base(1, true) { }

    protected override void PreGroupUpdateCallback()
    {
        base.PreGroupUpdateCallback();
        if (!SystemAPI.TryGetSingleton(out m_Saved))
        {
            m_Saved = PhysicsStep.Default;   // world 0 ran on the defaults: a singleton with the same values changes nothing there
            EntityManager.SetName(EntityManager.CreateSingleton(m_Saved), "PhysicsStep (defaults, RagdollPhysicsGroup)");
        }
        var s = m_Saved; s.SolverIterationCount = SolverIterations; s.SubstepCount = Substeps;
        SystemAPI.SetSingleton(s);
    }

    protected override void PostGroupUpdateCallback()
    {
        SystemAPI.SetSingleton(m_Saved);
        base.PostGroupUpdateCallback();
    }
}

/// Local worlds (course): one ragdoll tick per world update.
[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateBefore(typeof(RagdollTickGroup))]
public partial struct RagdollLocalTickFeedSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RagdollTickControl>();
    public void OnUpdate(ref SystemState state)
    {
        ref var c = ref SystemAPI.GetSingletonRW<RagdollTickControl>().ValueRW;
        if (c.RealTime == 0) { c.PendingTicks = 1; return; }
        c.Accum += SystemAPI.Time.DeltaTime;
        int n = (int)(c.Accum / c.Dt);
        c.Accum -= n * c.Dt;
        c.PendingTicks = math.min(n, math.max(1, c.MaxTicksPerFrame));
    }
}

[UpdateInGroup(typeof(RagdollTickGroup), OrderFirst = true)]
public partial struct RagdollProfileBeginSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RagdollProfile>();
    public void OnUpdate(ref SystemState state)
    {
        if (SystemAPI.GetSingleton<RagdollProfile>().NoSplit != 0) return;
        state.EntityManager.CompleteAllTrackedJobs();
        SystemAPI.GetSingletonRW<RagdollProfile>().ValueRW.BeginStamp = System.Diagnostics.Stopwatch.GetTimestamp();
    }
}

[UpdateInGroup(typeof(RagdollTickGroup), OrderLast = true)]
public partial struct RagdollProfileEndSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RagdollProfile>();
    public void OnUpdate(ref SystemState state)
    {
        if (SystemAPI.GetSingleton<RagdollProfile>().NoSplit != 0) return;
        state.EntityManager.CompleteAllTrackedJobs();
        ref var p = ref SystemAPI.GetSingletonRW<RagdollProfile>().ValueRW;
        p.TickSeconds += (System.Diagnostics.Stopwatch.GetTimestamp() - p.BeginStamp) / (double)System.Diagnostics.Stopwatch.Frequency;
        p.Ticks++;
    }
}

[UpdateInGroup(typeof(RagdollTickGroup))]
[UpdateBefore(typeof(RagdollPhysicsGroup))]
[UpdateAfter(typeof(RagdollDriveSystem))]
public partial struct RagdollProfilePhysBeginSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RagdollProfile>();
    public void OnUpdate(ref SystemState state)
    {
        if (SystemAPI.GetSingleton<RagdollProfile>().NoSplit != 0) return;
        state.EntityManager.CompleteAllTrackedJobs();
        SystemAPI.GetSingletonRW<RagdollProfile>().ValueRW.PhysBeginStamp = System.Diagnostics.Stopwatch.GetTimestamp();
    }
}

[UpdateInGroup(typeof(RagdollTickGroup))]
[UpdateAfter(typeof(RagdollPhysicsGroup))]
public partial struct RagdollProfilePhysEndSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RagdollProfile>();
    public void OnUpdate(ref SystemState state)
    {
        if (SystemAPI.GetSingleton<RagdollProfile>().NoSplit != 0) return;
        state.EntityManager.CompleteAllTrackedJobs();
        ref var p = ref SystemAPI.GetSingletonRW<RagdollProfile>().ValueRW;
        p.PhysicsSeconds += (System.Diagnostics.Stopwatch.GetTimestamp() - p.PhysBeginStamp) / (double)System.Diagnostics.Stopwatch.Frequency;
    }
}

// =====================================================================================
// Rules: the outcome of a trigger, computable by whoever owns it (server or local).
// =====================================================================================

public static class RagdollRules
{
    public static float RegionFactor(in RagdollTuning t, int body)
    {
        switch (RigDef.Bodies[body].Region)
        {
            case 0: return t.HeadFactor;
            case 2: return t.ArmFactor;
            case 3: return t.LegFactor;
            default: return t.ChestFactor;
        }
    }

    // Burst-safe twin (no managed array)
    public static float RegionFactor(in RagdollTuning t, byte region)
        => region == 0 ? t.HeadFactor : region == 2 ? t.ArmFactor : region == 3 ? t.LegFactor : t.ChestFactor;

    public static RagdollState Decide(in RagdollTrigger tr, in RagdollTuning t, byte region)
    {
        switch (tr.Kind)
        {
            case TriggerKind.Hit:
            case TriggerKind.Shove:
            case TriggerKind.Contact:
            {
                // fake-Euphoria balance: the capture point (Pratt 2006) moves by dv·sqrt(h/g) with dv = impulse / mass,
                // so the outcome is a pure function of the impulse: inside the support = flinch, within a step = stagger,
                // beyond = fall. Torso hits and shoves stagger; head/arm/leg hits only flinch or fall.
                float imp = math.length(tr.Impulse), th = t.KnockdownImpulse * RegionFactor(t, region);
                if (imp >= th) return RagdollState.Ragdoll;
                if ((region == 1 || tr.Kind == TriggerKind.Shove) && imp >= th * t.StaggerFraction) return RagdollState.Stagger;
                return RagdollState.Partial;
            }
            case TriggerKind.KnockOut: return RagdollState.Ragdoll;
            case TriggerKind.Car:
                return math.length(tr.Impulse) >= t.CarKnockdownSpeed ? RagdollState.Ragdoll : RagdollState.Partial;
            case TriggerKind.Fall: return RagdollState.Ragdoll;
            case TriggerKind.Death: return RagdollState.Dead;
            case TriggerKind.GetUp: return RagdollState.GetUp;
        }
        return RagdollState.Animated;
    }

    /// Whole-body launch for a car hit; the capsule and the ragdoll use the same value so the tether stays slack.
    public static float3 CarLaunch(float3 carV, in RagdollTuning t)
    {
        float sp = math.length(carV);
        if (sp < 1e-3f) return 0;
        return carV / sp * math.min(sp * t.CarTransfer, t.CarMaxLaunch) + new float3(0, math.min(sp * t.CarLift, 4f), 0);
    }

    /// Capsule velocity the owner gives the Character Controller for a knockdown.
    public static float3 KnockVelocity(in RagdollTrigger tr, in RagdollTuning t)
    {
        if (tr.Kind == TriggerKind.Car)
        {
            return CarLaunch(tr.Impulse, t);
        }
        if (tr.Kind == TriggerKind.Hit || tr.Kind == TriggerKind.Shove || tr.Kind == TriggerKind.Contact)
        {
            var v = tr.Impulse / t.CharacterMass * t.KnockTransfer;
            v.y = math.max(v.y, 0f) + (tr.Kind == TriggerKind.Shove ? 0f : t.KnockLift * 0.5f);
            return v;
        }
        if (tr.Kind == TriggerKind.KnockOut) return new float3(tr.Impulse.x, 0, tr.Impulse.z); // hips velocity at knock-out
        return 0;
    }

    /// Capsule step-away velocity for a stagger (horizontal).
    public static float3 StaggerVelocity(in RagdollTrigger tr, in RagdollTuning t)
    {
        var v = tr.Impulse / t.CharacterMass * t.StaggerTransfer;
        v.y = 0;
        return v;
    }
}

// =====================================================================================
// Owner side (local or server): decides outcomes, knocks the capsule, detects falls, and on a
// server issues get-up from the capsule (no ragdoll bodies there).
// =====================================================================================

public struct RagdollAuthorityState : IComponentData
{
    public uint AuthSeq;
    public RagdollState Outcome;
    public float Since;
    public float AirMaxDown;
    public byte WasGrounded;
    public byte GetUpIssued;
    public float FallPeak;      // fall damage: peak downward speed of this fall, also while ragdolled (water and the canopy reset it)
    public float AirUsed;       // breath: seconds of air used under water (AbilityTable Modes.Breath)
}

[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation | WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(FixedStepSimulationSystemGroup))]
[UpdateBefore(typeof(RagdollTickGroup))]
[BurstCompile]
public partial struct RagdollAuthoritySystem : ISystem
{
    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<RagdollTuning>();
    }

    /// Falling toward water: the first thing below within 60 m is a water volume (a dive, not a fall ragdoll).
    static bool WaterBelow(in PhysicsWorld world, float3 p)
    {
        if (!world.CastRay(new RaycastInput { Start = p, End = p - new float3(0, 60f, 0), Filter = CollisionFilter.Default }, out var h)) return false;
        return (h.Material.CustomTags & CharAct.WaterTag) != 0;
    }

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var t = SystemAPI.GetSingleton<RagdollTuning>();
        float dt = SystemAPI.Time.DeltaTime;
        uint tick = SystemAPI.TryGetSingleton<RagdollTickControl>(out var tc) ? tc.Tick : 0;
        var ecb = new EntityCommandBuffer(Allocator.Temp);
        foreach (var (rc, e) in SystemAPI.Query<RefRO<RagdollCharacter>>().WithNone<RagdollAuthorityState>().WithEntityAccess())
            if (rc.ValueRO.Authority != RagdollAuthority.Remote) ecb.AddComponent(e, new RagdollAuthorityState { WasGrounded = 1 });
        ecb.Playback(state.EntityManager);

        var melee = SystemAPI.GetComponentLookup<MeleeBody>(false);
        bool haveWorld = SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pws);
        foreach (var (auth, trig, body, ctl, rc, xf, e) in SystemAPI.Query<RefRW<RagdollAuthorityState>, RefRW<RagdollTrigger>,
                     RefRW<KinematicCharacterBody>, RefRW<ThirdPersonCharacterControl>, RefRW<RagdollCharacter>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            ref var a = ref auth.ValueRW;
            ref var b = ref body.ValueRW;
            a.Since += dt;

            // fall damage (traversal pass; GTA V / UCC FallDamage): from FallDamageFrom m/s at touchdown, lethal past ~24 m/s
            // (about a 30 m drop); counted through a mid-air ragdoll too. Water and seats reset it; the canopy counts its landing only.
            if (a.Outcome != RagdollState.Dead)
            {
                var c0 = ctl.ValueRO;
                if (c0.Swim != 0 || c0.Seated != 0 || c0.Ladder != 0 || c0.Hang != 0 || c0.Climb != 0 || c0.Zip != 0) a.FallPeak = 0;
                else if (!b.IsGrounded) a.FallPeak = c0.Para == 1 ? -b.RelativeVelocity.y : math.max(a.FallPeak, -b.RelativeVelocity.y);
                else
                {
                    if (a.WasGrounded == 0 && a.FallPeak > CharAct.FallDamageFrom && melee.HasComponent(e) && tick != 0)
                    {
                        var mb = melee[e];
                        if (mb.Dead == 0)
                        {
                            mb.Health -= (a.FallPeak - CharAct.FallDamageFrom) * CharAct.FallDamagePerMs;
                            mb.LastHitTickPrev = mb.LastHitTick; mb.LastHitTick = tick;
                            if (mb.Health <= 0f)
                            {   // a lethal fall: a dead ragdoll (players respawn), outranks the landing ragdoll
                                mb.Dead = 1; mb.StunUntil = tick + 120; mb.StunTier = HitTier.Knockdown;
                                Write(ref trig.ValueRW, TriggerKind.Death, RigDef.Chest, new float3(0, -a.FallPeak * 5f, 0), xf.ValueRO.Position, tick);
                            }
                            melee[e] = mb;
                        }
                    }
                    a.FallPeak = 0;
                }
            }

            // breath and drowning (GTA V): diving (Swim 2) uses air, anything else refills it; out of air the health drains
            if (a.Outcome != RagdollState.Dead && melee.HasComponent(e))
            {
                var br = AbilityDefs.Modes.Breath;
                bool under = ctl.ValueRO.Swim == 2;
                a.AirUsed = under ? a.AirUsed + dt : math.max(0f, a.AirUsed - dt * br.Refill);
                if (under && a.AirUsed > br.Seconds && tick != 0)
                {
                    var mb = melee[e];
                    if (mb.Dead == 0)
                    {
                        mb.Health -= br.DrownDps * dt;
                        if (mb.Health <= 0f)
                        {   // drowned: a dead ragdoll (players respawn)
                            mb.Dead = 1; mb.StunUntil = tick + 120; mb.StunTier = HitTier.Knockdown;
                            Write(ref trig.ValueRW, TriggerKind.Death, RigDef.Chest, float3.zero, xf.ValueRO.Position, tick);
                            a.AirUsed = 0;
                        }
                        melee[e] = mb;
                    }
                }
            }

            // falls and hard landings (only while in control)
            if (a.Outcome != RagdollState.Ragdoll && a.Outcome != RagdollState.Dead && a.Outcome != RagdollState.Stagger)
            {
                bool pendingDeath = trig.ValueRO.Seq != a.AuthSeq && trig.ValueRO.Kind == TriggerKind.Death;   // a kill wins over a fall (Sol slice-13)
                if (!b.IsGrounded)
                {
                    // slice 12: under the canopy only the speed it lands with counts (a late opening still hits hard)
                    a.AirMaxDown = ctl.ValueRO.Para == 1 ? -b.RelativeVelocity.y : math.max(a.AirMaxDown, -b.RelativeVelocity.y);
                    if (-b.RelativeVelocity.y > t.FallRagdollSpeed && ctl.ValueRO.Para == 0 && !pendingDeath && !(haveWorld && WaterBelow(pws.PhysicsWorld, xf.ValueRO.Position)))   // a sky dive falls fast on purpose; a fall into water dives in
                        Write(ref trig.ValueRW, TriggerKind.Fall, 0, 0, xf.ValueRO.Position, tick);
                }
                else if (pendingDeath) a.AirMaxDown = 0;
                else
                {
                    if (a.WasGrounded == 0 && a.AirMaxDown > t.FallRagdollSpeed)   // a sky dive into the ground
                        Write(ref trig.ValueRW, TriggerKind.Fall, 0, 0, xf.ValueRO.Position, tick);
                    else
                    if (a.WasGrounded == 0 && a.AirMaxDown > t.HardLandSpeed 
                        && !(a.AirMaxDown >= CharAct.HardLandSpeed || (a.AirMaxDown >= CharAct.LandRollSpeed && math.lengthsq(ctl.ValueRO.MoveVector) > 0.01f)))   // the landing roll / hard land owns those
                        Write(ref trig.ValueRW, TriggerKind.Hit, RigDef.ShinL, new float3(0, a.AirMaxDown * 4f, 0), xf.ValueRO.Position, tick);
                    a.AirMaxDown = 0;
                }
            }
            a.WasGrounded = (byte)(b.IsGrounded ? 1 : 0);

            // new trigger: decide and knock the capsule
            if (trig.ValueRO.Seq != a.AuthSeq)
            {
                a.AuthSeq = trig.ValueRO.Seq;
                var tr = trig.ValueRO;
                byte region = tr.Kind == TriggerKind.Hit || tr.Kind == TriggerKind.Shove || tr.Kind == TriggerKind.Contact ? RegionOf(tr.Body) : (byte)1;
                var o = RagdollRules.Decide(tr, t, region);
                // the owner's outcome travels with the trigger: clients do not re-decide from quantized impulses
                trig.ValueRW.Outcome = o;
                if (o == RagdollState.GetUp) continue;
                if (o == RagdollState.Stagger && a.Outcome != RagdollState.Ragdoll && a.Outcome != RagdollState.Dead)
                {
                    a.Outcome = o; a.Since = 0;
                    ctl.ValueRW.Knocked = 1;
                    b.RelativeVelocity += RagdollRules.StaggerVelocity(tr, t);
                }
                if (o == RagdollState.Ragdoll || o == RagdollState.Dead)
                {
                    a.Outcome = o; a.Since = 0; a.GetUpIssued = 0;
                    ctl.ValueRW.Knocked = 1;
                    rc.ValueRW.Knocked = 1;
                    var v = RagdollRules.KnockVelocity(tr, t);
                    b.RelativeVelocity += new float3(v.x, 0, v.z);
                    if (v.y > 0.01f) CharacterControlUtilities.StandardJump(ref b, b.RelativeVelocity + new float3(0, v.y, 0), true, b.GroundingUp);
                }
            }

            // stagger: control returns after the stepping time (the capsule slid with ground friction meanwhile)
            if (a.Outcome == RagdollState.Stagger && a.Since > t.StaggerTime)
            {
                a.Outcome = RagdollState.Animated; ctl.ValueRW.Knocked = 0;
            }

            // server: no bodies, so get-up comes from the capsule settling
            if (rc.ValueRO.Authority == RagdollAuthority.Server && a.Outcome == RagdollState.Ragdoll)
            {
                if (a.GetUpIssued == 0 && b.IsGrounded && math.length(b.RelativeVelocity) < 0.2f && a.Since > t.MinRagdollTime + 0.8f)
                {
                    a.GetUpIssued = 1; a.Since = 0;
                    Write(ref trig.ValueRW, TriggerKind.GetUp, 0, 0, xf.ValueRO.Position, tick);
                    a.AuthSeq = trig.ValueRO.Seq;
                }
                else if (a.GetUpIssued == 1 && a.Since > t.GetUpDuration)
                {
                    a.Outcome = RagdollState.Animated;
                    ctl.ValueRW.Knocked = 0; rc.ValueRW.Knocked = 0;
                }
            }
            // local: the rig decides get-up and clears Knocked; mirror it here
            if (rc.ValueRO.Authority == RagdollAuthority.Local && rc.ValueRO.Knocked == 0 && a.Outcome == RagdollState.Ragdoll)
            {
                a.Outcome = RagdollState.Animated; ctl.ValueRW.Knocked = 0;
            }
        }
    }

    static byte RegionOf(byte body) => body == RigDef.Head ? (byte)0 : body >= RigDef.ThighL ? (byte)3 : body >= RigDef.UpperArmL ? (byte)2 : (byte)1;

    public static void Write(ref RagdollTrigger tr, TriggerKind k, byte bodyIndex, float3 impulse, float3 point, uint tick)
    {
        tr.Seq++; tr.Kind = k; tr.Body = bodyIndex; tr.Impulse = impulse; tr.Point = point; tr.Tick = tick; tr.Outcome = RagdollState.Animated;
        tr.Seed = math.hash(new uint2(tr.Seq, tick));
    }
}

// =====================================================================================
// Rig side (local or remote client): triggers start rigs from the pool.
// =====================================================================================

[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(RagdollTickGroup))]
[UpdateAfter(typeof(RagdollProfileBeginSystem))]
[BurstCompile]
public partial struct RagdollTriggerSystem : ISystem
{
    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<RagdollTuning>();
        state.RequireForUpdate<RigDefBlob>();
    }

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var em = state.EntityManager;
        var t = SystemAPI.GetSingleton<RagdollTuning>();
        var cfg = SystemAPI.GetSingleton<RagdollWorldConfig>();
        var tick = SystemAPI.GetSingleton<RagdollTickControl>().Tick;
        float now = (float)SystemAPI.Time.ElapsedTime;
        ref var defs = ref SystemAPI.GetSingleton<RigDefBlob>().Value.Value.Bodies;
        var poolEntity = SystemAPI.GetSingletonEntity<RagdollPoolTag>();

        var q = SystemAPI.QueryBuilder().WithAll<RagdollCharacter, RagdollTrigger, LocalTransform>().Build();
        var chars = q.ToEntityArray(Allocator.Temp);
        foreach (var ch in chars)
        {
            var rc = em.GetComponentData<RagdollCharacter>(ch);
            var tr = em.GetComponentData<RagdollTrigger>(ch);
            if (tr.Seq == rc.LastSeq) continue;
            if (rc.Authority == RagdollAuthority.Remote && tr.Tick > tick) continue; // wait for the interpolated timeline
            // a ped on GPU animation (LOD) has no CPU pose yet: the LOD switches it to CPU this frame, the rig starts
            // from that pose next frame (bounded wait, then the procedural pose)
            if (rc.Rig == Entity.Null && em.HasComponent<HandoffDisplay>(ch) && em.GetComponentData<HandoffDisplay>(ch).TargetsValid == 0
                && tick - tr.Tick < 10u) continue;
            rc.LastSeq = tr.Seq;
            byte region = (tr.Kind == TriggerKind.Hit || tr.Kind == TriggerKind.Shove || tr.Kind == TriggerKind.Contact) ? defs[tr.Body].Region : (byte)1;
            var outcome = tr.Outcome != RagdollState.Animated ? tr.Outcome : RagdollRules.Decide(tr, t, region);
            var m = em.GetComponentData<RagdollMetrics>(ch);

            if (outcome == RagdollState.GetUp)
            {
                if (rc.State == RagdollState.Ragdoll && rc.Rig != Entity.Null) StartGetUp(ref state, ch, ref rc, ref m, false, now, ref defs, t);
                else if (rc.State == RagdollState.Ragdoll) { rc.State = RagdollState.Animated; rc.Knocked = 0; }
                em.SetComponentData(ch, rc); em.SetComponentData(ch, m);
                continue;
            }

            bool fresh = rc.State == RagdollState.Animated || rc.State == RagdollState.Puppet
                         || rc.State == RagdollState.Partial && outcome != RagdollState.Partial || rc.State == RagdollState.GetUp;
            if (fresh)
            {
                int fb = m.AnimOnlyFallbacks;
                m = new RagdollMetrics { TriggerTime = now, AnimOnlyFallbacks = fb, Entered = outcome };
            }
            else if (outcome > m.Entered) m.Entered = outcome;

            if (rc.State == RagdollState.Dead || rc.State == RagdollState.Frozen) { em.SetComponentData(ch, rc); em.SetComponentData(ch, m); continue; }

            if (rc.Rig == Entity.Null)
            {
                var rig = Acquire(ref state, poolEntity, outcome, now, true);
                if (rig == Entity.Null)
                {
                    m.AnimOnlyFallbacks++;
                    if (outcome != RagdollState.Partial) { rc.State = outcome; rc.StateTime = 0; rc.SinceTrigger = 0; rc.Knocked = 1; }
                    em.SetComponentData(ch, rc); em.SetComponentData(ch, m);
                    continue;
                }
                Activate(ref state, ch, rig, ref rc, ref defs, out m.StartPoseErr);
            }

            bool physical = tr.Kind == TriggerKind.Contact || tr.Kind == TriggerKind.KnockOut; // physics already moved the bodies
            if (rc.Asleep != 0)
            {
                // a sleeping (kinematic) puppet took no impulse from the contact: apply it now
                Wake(em, rc.Rig, ref defs); rc.Asleep = 0;
                if (tr.Kind == TriggerKind.Contact) physical = false;
            }
            var bodies = em.GetBuffer<RigBody>(rc.Rig);
            bool lying = rc.State == RagdollState.Ragdoll || rc.State == RagdollState.Dead;
            if ((outcome == RagdollState.Partial || outcome == RagdollState.Stagger) && lying)
            {
                // a hit on a body that is already down: just the impulse
                if (!physical) ApplyHit(em, bodies, tr, 1f, t.MaxLocalHitDv);
                em.SetComponentData(ch, rc); em.SetComponentData(ch, m);
                continue;
            }
            if (outcome == RagdollState.Partial || outcome == RagdollState.Stagger)
            {
                float resist = rc.State == RagdollState.GetUp ? t.GetUpResistanceMult : 1f;
                bool stagger = outcome == RagdollState.Stagger;
                UnPin(bodies, tr.Body, math.length(tr.Impulse), t, ref defs, resist, stagger);
                if (!physical) ApplyHit(em, bodies, tr, t.FlinchImpulseScale, t.MaxLocalHitDv);
                if (stagger)
                {
                    rc.State = RagdollState.Stagger;
                    rc.StaggerVel = RagdollRules.StaggerVelocity(tr, t);
                    for (int i = RigDef.ThighL; i < bodies.Length; i++) { var b = bodies[i]; b.Pin = math.min(b.Pin, t.StaggerLegPin); bodies[i] = b; }
                }
                else if (rc.State != RagdollState.Stagger) rc.State = RagdollState.Partial;
            }
            else
            {
                rc.State = outcome; rc.Knocked = 1;
                rc.FallPose = (byte)(tr.Kind == TriggerKind.Fall ? 1 : 0);
                for (int i = 0; i < bodies.Length; i++) { var b = bodies[i]; b.Pin = 0; bodies[i] = b; }
                if (tr.Kind == TriggerKind.Hit || tr.Kind == TriggerKind.Shove) ApplyHit(em, bodies, tr, 1f, t.MaxLocalHitDv);
                if (tr.Kind == TriggerKind.Car) ApplyCar(em, bodies, tr, t);
            }
            if (rc.State != RagdollState.Stagger) rc.StaggerVel = 0;
            rc.StateTime = 0; rc.SinceTrigger = 0; rc.SettleTimer = 0; rc.Seed = tr.Seed;
            em.SetComponentData(ch, rc);
            em.SetComponentData(ch, m);
        }
        // PuppetMaster mode: KeepRig characters always own a rig (after the triggers: hits get free rigs first) (state Puppet = pinned to the animation)
        foreach (var ch in chars)
        {
            var rc = em.GetComponentData<RagdollCharacter>(ch);
            if (rc.KeepRig == 0 || rc.Rig != Entity.Null || rc.State != RagdollState.Animated) continue;
            if (em.HasComponent<HandoffDisplay>(ch) && em.GetComponentData<HandoffDisplay>(ch).TargetsValid == 0) continue; // wait for the first pose
            var rig = Acquire(ref state, poolEntity, RagdollState.Puppet, now, false);
            if (rig == Entity.Null) continue;
            Activate(ref state, ch, rig, ref rc, ref defs, out _);
            rc.State = RagdollState.Puppet; rc.StateTime = 0;
            em.SetComponentData(ch, rc);
        }
    }

    /// steal = a trigger needs a rig: take the oldest frozen corpse, then (not for a flinch) the oldest pooled flinch,
    /// then an idle puppet (its bones fade back to the animation). Puppets themselves only take free rigs.
    static Entity Acquire(ref SystemState state, Entity poolEntity, RagdollState outcome, float now, bool steal)
    {
        var em = state.EntityManager;
        var pool = em.GetBuffer<RagdollPoolEntry>(poolEntity);
        Entity best = Entity.Null; float bestFrozen = float.MaxValue; Entity partial = Entity.Null; float partialT = float.MaxValue;
        Entity puppet = Entity.Null; float puppetT = float.MaxValue;
        for (int i = 0; i < pool.Length; i++)
        {
            var r = em.GetComponentData<RagdollRig>(pool[i].Rig);
            if (r.InUse == 0) return pool[i].Rig;
            if (!em.Exists(r.Character) || !em.HasComponent<RagdollCharacter>(r.Character))
            {   // its character was destroyed (despawned ghost, dead NPC): the rig is free
                var rig = pool[i].Rig;
                Park(em, rig);
                return rig;
            }
            var owner = em.GetComponentData<RagdollCharacter>(r.Character);
            bool pending = em.HasComponent<RagdollTrigger>(r.Character) && em.GetComponentData<RagdollTrigger>(r.Character).Seq != owner.LastSeq;
            if (owner.State == RagdollState.Frozen && r.FrozenAt < bestFrozen) { bestFrozen = r.FrozenAt; best = pool[i].Rig; }
            if (owner.KeepRig == 0 && owner.State == RagdollState.Partial && r.AcquireTime < partialT) { partialT = r.AcquireTime; partial = pool[i].Rig; }
            if (owner.State == RagdollState.Puppet && !pending && r.AcquireTime < puppetT) { puppetT = r.AcquireTime; puppet = pool[i].Rig; }
        }
        if (!steal) return Entity.Null;
        if (best == Entity.Null && outcome != RagdollState.Partial) best = partial;
        if (best == Entity.Null) best = puppet;
        if (best != Entity.Null)
        {
            var r = em.GetComponentData<RagdollRig>(best);
            var prev = em.GetComponentData<RagdollCharacter>(r.Character);
            prev.Rig = Entity.Null;
            if (prev.State == RagdollState.Partial || prev.State == RagdollState.Puppet) prev.State = RagdollState.Animated;
            em.SetComponentData(r.Character, prev);
            Park(em, best);
        }
        return best;
    }

    public static void Park(EntityManager em, Entity rig)
    {
        var r = em.GetComponentData<RagdollRig>(rig);
        r.InUse = 0; r.Character = Entity.Null;
        em.SetComponentData(rig, r);
        var buf = em.GetBuffer<RigBody>(rig);
        var ents = new NativeArray<Entity>(buf.Length, Allocator.Temp);
        for (int i = 0; i < buf.Length; i++) ents[i] = buf[i].Body;
        var joints = em.GetBuffer<RigJoint>(rig).Reinterpret<Entity>().ToNativeArray(Allocator.Temp);
        em.AddComponent<Disabled>(ents);
        em.AddComponent<Disabled>(joints);
    }

    /// Idle puppet sleep (the cheapest PuppetMaster-comparison extra, EcsRagdollSpike DECISIONS 33): the bodies turn
    /// kinematic and follow their animated targets (RagdollDriveSystem), the joints leave the physics world, so a standing
    /// puppet costs no solver work. A trigger wakes it (Wake) before the hit is applied.
    public static void Sleep(EntityManager em, Entity rig)
    {
        var buf = em.GetBuffer<RigBody>(rig);
        var ents = new NativeArray<Entity>(buf.Length, Allocator.Temp);
        for (int i = 0; i < buf.Length; i++) ents[i] = buf[i].Body;
        for (int i = 0; i < ents.Length; i++)
        {
            var m = em.GetComponentData<PhysicsMass>(ents[i]);
            m.InverseMass = 0; m.InverseInertia = 0;
            em.SetComponentData(ents[i], m);
            em.SetComponentData(ents[i], new PhysicsGravityFactor { Value = 0f });
        }
        var joints = em.GetBuffer<RigJoint>(rig).Reinterpret<Entity>().ToNativeArray(Allocator.Temp);
        em.AddComponent<Disabled>(joints);
    }

    public static void Wake(EntityManager em, Entity rig, ref BlobArray<RigDef.Body> defs)
    {
        var buf = em.GetBuffer<RigBody>(rig);
        var ents = new NativeArray<Entity>(buf.Length, Allocator.Temp);
        for (int i = 0; i < buf.Length; i++) ents[i] = buf[i].Body;
        for (int i = 0; i < ents.Length; i++)
        {
            var col = em.GetComponentData<PhysicsCollider>(ents[i]);
            em.SetComponentData(ents[i], PhysicsMass.CreateDynamic(col.Value.Value.MassProperties, defs[i].Mass));
            em.SetComponentData(ents[i], new PhysicsGravityFactor { Value = 1f });
        }
        var joints = em.GetBuffer<RigJoint>(rig).Reinterpret<Entity>().ToNativeArray(Allocator.Temp);
        em.RemoveComponent<Disabled>(joints);
    }

    /// startPoseErr: m between the procedural and the animated start pose (-1 = no animated pose).
    static void Activate(ref SystemState state, Entity ch, Entity rig, ref RagdollCharacter rc, ref BlobArray<RigDef.Body> defs, out float startPoseErr)
    {
        startPoseErr = -1;
        var em = state.EntityManager;
        var r = em.GetComponentData<RagdollRig>(rig);
        r.InUse = 1; r.Character = ch; r.AcquireTime = (float)state.WorldUnmanaged.Time.ElapsedTime; r.FrozenAt = 0;
        em.SetComponentData(rig, r);
        rc.Rig = rig; rc.Asleep = 0;

        var xf = em.GetComponentData<LocalTransform>(ch);
        float3 capVel = em.HasComponent<KinematicCharacterBody>(ch) ? em.GetComponentData<KinematicCharacterBody>(ch).RelativeVelocity : 0;
        var pose = ProceduralPose.Idle(rc.AnimTime);
        var pos = new FixedList512Bytes<float3>(); var rot = new FixedList512Bytes<quaternion>();
        ProceduralPose.FK(pose, xf.Position, xf.Rotation, ref defs, ref pos, ref rot);
        // crowd spike: start the rig on the animated (Rukhanka) pose when the character has one
        if (em.HasBuffer<AnimBodyTarget>(ch) && em.HasComponent<HandoffDisplay>(ch) && em.GetComponentData<HandoffDisplay>(ch).TargetsValid != 0)
        {
            var at = em.GetBuffer<AnimBodyTarget>(ch);
            if (at.Length == RigDef.BodyCount)
                {
                float err = 0;
                for (int i = 0; i < RigDef.BodyCount; i++) { err = math.max(err, math.distance(pos[i], at[i].Pos)); pos[i] = at[i].Pos; rot[i] = at[i].Rot; }
                startPoseErr = err;
            }
        }

        var buf = em.GetBuffer<RigBody>(rig);
        var ents = new NativeArray<Entity>(buf.Length, Allocator.Temp);
        for (int i = 0; i < buf.Length; i++)
        {
            var b = buf[i];
            b.Pin = 1f; b.TargetPos = b.PrevTargetPos = pos[i]; b.TargetRot = b.PrevTargetRot = rot[i];
            buf[i] = b;
            ents[i] = b.Body;
        }
        var joints = em.GetBuffer<RigJoint>(rig).Reinterpret<Entity>().ToNativeArray(Allocator.Temp);
        em.RemoveComponent<Disabled>(ents);
        em.RemoveComponent<Disabled>(joints);
        for (int i = 0; i < ents.Length; i++)
        {
            var d = defs[i];
            em.SetComponentData(ents[i], LocalTransform.FromPositionRotation(pos[i], rot[i]));
            em.SetComponentData(ents[i], new PhysicsVelocity { Linear = capVel, Angular = 0 });
            var col = em.GetComponentData<PhysicsCollider>(ents[i]);
            em.SetComponentData(ents[i], PhysicsMass.CreateDynamic(col.Value.Value.MassProperties, d.Mass));
            em.SetComponentData(ents[i], new PhysicsGravityFactor { Value = 1f });
        }
    }

    static void UnPin(DynamicBuffer<RigBody> bodies, int hit, float impulse, in RagdollTuning t, ref BlobArray<RigDef.Body> defs, float resistMult, bool stagger = false)
    {
        float dmg = impulse / (t.CollisionResistance * resistMult);
        for (int i = 0; i < bodies.Length; i++)
        {
            // flinch keeps the pelvis and legs pinned (the rest of the body stays animated); a stagger steps with them
            if (!stagger && defs[i].Region == 3 && defs[hit].Region != 3) continue;
            if (i == RigDef.Pelvis) continue;
            int hops = RigDef.Hops(ref defs, i, hit, out bool hitIsAncestor);
            float f = hops == 0 ? 1f : math.pow(hitIsAncestor ? t.UnpinChildren : t.UnpinParents, hops);
            var b = bodies[i];
            b.Pin = math.max(0f, b.Pin - dmg * f);
            bodies[i] = b;
        }
    }

    static void ApplyHit(EntityManager em, DynamicBuffer<RigBody> bodies, in RagdollTrigger tr, float scale, float maxLocalDv)
    {
        // the hit body takes at most maxLocalDv; the rest of the impulse moves the whole rig (one stiff impulse
        // on a 5 kg limb would tear the joints apart in one step)
        var e = bodies[tr.Body].Body;
        var v = em.GetComponentData<PhysicsVelocity>(e);
        var m = em.GetComponentData<PhysicsMass>(e);
        var x = em.GetComponentData<LocalTransform>(e);
        float3 imp = tr.Impulse * scale;
        float mass = 1f / math.max(m.InverseMass, 1e-6f);
        float il = math.length(imp);
        float local = math.min(il, maxLocalDv * mass);
        float3 dir = il > 1e-5f ? imp / il : 0;
        float3 point = math.lengthsq(tr.Point - x.Position) < 1f ? tr.Point : x.Position;
        v.ApplyImpulse(m, x.Position, x.Rotation, dir * local, point);
        em.SetComponentData(e, v);
        float rest = il - local;
        if (rest <= 0f) return;
        float total = 0;
        for (int i = 0; i < bodies.Length; i++) total += 1f / math.max(em.GetComponentData<PhysicsMass>(bodies[i].Body).InverseMass, 1e-6f);
        float3 dv = dir * rest / total;
        for (int i = 0; i < bodies.Length; i++)
        {
            var bv = em.GetComponentData<PhysicsVelocity>(bodies[i].Body);
            bv.Linear += dv;
            em.SetComponentData(bodies[i].Body, bv);
        }
    }

    static void ApplyCar(EntityManager em, DynamicBuffer<RigBody> bodies, in RagdollTrigger tr, in RagdollTuning t)
    {
        // a rigid launch: whole-body velocity (a bit faster than the car, so a braking car does not hit again)
        // plus a spin about the axis that sweeps the feet along the car; no internal joint stress at t=0
        float3 carV = tr.Impulse;
        float sp = math.length(carV);
        if (sp < 1e-3f) return;
        float3 dir = carV / sp;
        float3 V = RagdollRules.CarLaunch(carV, t);
        float3 w = math.normalizesafe(math.cross(dir, new float3(0, 1, 0))) * math.min(sp * t.CarSpin, 6f);
        float3 com = 0; float mass = 0;
        for (int i = 0; i < bodies.Length; i++)
        {
            float m = 1f / math.max(em.GetComponentData<PhysicsMass>(bodies[i].Body).InverseMass, 1e-6f);
            com += em.GetComponentData<LocalTransform>(bodies[i].Body).Position * m; mass += m;
        }
        com /= mass;
        for (int i = 0; i < bodies.Length; i++)
        {
            var e = bodies[i].Body;
            var x = em.GetComponentData<LocalTransform>(e);
            var pm = em.GetComponentData<PhysicsMass>(e);
            var v = em.GetComponentData<PhysicsVelocity>(e);
            v.Linear = V + math.cross(w, x.Position - com);
            v.SetAngularVelocityWorldSpace(pm, x.Rotation, w);
            em.SetComponentData(e, v);
        }
    }

    public static void StartGetUp(ref SystemState state, Entity ch, ref RagdollCharacter rc, ref RagdollMetrics m, bool snapCapsule, float now,
        ref BlobArray<RigDef.Body> defs, in RagdollTuning t)
    {
        var em = state.EntityManager;
        var bodies = em.GetBuffer<RigBody>(rc.Rig);
        var px = em.GetComponentData<LocalTransform>(bodies[RigDef.Pelvis].Body);
        var cap = em.GetComponentData<LocalTransform>(ch);
        float3 fwd = math.rotate(px.Rotation, new float3(0, 0, 1));
        float3 head = math.rotate(px.Rotation, new float3(0, 1, 0));
        bool prone = fwd.y < 0f;
        float3 headH = math.normalizesafe(new float3(head.x, 0, head.z), new float3(0, 0, 1));
        float3 face = prone ? headH : -headH;
        float3 hipsH = new float3(px.Position.x, cap.Position.y, px.Position.z);
        m.HipsCapsuleBeforeSnap = math.distance(hipsH.xz, cap.Position.xz);

        if (snapCapsule)
        {
            float3 delta = hipsH - cap.Position;
            float d = math.length(delta);
            float allowed = math.min(d, t.GetUpSnapMax);
            if (allowed > 0.001f)
            {
                using var pq = new EntityQueryBuilder(Allocator.Temp).WithAll<PhysicsWorldSingleton>().Build(em);
                var pw = pq.GetSingleton<PhysicsWorldSingleton>();
                var col = em.GetComponentData<PhysicsCollider>(ch);
                var dir = delta / d;
                var input = new ColliderCastInput(col.Value, cap.Position + new float3(0, 0.05f, 0), cap.Position + new float3(0, 0.05f, 0) + dir * allowed, cap.Rotation);
                var hits = new NativeList<ColliderCastHit>(Allocator.Temp);
                pw.CollisionWorld.CastCollider(input, ref hits);
                float frac = 1f;
                foreach (var h in hits) if (h.Entity != ch && h.Fraction < frac) frac = h.Fraction;
                allowed = math.max(0f, allowed * frac - (frac < 1f ? 0.02f : 0f));
            }
            var np = cap.Position + (d > 0.001f ? delta / d * allowed : 0);
            m.SnapDistance = allowed;
            cap.Position = np;
            cap.Rotation = quaternion.LookRotationSafe(face, new float3(0, 1, 0));
            em.SetComponentData(ch, cap);
            if (em.HasComponent<KinematicCharacterBody>(ch))
            {
                var kb = em.GetComponentData<KinematicCharacterBody>(ch);
                kb.RelativeVelocity = 0;
                em.SetComponentData(ch, kb);
            }
        }
        m.HipsCapsuleAfterSnap = math.distance(hipsH.xz, cap.Position.xz);
        m.GetUpStartTime = now;
        if (m.Entered < RagdollState.GetUp) m.Entered = RagdollState.GetUp;
        rc.GetUpYawDir = face;
        rc.Prone = (byte)(prone ? 1 : 0);
        rc.State = RagdollState.GetUp;
        rc.StateTime = 0;
        for (int i = 0; i < bodies.Length; i++) { var b = bodies[i]; b.Pin = 0; bodies[i] = b; }
    }
}


// =====================================================================================
// Target pose per state.
// =====================================================================================

[UpdateInGroup(typeof(RagdollTickGroup))]
[UpdateAfter(typeof(RagdollTriggerSystem))]
[BurstCompile]
public partial struct RagdollPoseSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RigDefBlob>();

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        float dt = SystemAPI.Time.DeltaTime;
        var defs = SystemAPI.GetSingleton<RigDefBlob>().Value;
        var t = SystemAPI.GetSingleton<RagdollTuning>();
        var xfLookup = SystemAPI.GetComponentLookup<LocalTransform>(true);
        var velLookup = SystemAPI.GetComponentLookup<PhysicsVelocity>(true);
        var rigBodies = SystemAPI.GetBufferLookup<RigBody>();
        var animTargets = SystemAPI.GetBufferLookup<AnimBodyTarget>(true);
        var handoff = SystemAPI.GetComponentLookup<HandoffDisplay>(true);
        var rigLocal = SystemAPI.GetBufferLookup<RigLocalTarget>();
        foreach (var (rcRef, xf, e) in SystemAPI.Query<RefRW<RagdollCharacter>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            ref var rc = ref rcRef.ValueRW;
            rc.AnimTime += dt;
            if (rc.Rig == Entity.Null) continue;
            if (rc.State == RagdollState.Frozen) continue;
            var buf = rigBodies[rc.Rig];
            // crowd hand-off: the Rukhanka pose drives the rig while the character is animated, a puppet, flinching or getting up
            bool fromAnim = (rc.State == RagdollState.Animated || rc.State == RagdollState.Puppet || rc.State == RagdollState.Partial || rc.State == RagdollState.GetUp)
                && handoff.HasComponent(e) && handoff[e].TargetsValid != 0 && animTargets.HasBuffer(e) && animTargets[e].Length == RigDef.BodyCount;
            Pose pose = default;
            float3 capPos = xf.ValueRO.Position;
            quaternion capRot = xf.ValueRO.Rotation;
            if (!fromAnim) switch (rc.State)
            {
                case RagdollState.GetUp:
                    pose = ProceduralPose.GetUp(rc.Prone != 0, math.saturate(rc.StateTime / t.GetUpDuration));
                    capRot = quaternion.LookRotationSafe(rc.GetUpYawDir, new float3(0, 1, 0));
                    if (rc.Authority != RagdollAuthority.Local)
                    {
                        // remote: blend from where the hips lie toward the server capsule
                        var hips = xfLookup[buf[RigDef.Pelvis].Body].Position;
                        float k = math.saturate(rc.StateTime / t.GetUpDuration);
                        capPos = math.lerp(new float3(hips.x, capPos.y, hips.z), capPos, k * k * (3 - 2 * k));
                    }
                    break;
                case RagdollState.Ragdoll:
                {
                    var hips = xfLookup[buf[RigDef.Pelvis].Body];
                    if (rc.FallPose != 0)
                    {
                        // brace, or protect the head when going head-first
                        float3 up = math.rotate(hips.Rotation, new float3(0, 1, 0));
                        pose = up.y < -0.2f ? ProceduralPose.ProtectHead() : ProceduralPose.Brace();
                    }
                    else if (rc.StateTime < t.ProtectTime + 0.5f)
                    {
                        // protective arms (Euphoria catch-fall): reach the way the body is falling
                        float2 v = velLookup[buf[RigDef.Pelvis].Body].Linear.xz;
                        float2 fwd = math.normalizesafe(math.rotate(hips.Rotation, new float3(0, 0, 1)).xz);
                        float sp = math.length(v);
                        float back = sp > 0.3f ? math.saturate(0.5f - 0.5f * math.dot(v / sp, fwd)) : 0.5f;
                        pose = Pose.Lerp(ProceduralPose.Brace(), ProceduralPose.CatchBack(), back * back * (3 - 2 * back));
                    }
                    else pose = ProceduralPose.Idle(0f);
                    break;
                }
                case RagdollState.Dead:
                    pose = ProceduralPose.Idle(0f);
                    break;
                case RagdollState.Stagger:
                    pose = ProceduralPose.Walk(rc.StateTime * 1.4f);
                    break;
                default:
                    pose = ProceduralPose.Idle(rc.AnimTime);
                    break;
            }
            var pos = new FixedList512Bytes<float3>(); var rot = new FixedList512Bytes<quaternion>();
            var lr = rigLocal[rc.Rig];
            lr.Clear();
            if (fromAnim)
            {
                var at = animTargets[e];
                for (int i = 0; i < RigDef.BodyCount; i++) { pos.Add(at[i].Pos); rot.Add(at[i].Rot); lr.Add(new RigLocalTarget { Value = at[i].Local }); }
            }
            else
            {
                ProceduralPose.FK(pose, capPos, capRot, ref defs.Value.Bodies, ref pos, ref rot);
                for (int i = 0; i < RigDef.BodyCount; i++) lr.Add(new RigLocalTarget { Value = pose.Local[i] });
            }
            for (int i = 0; i < buf.Length; i++)
            {
                var b = buf[i];
                b.PrevTargetPos = b.TargetPos; b.PrevTargetRot = b.TargetRot;
                b.TargetPos = pos[i]; b.TargetRot = rot[i];
                buf[i] = b;
            }
        }
    }
}

[InternalBufferCapacity(12)]
public struct RigLocalTarget : IBufferElementData { public quaternion Value; }

// =====================================================================================
// State machine: settle, get-up (local), regain pins, death fade and freeze, release to pool.
// =====================================================================================

[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(RagdollTickGroup))]
[UpdateAfter(typeof(RagdollPoseSystem))]
[BurstCompile]
public partial struct RagdollStateSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RigDefBlob>();

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var em = state.EntityManager;
        float dt = SystemAPI.Time.DeltaTime;
        float now = (float)SystemAPI.Time.ElapsedTime;
        var t = SystemAPI.GetSingleton<RagdollTuning>();
        ref var defs = ref SystemAPI.GetSingleton<RigDefBlob>().Value.Value.Bodies;
        var q = SystemAPI.QueryBuilder().WithAll<RagdollCharacter, RagdollMetrics>().Build();
        var chars = q.ToEntityArray(Allocator.Temp);
        var sleep = new NativeList<Entity>(8, Allocator.Temp); var wake = new NativeList<Entity>(4, Allocator.Temp);
        foreach (var ch in chars)
        {
            var rc = em.GetComponentData<RagdollCharacter>(ch);
            if (rc.Asleep != 0 && (rc.State != RagdollState.Puppet || rc.Rig == Entity.Null))
            {
                // left Puppet without a trigger (LOD, steal): a rig still held wakes, a parked one is reset on its next Activate
                if (rc.Rig != Entity.Null) wake.Add(rc.Rig);
                rc.Asleep = 0; em.SetComponentData(ch, rc);
            }
            if (rc.State == RagdollState.Animated) continue;
            var m = em.GetComponentData<RagdollMetrics>(ch);
            rc.StateTime += dt; rc.SinceTrigger += dt;

            if (rc.Rig == Entity.Null)
            {
                // animation-only fallback (pool exhausted): a canned knockdown of fixed length
                // (remote: the knockdown lasts until the server's get-up trigger; a rigless stagger ends with its steps)
                bool down = rc.State == RagdollState.Ragdoll || rc.State == RagdollState.GetUp;
                if (down && rc.StateTime > 2.5f && (rc.Authority != RagdollAuthority.Remote || rc.State == RagdollState.GetUp)
                    || (rc.State == RagdollState.Stagger || rc.State == RagdollState.Partial) && rc.StateTime > t.StaggerTime)
                { rc.State = RagdollState.Animated; rc.Knocked = 0; }
                em.SetComponentData(ch, rc);
                continue;
            }

            var bodies = em.GetBuffer<RigBody>(rc.Rig);
            float hipsSpeed = math.length(em.GetComponentData<PhysicsVelocity>(bodies[RigDef.Pelvis].Body).Linear);
            float maxSpeed = 0, maxOff = 0;
            for (int i = 0; i < bodies.Length; i++)
            {
                maxSpeed = math.max(maxSpeed, math.length(em.GetComponentData<PhysicsVelocity>(bodies[i].Body).Linear));
                maxOff = math.max(maxOff, math.distance(em.GetComponentData<LocalTransform>(bodies[i].Body).Position, bodies[i].TargetPos));
            }
            bool still = hipsSpeed < t.SettleSpeed && maxSpeed < t.SettleBodySpeed;
            rc.SettleTimer = still ? rc.SettleTimer + dt : 0;
            bool release = false;

            // PuppetMaster knock-out: a body that lost pin and drifted KnockOutDistance from its animated target means
            // the balance is gone (only the owner decides it; remote clients follow the server's triggers)
            if (rc.Authority == RagdollAuthority.Local && t.KnockOutDistance > 0f && rc.Asleep == 0 &&
                (rc.State == RagdollState.Puppet || rc.State == RagdollState.Partial || rc.State == RagdollState.Stagger))
            {
                bool lost = false;
                // stepping, or just stopped stepping and the legs are still catching up with their targets
                bool stepping = rc.State == RagdollState.Stagger ||
                                rc.State == RagdollState.Partial && math.lengthsq(rc.StaggerVel) > 0f && rc.SinceTrigger < t.StaggerTime + 0.8f;
                for (int i = 0; i < bodies.Length && !lost; i++)
                {
                    if (bodies[i].Pin >= 0.999f) continue;
                    if (stepping && defs[i].Region == 3) continue; // stepping legs are allowed to lag their walk targets
                    // PuppetMaster group overrides (knockOutDistanceMlp): flailing arms and a snapping head are not a lost balance
                    float mlp = defs[i].Region switch { 0 => 2f, 2 => 4f, _ => 1f } * (stepping ? 2f : 1f);
                    float dd = math.distance(em.GetComponentData<LocalTransform>(bodies[i].Body).Position, bodies[i].TargetPos);
                    lost = dd > t.KnockOutDistance * mlp;
                    if (lost) { m.KoBody = (byte)(i + 1); m.KoDist = dd; }
                }
                if (lost && em.HasComponent<RagdollTrigger>(ch))
                {
                    var tr = em.GetComponentData<RagdollTrigger>(ch);
                    var hipsV = em.GetComponentData<PhysicsVelocity>(bodies[RigDef.Pelvis].Body).Linear;
                    var tick = SystemAPI.GetSingleton<RagdollTickControl>().Tick;
                    RagdollAuthoritySystem.Write(ref tr, TriggerKind.KnockOut, RigDef.Pelvis, hipsV,
                        em.GetComponentData<LocalTransform>(bodies[RigDef.Pelvis].Body).Position, tick);
                    em.SetComponentData(ch, tr);
                }
            }

            switch (rc.State)
            {
                case RagdollState.Puppet:
                {
                    bool pinned = true;
                    for (int i = 0; i < bodies.Length; i++) { var b = bodies[i]; b.Pin = math.min(1f, b.Pin + t.RegainPinSpeed * dt); bodies[i] = b; pinned &= b.Pin >= 0.999f; }
                    if (rc.Asleep == 0 && pinned && t.PuppetSleepAfter > 0f && rc.StateTime > t.PuppetSleepAfter) { rc.Asleep = 1; sleep.Add(rc.Rig); }
                    break;
                }
                case RagdollState.Stagger:
                {
                    // stepping: upper body regains, legs stay loose until the steps are done
                    bool stepping = rc.StateTime < t.StaggerTime;
                    for (int i = 0; i < bodies.Length; i++)
                    {
                        var b = bodies[i];
                        float cap = stepping && i >= RigDef.ThighL ? t.StaggerLegPin : 1f;
                        b.Pin = math.min(cap, b.Pin + t.RegainPinSpeed * dt);
                        bodies[i] = b;
                    }
                    if (!stepping) { rc.State = RagdollState.Partial; rc.StateTime = 0; }
                    break;
                }
                case RagdollState.Partial:
                {
                    bool all = true;
                    for (int i = 0; i < bodies.Length; i++)
                    {
                        var b = bodies[i]; b.Pin = math.min(1f, b.Pin + t.RegainPinSpeed * dt); bodies[i] = b;
                        all &= b.Pin >= 0.999f;
                    }
                    if (all && maxOff < 0.06f) { m.Settled = 1; m.SettleTime = now - m.TriggerTime; release = true; }
                    else if (rc.StateTime > 4f) release = true; // never hold a flinch rig forever
                    break;
                }
                case RagdollState.Ragdoll:
                {
                    bool settled = rc.SettleTimer >= t.SettleTime && rc.SinceTrigger >= t.MinRagdollTime;
                    bool timeout = rc.SinceTrigger >= t.MaxRagdollTime;
                    if ((settled || timeout) && m.Settled == 0)
                    {
                        m.Settled = 1; m.SettleTime = now - m.TriggerTime;
                        m.HipsAtSettle = em.GetComponentData<LocalTransform>(bodies[RigDef.Pelvis].Body).Position;
                    }
                    if (m.Settled != 0 && rc.Authority == RagdollAuthority.Local)
                        RagdollTriggerSystem.StartGetUp(ref state, ch, ref rc, ref m, true, now, ref defs, t);
                    break;
                }
                case RagdollState.GetUp:
                {
                    float pin = math.saturate(rc.StateTime / t.GetUpPinBlend);
                    for (int i = 0; i < bodies.Length; i++) { var b = bodies[i]; b.Pin = pin; bodies[i] = b; }
                    if (rc.StateTime >= t.GetUpDuration)
                    {
                        m.GotUp = 1; release = true; rc.Knocked = 0;
                        if (em.HasComponent<ThirdPersonCharacterControl>(ch))
                        {
                            var c = em.GetComponentData<ThirdPersonCharacterControl>(ch); c.Knocked = 0; em.SetComponentData(ch, c);
                        }
                    }
                    break;
                }
                case RagdollState.Dead:
                {
                    if (rc.SettleTimer >= t.SettleTime + t.FreezeDelay && rc.SinceTrigger > t.MinRagdollTime || rc.SinceTrigger > t.MaxRagdollTime)
                    {
                        if (m.Settled == 0) { m.Settled = 1; m.SettleTime = now - m.TriggerTime; }
                        rc.State = RagdollState.Frozen; m.Frozen = 1; m.FreezeTime = now - m.TriggerTime;
                        var r = em.GetComponentData<RagdollRig>(rc.Rig); r.FrozenAt = now; em.SetComponentData(rc.Rig, r);
                        for (int i = 0; i < bodies.Length; i++)
                        {
                            var e = bodies[i].Body;
                            var pm = em.GetComponentData<PhysicsMass>(e);
                            pm.InverseMass = 0; pm.InverseInertia = 0;
                            em.SetComponentData(e, pm);
                            em.SetComponentData(e, new PhysicsVelocity());
                            em.SetComponentData(e, new PhysicsGravityFactor { Value = 0f }); // kinematic bodies still get gravity
                        }
                    }
                    break;
                }
            }
            if (release && rc.KeepRig != 0)
            {
                // PuppetMaster mode: back to Puppet, the rig stays
                m.Released = 1; m.ReleaseTime = now - m.TriggerTime;
                rc.State = RagdollState.Puppet; rc.StateTime = 0;
                em.SetComponentData(ch, rc); em.SetComponentData(ch, m);
                continue;
            }
            if (release)
            {
                m.Released = 1; m.ReleaseTime = now - m.TriggerTime;
                var rig = rc.Rig;
                rc.Rig = Entity.Null; rc.State = RagdollState.Animated; rc.StateTime = 0;
                em.SetComponentData(ch, rc); em.SetComponentData(ch, m);
                RagdollTriggerSystem.Park(em, rig);
                continue;
            }
            em.SetComponentData(ch, rc);
            em.SetComponentData(ch, m);
        }
        for (int i = 0; i < wake.Length; i++) RagdollTriggerSystem.Wake(em, wake[i], ref defs);
        for (int i = 0; i < sleep.Length; i++) RagdollTriggerSystem.Sleep(em, sleep[i]);
    }
}

// =====================================================================================
// Drive: PuppetMaster pin + muscle, plus the tether to the capsule. Velocity changes before the step.
// =====================================================================================

[UpdateInGroup(typeof(RagdollTickGroup))]
[UpdateAfter(typeof(RagdollStateSystem))]
[BurstCompile]
public partial struct RagdollDriveSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RigDefBlob>();

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        state.CompleteDependency();
        float dt = SystemAPI.Time.DeltaTime;
        var t = SystemAPI.GetSingleton<RagdollTuning>();
        var defs = SystemAPI.GetSingleton<RigDefBlob>().Value;
        float3 g = SystemAPI.TryGetSingleton<PhysicsStep>(out var ps) ? ps.Gravity : new float3(0, -9.81f, 0);
        var xfs = SystemAPI.GetComponentLookup<LocalTransform>(false);
        var vels = SystemAPI.GetComponentLookup<PhysicsVelocity>(false);
        var masses = SystemAPI.GetComponentLookup<PhysicsMass>(true);
        var rigBodies = SystemAPI.GetBufferLookup<RigBody>(true);
        var rigLocal = SystemAPI.GetBufferLookup<RigLocalTarget>(true);

        foreach (var (rcRef, cap) in SystemAPI.Query<RefRO<RagdollCharacter>, RefRO<LocalTransform>>())
        {
            var rc = rcRef.ValueRO;
            if (rc.Rig == Entity.Null || rc.State == RagdollState.Frozen || rc.State == RagdollState.Animated) continue;
            var buf = rigBodies[rc.Rig];
            var local = rigLocal[rc.Rig];
            if (local.Length != RigDef.BodyCount) continue;
            ref var bodies = ref defs.Value.Bodies;

            if (rc.Asleep != 0)
            {
                // sleeping puppet: kinematic bodies reach their animated targets this step (no pins, no muscles)
                for (int i = 0; i < buf.Length; i++)
                {
                    var rb = buf[i]; var e = rb.Body;
                    var x = xfs[e]; var v = vels[e];
                    v.Linear = (rb.TargetPos - x.Position) / dt;
                    v.SetAngularVelocityWorldSpace(masses[e], x.Rotation, AngleAxisPerSecond(math.mul(rb.TargetRot, math.inverse(x.Rotation)), dt));
                    vels[e] = v;
                }
                continue;
            }

            float stateMuscle = rc.State switch
            {
                RagdollState.Ragdoll => rc.FallPose != 0 ? t.FallMuscle : math.lerp(t.ProtectMuscle, t.RagdollMuscle, math.saturate((rc.StateTime - t.ProtectTime) / 0.5f)),
                RagdollState.Dead => math.lerp(t.RagdollMuscle, t.DeadMuscle, math.saturate(rc.StateTime / t.KillDuration)),
                _ => 1f,
            };

            // 1) pins (world-space velocity pull, Muscle.Pin)
            for (int i = 0; i < buf.Length; i++)
            {
                var rb = buf[i];
                if (rb.Pin <= 0f) continue;
                float w = math.pow(rb.Pin, t.PinPow);
                var e = rb.Body;
                var x = xfs[e]; var v = vels[e]; var m = masses[e];
                float3 off = rb.TargetPos - x.Position;
                float3 vt = (rb.TargetPos - rb.PrevTargetPos) / dt;
                if (math.lengthsq(vt) > 900f) vt = 0; // > 30 m/s: the animation teleported (PuppetMaster.Teleport), no target velocity
                float3 dv = (-v.Linear + vt + off / dt - g * dt) * w;
                if (t.PinDistanceFalloff > 0f) dv /= 1f + math.lengthsq(off) * t.PinDistanceFalloff;
                v.Linear += dv;
                if (t.AngularPin > 0f)
                {
                    float3 wErr = AngleAxisPerSecond(math.mul(rb.TargetRot, math.inverse(x.Rotation)), dt);
                    float3 wNow = v.GetAngularVelocityWorldSpace(m, x.Rotation);
                    v.SetAngularVelocityWorldSpace(m, x.Rotation, wNow + (wErr - wNow) * w * t.AngularPin);
                }
                vels[e] = v;
            }

            // 2) muscles (relative rotation drive, equal and opposite angular impulses)
            for (int i = 1; i < buf.Length; i++)
            {
                bool pinnedState = rc.State == RagdollState.Partial || rc.State == RagdollState.Puppet || rc.State == RagdollState.Stagger;
                float muscle = stateMuscle * (pinnedState ? math.lerp(t.RagdollMuscle, 1f, buf[i].Pin) : 1f);
                if (muscle <= 0f) continue;
                int p = bodies[i].Parent;
                var ec = buf[i].Body; var ep = buf[p].Body;
                var xc = xfs[ec]; var xp = xfs[ep];
                var vc = vels[ec]; var vp = vels[ep];
                var mc = masses[ec]; var mp = masses[ep];
                quaternion target = math.mul(xp.Rotation, local[i].Value);
                float3 wErr = AngleAxisPerSecond(math.mul(target, math.inverse(xc.Rotation)), dt);
                float3 wc = vc.GetAngularVelocityWorldSpace(mc, xc.Rotation);
                float3 wp = vp.GetAngularVelocityWorldSpace(mp, xp.Rotation);
                float3 rel = wc - wp;
                float3 dRel = (wErr * t.MuscleSpring - rel * t.MuscleDamper) * math.saturate(muscle);
                float len = math.length(dRel);
                if (len < 1e-5f) continue;
                if (len > t.MaxMuscleDeltaW) { dRel *= t.MaxMuscleDeltaW / len; len = t.MaxMuscleDeltaW; }
                float3 dir = dRel / len;
                float invC = InvInertiaAlong(mc, xc.Rotation, dir);
                float invP = InvInertiaAlong(mp, xp.Rotation, dir);
                float eff = 1f / math.max(invC + invP, 1e-6f);
                float3 L = dir * len * eff;
                vc.ApplyAngularImpulseWorldSpace(mc, xc.Position, xc.Rotation, L);
                vp.ApplyAngularImpulseWorldSpace(mp, xp.Position, xp.Rotation, -L);
                vels[ec] = vc; vels[ep] = vp;
            }

            // 3) tether: past TetherRadius the hips get a spring toward the capsule (horizontal)
            if (rc.State == RagdollState.Ragdoll || rc.State == RagdollState.Dead)
            {
                var hips = buf[RigDef.Pelvis].Body;
                var hx = xfs[hips]; var hv = vels[hips];
                float2 d = hx.Position.xz - cap.ValueRO.Position.xz;
                float dist = math.length(d);
                if (dist > t.TetherRadius)
                {
                    float2 n = d / dist;
                    float radial = math.dot(hv.Linear.xz, n);
                    float a = t.TetherStiffness * (dist - t.TetherRadius) + t.TetherDamping * math.max(radial, 0f);
                    // whole-body pull: pulling the hips alone yanks them out of the joint limits
                    for (int i = 0; i < buf.Length; i++) { var bv = vels[buf[i].Body]; bv.Linear.xz -= n * a * dt; vels[buf[i].Body] = bv; }
                }
            }

            // 4) stability clamp relative to the pelvis (keeps whole-body speed, e.g. a car launch)
            {
                float3 refVel = vels[buf[RigDef.Pelvis].Body].Linear;
                for (int i = 0; i < buf.Length; i++)
                {
                    var e = buf[i].Body;
                    var v = vels[e];
                    Clamp(ref v, masses[e], xfs[e].Rotation, i == 0 ? v.Linear : refVel, t);
                    vels[e] = v;
                }
            }
        }
    }

    static void Clamp(ref PhysicsVelocity v, in PhysicsMass m, quaternion rot, float3 refVel, in RagdollTuning t)
    {
        float3 rel = v.Linear - refVel;
        float rl = math.length(rel);
        if (rl > t.MaxRelSpeed) v.Linear = refVel + rel * (t.MaxRelSpeed / rl);
        float3 w = v.GetAngularVelocityWorldSpace(m, rot);
        float wl = math.length(w);
        if (wl > t.MaxAngSpeed) v.SetAngularVelocityWorldSpace(m, rot, w * (t.MaxAngSpeed / wl));
    }

    static float3 AngleAxisPerSecond(quaternion q, float dt)
    {
        q = math.normalizesafe(q);
        if (q.value.w < 0) q.value = -q.value;
        float s = math.length(q.value.xyz);
        if (s < 1e-6f) return 0;
        float angle = 2f * math.atan2(s, q.value.w);
        return q.value.xyz / s * (angle / dt);
    }

    static float InvInertiaAlong(in PhysicsMass m, quaternion bodyRot, float3 dirWorld)
    {
        var r = math.mul(bodyRot, m.InertiaOrientation);
        float3 dl = math.rotate(math.inverse(r), dirWorld);
        return math.dot(dl * dl, m.InverseInertia);
    }
}

// =====================================================================================
// Monitor: NaN, explosions, joint separation, joint limit violations.
// =====================================================================================

[UpdateInGroup(typeof(RagdollTickGroup))]
[UpdateAfter(typeof(RagdollPhysicsGroup))]
[BurstCompile]
public partial struct RagdollMonitorSystem : ISystem
{
    public const float LimitTolDeg = 15f;

    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RigDefBlob>();

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        state.CompleteDependency();
        var defs = SystemAPI.GetSingleton<RigDefBlob>().Value;
        var xfs = SystemAPI.GetComponentLookup<LocalTransform>(true);
        var vels = SystemAPI.GetComponentLookup<PhysicsVelocity>(true);
        var rigBodies = SystemAPI.GetBufferLookup<RigBody>(true);
        foreach (var (rcRef, mRef) in SystemAPI.Query<RefRO<RagdollCharacter>, RefRW<RagdollMetrics>>())
        {
            var rc = rcRef.ValueRO;
            if (rc.Rig == Entity.Null || rc.State == RagdollState.Frozen) continue;
            ref var m = ref mRef.ValueRW;
            ref var bodies = ref defs.Value.Bodies;
            var buf = rigBodies[rc.Rig];
            m.ActiveFrames++;
            bool nan = false, viol = false; int worst = 0; float worstOver = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                var x = xfs[buf[i].Body];
                var v = vels[buf[i].Body];
                if (!math.all(math.isfinite(x.Position)) || !math.all(math.isfinite(v.Linear))) nan = true;
                if (math.length(v.Linear) > 30f && m.FastFrame == 0) { m.FastFrame = m.ActiveFrames; m.FastAt = rc.StateTime; m.FastBody = i; m.FastState = rc.State; }
                m.MaxBodySpeed = math.max(m.MaxBodySpeed, math.length(v.Linear));
                if (i == 0) continue;
                int p = bodies[i].Parent;
                var xp = xfs[buf[p].Body];
                float3 pivP = xp.Position + math.rotate(xp.Rotation, bodies[i].Pivot - bodies[p].Center);
                float3 pivC = x.Position + math.rotate(x.Rotation, bodies[i].Pivot - bodies[i].Center);
                m.MaxJointSeparation = math.max(m.MaxJointSeparation, math.distance(pivP, pivC));

                quaternion qr = math.normalizesafe(math.mul(math.inverse(xp.Rotation), x.Rotation));
                float3 ax = bodies[i].Axis;
                float over;
                if (bodies[i].Joint == RigDef.JointType.Hinge)
                {
                    float tw = Twist(qr, ax);
                    float swing = math.degrees(math.acos(math.clamp(math.dot(ax, math.rotate(qr, ax)), -1f, 1f)));
                    over = math.max(math.max(tw - bodies[i].Twist.y, bodies[i].Twist.x - tw), swing);
                }
                else
                {
                    float swing = math.degrees(math.acos(math.clamp(math.dot(ax, math.rotate(qr, ax)), -1f, 1f)));
                    float tw = Twist(qr, ax);
                    over = math.max(swing - bodies[i].Cone, math.max(tw - bodies[i].Twist.y, bodies[i].Twist.x - tw));
                }
                m.MaxLimitOvershootDeg = math.max(m.MaxLimitOvershootDeg, over);
                if (over > LimitTolDeg) { viol = true; if (over > worstOver) { worstOver = over; worst = i; } }
            }
            if (nan) m.NaNFrames++;
            if (viol) { m.LimitViolationFrames++; if (rc.State == RagdollState.Ragdoll) m.ViolRagdoll++; else if (rc.State == RagdollState.GetUp) m.ViolGetUp++; else m.ViolOther++; m.WorstJoint = worst; }
        }
    }

    static float Twist(quaternion q, float3 axis)
    {
        float d = math.dot(q.value.xyz, axis);
        float a = math.degrees(2f * math.atan2(d, q.value.w));
        if (a > 180f) a -= 360f; else if (a < -180f) a += 360f;
        return a;
    }
}
