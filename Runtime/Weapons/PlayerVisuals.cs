using Unity.Netcode;
using Rukhanka;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using Hash128 = Unity.Entities.Hash128;

// =====================================================================================
// Client presentation of the player (CharLab): UCC demo clips on the Synty rig through Rukhanka's scripted animator
// (locomotion 2D blend in character space + masked upper-body gun pose), spine pitch toward the aim, guns at the right
// hand, shot / grenade / explosion FX. Nothing here feeds back into the simulation.
// =====================================================================================

/// On the player's visual (Synty rig). Active = locomotion layers (else the ped PedAnim path: melee, get-up).
public struct PlayerAnim : IComponentData
{
    public float2 Vel;        // m/s in character space (x right, y forward)
    public float Phase;       // locomotion normalized time
    public float UpperW;      // gun layer weight (eased)
    public float AimW;        // idle -> aim pose (eased)
    public float Pitch;       // aim pitch, degrees (+ up), spine bend
    public float CrouchW;     // stand -> crouch locomotion (eased)
    public float CPhase;      // crouch locomotion normalized time
    public float ActT;        // action progress 0..1 (from the ghosted ActTick, so every client agrees)
    public float ActDur;      // action length in seconds (the clip plays at up to 2x to fit, then holds its last part)
    public float VelY;        // vertical speed (jump rise vs fall)
    public byte ActClip;      // PlayerClip of the running action, 0 = none
    public byte CoverIdle, CoverWalk, HangLeft;
    public float WalkSpeed;   // m/s at which CoverWalk plays at full weight (cover, hang, swim)   // in cover (not popped): the Invector cover idle / walk pair, 0 = not in cover
    public byte Grounded, Slot, Aim, Active;
    public byte LayerClip;    // upper-body layered move (reload / throw: AbilityTable layer rows), 0 = none
    public float LayerT;      // its progress 0..1 (ghosted start tick)
}

/// On the player ghost (client): its gun visual entities.
public struct GunVisuals : ICleanupComponentData { public Entity Pistol, Rifle, Launcher, Owner; }

/// Fills the Rukhanka submission for players in locomotion: 2D blend (walk/run x 4 directions + idle) and the gun pose
/// on layer 1 through the upper-body mask.
[UpdateInGroup(typeof(RukhankaAnimationSystemGroup))]
[UpdateBefore(typeof(AnimationProcessSystem))]
[UpdateAfter(typeof(PedAnimSystem))]
[BurstCompile]
public partial struct PlayerAnimSystem : ISystem
{
    NativeArray<ScriptedAnimator.BlendTree2DMotionElement> m_Pos, m_CPos;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<BlobDatabaseSingleton>();
        m_Pos = new NativeArray<ScriptedAnimator.BlendTree2DMotionElement>(9, Allocator.Persistent);
        float2[] p =
        {
            0, new float2(0, PlayerClip.Walk), new float2(0, -PlayerClip.WalkBack), new float2(-PlayerClip.Walk, 0), new float2(PlayerClip.Walk, 0),
            new float2(0, PlayerClip.Run), new float2(0, -PlayerClip.RunBack), new float2(-PlayerClip.RunSide, 0), new float2(PlayerClip.RunSide, 0),
        };
        for (int i = 0; i < 9; i++) m_Pos[i] = new ScriptedAnimator.BlendTree2DMotionElement { pos = p[i], motionIndex = i };
        m_CPos = new NativeArray<ScriptedAnimator.BlendTree2DMotionElement>(5, Allocator.Persistent);
        float2[] cp = { 0, new float2(0, PlayerClip.Crouch), new float2(0, -PlayerClip.Crouch), new float2(-PlayerClip.Crouch, 0), new float2(PlayerClip.Crouch, 0) };
        for (int i = 0; i < 5; i++) m_CPos[i] = new ScriptedAnimator.BlendTree2DMotionElement { pos = cp[i], motionIndex = i };
    }

    public void OnDestroy(ref SystemState state) { if (m_Pos.IsCreated) m_Pos.Dispose(); if (m_CPos.IsCreated) m_CPos.Dispose(); }

    [BurstCompile]
    partial struct Job : IJobEntity
    {
        [ReadOnly] public NativeHashMap<Hash128, BlobAssetReference<AnimationClipBlob>> Db;
        [ReadOnly] public NativeHashMap<Hash128, BlobAssetReference<AvatarMaskBlob>> Masks;
        [ReadOnly] public NativeArray<ScriptedAnimator.BlendTree2DMotionElement> Pos, CPos;
        public float Dt;

        void Execute(ref PlayerAnim a, ref DynamicBuffer<AnimationToProcessComponent> atps, in PedClips clips)
        {
            if (a.Active == 0 || !clips.Blob.IsCreated || clips.Clips.Length < PlayerClip.Count) return;
            ScriptedAnimator.ResetAnimationState(ref atps);
            // base layer: locomotion
            float sp = math.length(a.Vel);
            if (a.ActClip != 0 && Db.TryGetValue(clips.Clips[a.ActClip], out var act))
            {   // action (roll, landing): full body at the time the ghosted start tick gives
                float len = math.max(act.Value.length, 0.05f), dur = math.max(a.ActDur, 0.05f);
                float rate = math.clamp(len / dur, 1f, 2f);                       // clip seconds per act second
                ScriptedAnimator.PlayAnimation(ref atps, act, math.saturate(a.ActT * dur * rate / len));
            }
            else if (a.CoverIdle != 0 && Db.TryGetValue(clips.Clips[a.CoverIdle], out var cidle) && Db.TryGetValue(clips.Clips[a.CoverWalk], out var cwalk))
            {   // cover: idle <-> sideways walk by the speed along the wall
                bool hang = a.CoverIdle == PlayerClip.HangIdle || a.CoverIdle == PlayerClip.ClimbIdle;   // shimmy left = the clip backwards
                float csp = a.CoverIdle == PlayerClip.ClimbIdle ? math.max(sp, math.abs(a.VelY)) : sp;   // climbing up / down counts (Sol slice-15)
                float w = math.saturate(csp / math.max(0.1f, a.WalkSpeed > 0 ? a.WalkSpeed : CharAct.CoverSpeed));
                float dir = hang && a.HangLeft != 0 ? -1f : 1f;
                a.CPhase = math.frac(1f + a.CPhase + dir * Dt * math.max(w, 0.3f) / math.max(cwalk.Value.length, 0.3f));
                a.Phase = math.frac(a.Phase + Dt / math.max(cidle.Value.length, 0.3f));
                if (w < 0.999f) ScriptedAnimator.PlayAnimation(ref atps, cidle, a.Phase, 1f - w);
                if (w > 0.001f) ScriptedAnimator.PlayAnimation(ref atps, cwalk, a.CPhase, w);
            }
            else if (a.Grounded == 0 && a.VelY > 0.5f && Db.TryGetValue(clips.Clips[PlayerClip.JumpRun], out var jump))
            {   // rising: the jump clip, held near its apex pose
                a.Phase = math.min(a.Phase + Dt / math.max(jump.Value.length, 0.1f), 0.6f);
                ScriptedAnimator.PlayAnimation(ref atps, jump, a.Phase);
            }
            else if (a.Grounded == 0 && Db.TryGetValue(clips.Clips[PlayerClip.Fall], out var fall))
            {
                a.Phase = math.frac(a.Phase + Dt / math.max(fall.Value.length, 0.1f));
                ScriptedAnimator.PlayAnimation(ref atps, fall, a.Phase);
            }
            else
            {
                var arr = new NativeArray<BlobAssetReference<AnimationClipBlob>>(9, Allocator.Temp);
                var ids = new FixedList32Bytes<byte> { PlayerClip.Idle, PlayerClip.WalkF, PlayerClip.WalkB, PlayerClip.WalkL, PlayerClip.WalkR, PlayerClip.RunF, PlayerClip.RunB, PlayerClip.RunL, PlayerClip.RunR };
                for (int i = 0; i < 9; i++) { Db.TryGetValue(clips.Clips[ids[i]], out var c); arr[i] = c; }
                // one phase for all directions (Unity blend-tree sync); cycle from walk to run with speed, sped up past the run clip
                float run = math.saturate((sp - PlayerClip.Walk) / (PlayerClip.Run - PlayerClip.Walk));
                float cycle = math.lerp(PlayerClip.WalkCycle, PlayerClip.RunCycle, run);
                float rate = sp < 0.05f ? 0.2f : math.max(math.min(1f, sp / PlayerClip.Walk), sp / PlayerClip.Run);
                a.Phase = math.frac(a.Phase + Dt * math.max(rate, 0.2f) / cycle);
                float2 v = sp > 7f ? a.Vel * (6f / sp) : a.Vel;                      // sprint: the run blend, played faster
                float cw = math.saturate(a.CrouchW);
                if (cw < 0.999f) ScriptedAnimator.PlayBlendTree2D(ref atps, arr, Pos, v, a.Phase, MotionBlob.Type.BlendTree2DFreeformDirectional, 1f - cw);
                if (cw > 0.001f)
                {   // crouch locomotion (UCC Crouch clips): its own phase, played at speed / clip speed
                    var carr = new NativeArray<BlobAssetReference<AnimationClipBlob>>(5, Allocator.Temp);
                    var cids = new FixedList32Bytes<byte> { PlayerClip.CrouchIdle, PlayerClip.CrouchF, PlayerClip.CrouchB, PlayerClip.CrouchL, PlayerClip.CrouchR };
                    for (int i = 0; i < 5; i++) { Db.TryGetValue(clips.Clips[cids[i]], out var c); carr[i] = c; }
                    float len = carr[1].IsCreated ? math.max(carr[1].Value.length, 0.3f) : 1f;
                    a.CPhase = math.frac(a.CPhase + Dt * math.max(sp / PlayerClip.Crouch, 0.3f) / len);
                    ScriptedAnimator.PlayBlendTree2D(ref atps, carr, CPos, a.Vel, a.CPhase, MotionBlob.Type.BlendTree2DFreeformDirectional, cw);
                }
            }
            // layer 1: a layered move (reload, throw) fitted to its row's ticks, else the gun pose (idle <-> aim), upper body only
            if (a.LayerClip != 0 && Masks.TryGetValue(clips.UpperBodyMask, out var lmask) && Db.TryGetValue(clips.Clips[a.LayerClip], out var lc))
            {
                atps.Add(new AnimationToProcessComponent
                {
                    animation = lc, time = math.saturate(a.LayerT), weight = 1f, avatarMask = lmask, blendMode = AnimationBlendingMode.Override,
                    layerIndex = 1, layerWeight = 1f, motionId = (uint)atps.Length,
                });
            }
            else if (a.UpperW > 0.001f && Masks.TryGetValue(clips.UpperBodyMask, out var mask))
            {
                byte idle = a.Slot == GunSlot.Pistol ? PlayerClip.PistolIdle : a.Slot == GunSlot.Launcher ? PlayerClip.LauncherAim : PlayerClip.RifleIdle;
                byte aim = a.Slot == GunSlot.Pistol ? PlayerClip.PistolAim : a.Slot == GunSlot.Launcher ? PlayerClip.LauncherAim : PlayerClip.RifleAim;
                if (Db.TryGetValue(clips.Clips[idle], out var ci) && Db.TryGetValue(clips.Clips[aim], out var ca))
                {
                    Add(ref atps, ci, (1f - a.AimW), mask, a.UpperW);
                    Add(ref atps, ca, a.AimW, mask, a.UpperW);
                }
            }
        }

        static void Add(ref DynamicBuffer<AnimationToProcessComponent> atps, BlobAssetReference<AnimationClipBlob> c, float w, BlobAssetReference<AvatarMaskBlob> mask, float layerW)
        {
            if (w <= 0.001f) return;
            atps.Add(new AnimationToProcessComponent
            {
                animation = c, time = 0f, weight = w, avatarMask = mask, blendMode = AnimationBlendingMode.Override,
                layerIndex = 1, layerWeight = layerW, motionId = (uint)atps.Length,
            });
        }
    }

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var db = SystemAPI.GetSingleton<BlobDatabaseSingleton>();
        state.Dependency = new Job { Db = db.animations, Masks = db.avatarMasks, Pos = m_Pos, CPos = m_CPos, Dt = SystemAPI.Time.DeltaTime }.ScheduleParallel(state.Dependency);
    }
}

/// After the animation: bend the spine toward the aim pitch (the UCC clips aim level; UCC does this with IK) and put the
/// equipped gun in the right hand, pointing along the aim.
[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(RukhankaAnimationInjectionSystemGroup))]
[UpdateAfter(typeof(HandoffInjectSystem))]
public partial class PlayerPoseSystem : SystemBase
{
    protected override void OnCreate() => RequireForUpdate<RuntimeAnimationData>();

    protected override void OnUpdate()
    {
        var em = EntityManager;
        em.CompleteAllTrackedJobs();
        var rad = SystemAPI.GetSingleton<RuntimeAnimationData>();
        foreach (var (gun, vis, gv, xf) in SystemAPI.Query<RefRO<Gun>, RefRO<VisualOf>, RefRO<GunVisuals>, RefRO<LocalTransform>>())
        {
            var ped = vis.ValueRO.Visual;
            if (!em.Exists(ped) || !em.HasComponent<PlayerAnim>(ped) || !em.HasComponent<RigDefinitionComponent>(ped)) continue;
            var pa = em.GetComponentData<PlayerAnim>(ped);
            var rdc = em.GetComponentData<RigDefinitionComponent>(ped);
            if (!rdc.HasFramePose) continue;
            // no humanoid data (non-human avatar at bake): no bones to pose, the gun falls back to the body (#57)
            var hb = rdc.rigBlob.Value.humanData.IsValid ? rdc.rigBlob.Value.humanData.Value.humanBoneToSkeletonBoneIndices.ToArray() : System.Array.Empty<int>();
            int Bone(HumanBodyBones b) => (int)b < hb.Length ? hb[(int)b] : -1;
            using var s = AnimationStream.Create(rad, rdc);
            var g = gun.ValueRO;
            float3 aim = GunDefs.Dir(g.AimYaw, g.AimPitch);
            bool shown = pa.Active != 0 && pa.UpperW > 0.5f;
            if (shown)
            {
                // spine pitch: split over spine / chest / upper chest around the character's right axis
                var root = em.GetComponentData<LocalTransform>(ped);
                float3 right = math.rotate(root.Rotation, new float3(1, 0, 0));
                int[] spine = { Bone(HumanBodyBones.Spine), Bone(HumanBodyBones.Chest), Bone(HumanBodyBones.UpperChest) };
                int n = 0; foreach (var b in spine) if (b >= 0) n++;
                if (n > 0)
                {
                    var q = quaternion.AxisAngle(right, -math.radians(pa.Pitch) / n);
                    foreach (var b in spine)
                    {
                        if (b < 0) continue;
                        var w = s.GetWorldPose(b);
                        w.rot = math.mul(q, w.rot);
                        s.SetWorldPose(b, w);
                    }
                }
            }
            // first person: the local player's head shrinks away (the FP camera sits inside it; body, arms and gun stay)
            int head = Bone(HumanBodyBones.Head);
            if (head >= 0 && ViceCamera.View == ViewMode.First && !ViceCamera.InCar && em.HasComponent<GhostOwnerIsLocal>(gv.ValueRO.Owner))
            {
                var hl = s.GetLocalPose(head); hl.scale = 0.001f; s.SetLocalPose(head, hl);
            }
            int hand = Bone(HumanBodyBones.RightHand);
            float3 handPos = hand >= 0 ? s.GetWorldPose(hand).pos : xf.ValueRO.Position + new float3(0, 1.3f, 0);
            // aiming (or strafing to shoot): along the aim; otherwise low ready along the body's facing (the body may face away from the camera)
            float3 bodyFwd = math.rotate(em.GetComponentData<LocalTransform>(ped).Rotation, new float3(0, 0, 1));
            float3 ready = math.normalizesafe(new float3(bodyFwd.x, 0, bodyFwd.z) + new float3(0, -0.35f, 0), aim);
            var rot = quaternion.LookRotationSafe(math.normalizesafe(math.lerp(ready, aim, math.saturate(pa.AimW))), new float3(0, 1, 0));
            var gvv = gv.ValueRO;
            Place(em, gvv.Pistol, shown && pa.Slot == GunSlot.Pistol, handPos, rot, new float3(0, 0.02f, 0.02f));
            Place(em, gvv.Rifle, shown && pa.Slot == GunSlot.Rifle, handPos, rot, new float3(0, 0.03f, 0.12f));
            Place(em, gvv.Launcher, shown && pa.Slot == GunSlot.Launcher, handPos, rot, new float3(0, 0.08f, 0.15f));
            float3 muzzle = handPos + math.rotate(rot, new float3(0, 0.05f, pa.Slot == GunSlot.Pistol ? 0.25f : 0.75f));
            if (em.HasComponent<GunFx>(gv.ValueRO.Owner)) { var fx = em.GetComponentData<GunFx>(gv.ValueRO.Owner); fx.Muzzle = muzzle; fx.HasMuzzle = 1; em.SetComponentData(gv.ValueRO.Owner, fx); }
        }
    }

    static void Place(EntityManager em, Entity e, bool on, float3 hand, quaternion rot, float3 local)
    {
        if (e == Entity.Null || !em.Exists(e)) return;
        float3 p = on ? hand + math.rotate(rot, local) : new float3(0, -1000, 0);
        em.SetComponentData(e, LocalTransform.FromPositionRotation(p, rot));
    }
}
