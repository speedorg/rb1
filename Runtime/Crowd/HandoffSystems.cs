using System.Collections.Generic;
using Rukhanka;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Ragdoll hand-off: the EcsRagdollSpike rig (12 bodies) follows the Rukhanka pose, and the Rukhanka skeleton shows
// the physics pose where the rig owns the body (upper body in a flinch, all of it in a knockdown, fading out over the
// get-up clip). Bone <-> body mapping uses humanoid bone ids, so any humanoid avatar works.
// =====================================================================================

/// On the ragdoll character (capsule): the animated ped that shows it.
public struct HandoffLink : IComponentData { public Entity Ped; }

/// Animation targets for the 12 rig bodies, written every frame from the Rukhanka pose (world space).
[InternalBufferCapacity(12)]
public struct AnimBodyTarget : IBufferElementData
{
    public float3 Pos;
    public quaternion Rot;
    public quaternion Local;   // relative to the parent body (pelvis: relative to the ped root)
}

public struct HandoffDisplay : IComponentData
{
    public FixedList64Bytes<float> W;      // displayed physics weight per body (eased)
    public RigidTransform Root;            // ped root used while getting up
    public byte RootAligned;               // get-up clip aligned to the ragdoll this get-up
    public byte TargetsValid;
    public float3 GetUpAlignErr;           // x = hips distance, y = head-direction angle (deg) at get-up start
    public float3 HipsRig0, HeadRig0;      // this character's get-up clip hips / head (rig space) on its first frame; y 0 = not sampled
}

public static partial class HandoffTuning
{
    [AutoStaticsCleanup]
    public static float WeightRate = 8f;      // 1/s, easing of displayed physics weight (0.125 s full swing)
    [AutoStaticsCleanup]
    public static float GetUpBlend = 0.6f;    // s, frozen ragdoll snapshot -> get-up clip on screen
}

/// Rig mapping cache per Rukhanka rig blob.
public partial class HandoffMap
{
    public int[] Bone = new int[RigDef.BodyCount];
    public quaternion[] Offset = new quaternion[RigDef.BodyCount];   // body rot = bone rot * offset
    public int Neck = -1;

    [AutoStaticsCleanup]
    static readonly Dictionary<Unity.Entities.Hash128, HandoffMap> s_Cache = new();

    // RigDef body -> (humanoid bone, child bone for direction, body long axis in bind)
    [NoAutoStaticsCleanup]
    static readonly (HumanBodyBones bone, HumanBodyBones child, float3 axis)[] s_Def =
    {
        (HumanBodyBones.Hips, HumanBodyBones.Spine, new float3(0, 1, 0)),
        (HumanBodyBones.Spine, HumanBodyBones.Chest, new float3(0, 1, 0)),
        (HumanBodyBones.Chest, HumanBodyBones.Neck, new float3(0, 1, 0)),
        (HumanBodyBones.Head, HumanBodyBones.LastBone, new float3(0, 1, 0)),
        (HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, new float3(0, -1, 0)),
        (HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand, new float3(0, -1, 0)),
        (HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, new float3(0, -1, 0)),
        (HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand, new float3(0, -1, 0)),
        (HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, new float3(0, -1, 0)),
        (HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot, new float3(0, -1, 0)),
        (HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, new float3(0, -1, 0)),
        (HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot, new float3(0, -1, 0)),
    };

    /// False when the rig lacks a humanoid bone the 12 bodies need (no humanoid avatar at bake, or a mapping that points
    /// past the rig's bones): such a rig gets no handoff, and Get warns once for it instead of throwing every frame (#57).
    public bool Valid = true;

    public static HandoffMap Get(BlobAssetReference<RigDefinitionBlob> rig)
    {
        var h = rig.Value.hash;
        if (s_Cache.TryGetValue(h, out var m)) return m;
        m = new HandoffMap();
        ref var rb = ref rig.Value;
        int n = rb.bones.Length;
        var hb = rb.humanData.IsValid ? rb.humanData.Value.humanBoneToSkeletonBoneIndices.ToArray() : System.Array.Empty<int>();
        int Idx(HumanBodyBones b)
        {
            int i = (int)b < hb.Length ? hb[(int)b] : -1;
            return i >= 0 && i < n ? i : -1;
        }
        // reference pose in rig space
        var world = new BoneTransform[n];
        for (int i = 0; i < n; i++)
        {
            var local = rb.bones[i].refPose;
            int p = rb.bones[i].parentBoneIndex;
            world[i] = p >= 0 && p < i ? BoneTransform.Multiply(world[p], local) : local;
        }
        m.Neck = Idx(HumanBodyBones.Neck);
        string missing = null;
        for (int i = 0; i < RigDef.BodyCount; i++)
        {
            var d = s_Def[i];
            int b = Idx(d.bone);
            if (i == RigDef.Chest && b < 0) b = Idx(HumanBodyBones.Spine);
            m.Bone[i] = b;
            m.Offset[i] = quaternion.identity;
            if (b < 0) { missing = missing == null ? d.bone.ToString() : missing + ", " + d.bone; continue; }
            int from = b, to;
            if (d.child == HumanBodyBones.LastBone)
            {
                // head: along neck -> head
                int par = rb.bones[b].parentBoneIndex;
                from = m.Neck >= 0 ? m.Neck : par >= 0 && par < n ? par : -1;
                to = b;
            }
            else
            {
                to = Idx(d.child);
                if (i == RigDef.Chest && to < 0) to = Idx(HumanBodyBones.Head);
            }
            float3 dir = from >= 0 && to >= 0 ? (float3)(world[to].pos - world[from].pos) : float3.zero;
            if (math.lengthsq(dir) < 1e-12f) dir = math.rotate(world[b].rot, d.axis);   // no direction bone: keep the bind axis
            var align = FromTo(d.axis, math.normalize(dir));
            m.Offset[i] = math.mul(math.inverse(world[b].rot), align);
        }
        if (missing != null)
        {
            m.Valid = false;
            Debug.LogWarning($"[Handoff] rig {h} ({n} bones, humanoid data {(rb.humanData.IsValid ? hb.Length + " entries" : "missing")}) cannot map {missing}: no ragdoll handoff for it");
        }
        s_Cache[h] = m;
        return m;
    }

    public static quaternion FromTo(float3 a, float3 b)
    {
        float d = math.dot(a, b);
        if (d > 0.99999f) return quaternion.identity;
        if (d < -0.99999f) return quaternion.AxisAngle(math.abs(a.x) < 0.9f ? new float3(1, 0, 0) : new float3(0, 0, 1), math.PI);
        return math.normalize(new quaternion(new float4(math.cross(a, b), 1 + d)));
    }
}

/// Reads the animated pose (targets for the rig) and writes the physics pose back into the skeleton.
[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(RukhankaAnimationInjectionSystemGroup))]
public partial class HandoffInjectSystem : SystemBase
{
    EntityQuery m_Q;
    [AutoStaticsCleanup]
    public static float3[] DispPos = new float3[RigDef.BodyCount];   // last character's displayed bone positions (course)
    [AutoStaticsCleanup]
    public static float3[] AnimPos = new float3[RigDef.BodyCount];   // its pure animation bone positions

    protected override void OnCreate()
    {
        m_Q = GetEntityQuery(ComponentType.ReadOnly<HandoffLink>(), ComponentType.ReadWrite<RagdollCharacter>(), ComponentType.ReadOnly<LocalTransform>());
        RequireForUpdate(m_Q);
        RequireForUpdate<RigDefBlob>();
    }

    [AutoStaticsCleanup]
    static readonly System.Collections.Generic.Dictionary<Entity, LocalTransform[]> GetUpSnap = new();

    class SignState { public float4[] prev = new float4[RigDef.BodyCount], snap = new float4[RigDef.BodyCount]; public bool[] first = Enumerable(); static bool[] Enumerable() { var f = new bool[RigDef.BodyCount]; for (int i = 0; i < f.Length; i++) f[i] = true; return f; } }
    [AutoStaticsCleanup]
    static readonly System.Collections.Generic.Dictionary<Entity, SignState> GetUpSign = new();

    static quaternion SlerpNoFlip(quaternion a, quaternion b, float t)
    {
        float d = math.clamp(math.dot(a.value, b.value), -1f, 1f);
        if (math.abs(d) > 0.9995f) return math.normalize(new quaternion(math.lerp(a.value, b.value, t)));
        float th = math.acos(d), sn = math.sin(th);
        return new quaternion((math.sin((1 - t) * th) * a.value + math.sin(t * th) * b.value) / sn);
    }

    public static quaternion HingeOnly(quaternion q, float3 axis, float2 rangeDeg)
    {
        float3 v = q.value.xyz;
        float w = q.value.w;
        float a = 2f * math.atan2(math.dot(v, axis), w);          // signed angle about the axis
        a = math.atan2(math.sin(a), math.cos(a));
        a = math.clamp(a, math.radians(rangeDeg.x), math.radians(rangeDeg.y));
        return quaternion.AxisAngle(axis, a);
    }

    /// Swing-twist split about the joint axis; swing clamped to the cone, twist to its range (rig limits, degrees).
    public static quaternion ConeClamp(quaternion q, float3 axis, float coneDeg, float2 twistDeg)
    {
        q = math.normalizesafe(q);
        float3 p = math.dot(q.value.xyz, axis) * axis;
        var twist = math.normalizesafe(new quaternion(new float4(p, q.value.w)), quaternion.identity);
        var swing = math.mul(q, math.inverse(twist));
        float ta = 2f * math.atan2(math.dot(twist.value.xyz, axis), twist.value.w);
        ta = math.atan2(math.sin(ta), math.cos(ta));
        ta = math.clamp(ta, math.radians(twistDeg.x), math.radians(twistDeg.y));
        float sa = 2f * math.acos(math.clamp(math.abs(swing.value.w), 0f, 1f));
        float maxS = math.radians(coneDeg);
        if (sa > maxS && sa > 1e-5f)
        {
            float3 sAxis = math.normalizesafe(swing.value.xyz * math.sign(swing.value.w == 0 ? 1f : swing.value.w));
            swing = quaternion.AxisAngle(sAxis, maxS);
        }
        return math.mul(swing, quaternion.AxisAngle(axis, ta));
    }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        em.CompleteAllTrackedJobs();
        if (!SystemAPI.TryGetSingleton<RuntimeAnimationData>(out var rad)) return;
        ref var defs = ref SystemAPI.GetSingleton<RigDefBlob>().Value.Value.Bodies;
        float dt = SystemAPI.Time.DeltaTime;
        var tun = SystemAPI.GetSingleton<RagdollTuning>();
        using var chars = m_Q.ToEntityArray(Allocator.Temp);
        foreach (var ch in chars)
        {
            var ped = em.GetComponentData<HandoffLink>(ch).Ped;
            if (!em.Exists(ped)) continue;
            var rdc = em.GetComponentData<RigDefinitionComponent>(ped);
            // GPU-animated (LOD mid/far) or culled (off-screen) peds have no fresh CPU pose: the rig falls back to its own pose
            if (!rdc.HasFramePose
                || em.HasComponent<GPUAnimationEngineTag>(ped) && em.IsComponentEnabled<GPUAnimationEngineTag>(ped)
                || em.HasComponent<CullAnimationsTag>(ped) && em.IsComponentEnabled<CullAnimationsTag>(ped))
            {
                if (em.HasComponent<HandoffDisplay>(ch)) { var hd = em.GetComponentData<HandoffDisplay>(ch); if (hd.TargetsValid != 0) { hd.TargetsValid = 0; em.SetComponentData(ch, hd); } }
                continue;
            }
            var map = HandoffMap.Get(rdc.rigBlob);
            if (!map.Valid)   // rig it cannot map: no handoff (warned once in Get), the rig keeps its own pose
            {
                if (em.HasComponent<HandoffDisplay>(ch)) { var hd = em.GetComponentData<HandoffDisplay>(ch); if (hd.TargetsValid != 0) { hd.TargetsValid = 0; em.SetComponentData(ch, hd); } }
                continue;
            }
            var rc = em.GetComponentData<RagdollCharacter>(ch);
            var disp = em.GetComponentData<HandoffDisplay>(ch);
            var root = em.GetComponentData<LocalTransform>(ped);
            using var s = AnimationStream.Create(rad, rdc);

            // ---- animated pose -> rig targets
            var animRot = new FixedList512Bytes<quaternion>();
            var boneRot = new FixedList512Bytes<quaternion>();
            for (int i = 0; i < RigDef.BodyCount; i++)
            {
                // Rukhanka's stream "world" pose is world space (bone 0 = the entity's transform), not rig space
                var bw = s.GetWorldPose(map.Bone[i]);
                var wr = bw.rot;
                boneRot.Add(wr);
                animRot.Add(math.mul(wr, map.Offset[i]));
                AnimPos[i] = bw.pos;
            }
            if (rc.State == RagdollState.GetUp && disp.RootAligned == 0 && em.HasComponent<PedAnim>(ped))
            {
                var pa = em.GetComponentData<PedAnim>(ped);
                if ((pa.ClipA == PedClip.GetUpSupine || pa.ClipA == PedClip.GetUpProne) && pa.Speed == 0)
                {
                    var invR = math.inverse(root.Rotation);
                    disp.HipsRig0 = math.rotate(invR, s.GetWorldPose(map.Bone[RigDef.Pelvis]).pos - root.Position);
                    disp.HeadRig0 = math.rotate(invR, s.GetWorldPose(map.Bone[RigDef.Head]).pos - root.Position);
                }
            }
            var pose = new Pose { RootPos = math.rotate(math.inverse(root.Rotation), AnimPos[RigDef.Pelvis] - root.Position) };
            pose.Local.Add(math.mul(math.inverse(root.Rotation), animRot[0]));
            for (int i = 1; i < RigDef.BodyCount; i++)
            {
                var l = math.mul(math.inverse(animRot[defs[i].Parent]), animRot[i]);
                // hinge joints (elbows, knees) can only reach rotations about their axis: keep that part, clamped to the limit,
                // or the muscle fights the joint and the forearm/shin jitters (and pops at get-up)
                if (defs[i].Joint == RigDef.JointType.Hinge) l = HingeOnly(l, defs[i].Axis, defs[i].Twist);
                else if (defs[i].Joint == RigDef.JointType.Cone) l = ConeClamp(l, defs[i].Axis, defs[i].Cone, defs[i].Twist);
                pose.Local.Add(l);
            }
            var tp = new FixedList512Bytes<float3>(); var tr = new FixedList512Bytes<quaternion>();
            ProceduralPose.FK(pose, root.Position, root.Rotation, ref defs, ref tp, ref tr);
            var tb = em.GetBuffer<AnimBodyTarget>(ch);
            tb.Clear();
            for (int i = 0; i < RigDef.BodyCount; i++) tb.Add(new AnimBodyTarget { Pos = tp[i], Rot = tr[i], Local = pose.Local[i] });
            // a get-up clip drives the rig only once it is aligned to the lying ragdoll (before that: procedural pose, pins ~0)
            disp.TargetsValid = (byte)(rc.State == RagdollState.GetUp && disp.RootAligned == 0 ? 0 : 1);

            // ---- displayed physics weight per body
            var pins = rc.Rig != Entity.Null ? em.GetBuffer<RigBody>(rc.Rig) : default;
            while (disp.W.Length < RigDef.BodyCount) disp.W.Add(0f);
            for (int i = 0; i < RigDef.BodyCount; i++)
            {
                float target = 0f;
                if (rc.Rig != Entity.Null)
                {
                    switch (rc.State)
                    {
                        case RagdollState.Puppet: case RagdollState.Stagger: target = 1f; break;   // PuppetMaster: the pinned puppet is what is shown
                        case RagdollState.Partial: target = i >= RigDef.Abdomen && i <= RigDef.ForearmR ? 1f - pins[i].Pin : 0f; break;
                        case RagdollState.Ragdoll: case RagdollState.Dead: case RagdollState.Frozen: target = 1f; break;
                        case RagdollState.GetUp:
                            float k = math.saturate(rc.StateTime / HandoffTuning.GetUpBlend);
                            target = 1f - k * k * (3 - 2 * k); break;
                    }
                }
                float w = disp.W[i];
                w += math.clamp(target - w, -HandoffTuning.WeightRate * dt, HandoffTuning.WeightRate * dt);
                if (rc.Rig == Entity.Null) w = 0f; // rig parked: nothing to show
                // a fresh knockdown shows physics at once (it starts on the animated pose, so no pop)
                if (rc.State == RagdollState.Ragdoll || rc.State == RagdollState.Dead) w = 1f;
                if (rc.State == RagdollState.GetUp) w = math.min(w, target + 1e-4f);
                disp.W[i] = w;
            }

            // ---- physics pose -> skeleton (parents first: body order is parent-first)
            if (rc.State != RagdollState.GetUp) { GetUpSnap.Remove(ch); GetUpSign.Remove(ch); }
            if (rc.Rig != Entity.Null)
            {
                for (int i = 0; i < RigDef.BodyCount; i++)
                {
                    float w = disp.W[i];
                    if (w <= 0f) continue;
                    var bx = em.GetComponentData<LocalTransform>(pins[i].Body);
                    // get-up blends from a frozen snapshot of the lying ragdoll: the pins pulling the live bodies up never reach the screen
                    if (rc.State == RagdollState.GetUp)
                    {
                        if (!GetUpSnap.TryGetValue(ch, out var snap)) { snap = new LocalTransform[RigDef.BodyCount]; GetUpSnap[ch] = snap; for (int j = 0; j < RigDef.BodyCount; j++) snap[j] = em.GetComponentData<LocalTransform>(pins[j].Body); }
                        bx = snap[i];
                        if (!GetUpSign.ContainsKey(ch)) GetUpSign[ch] = new SignState();
                    }
                    var physBoneRot = math.mul(bx.Rotation, math.inverse(map.Offset[i]));
                    var cur = s.GetWorldPose(map.Bone[i]);
                    var physLocal = physBoneRot; // world, like the stream's pose
                    quaternion rot;
                    if (rc.State == RagdollState.GetUp && GetUpSign.TryGetValue(ch, out var sg))
                    {
                        // no shortest-path flip mid-blend: keep both ends on the hemisphere they had last frame
                        var a = cur.rot.value; if (math.dot(a, sg.prev[i]) < 0) a = -a; sg.prev[i] = a;
                        var b = physLocal.value; if (math.dot(b, sg.snap[i]) < 0) b = -b; sg.snap[i] = b;
                        if (sg.first[i]) { if (math.dot(a, b) < 0) { b = -b; sg.snap[i] = b; } sg.first[i] = false; }
                        rot = SlerpNoFlip(new quaternion(a), new quaternion(b), w);
                    }
                    else rot = math.slerp(cur.rot, physLocal, w);
                    if (i == RigDef.Pelvis)
                    {
                        var physPos = bx.Position;
                        s.SetWorldPose(map.Bone[i], new BoneTransform { pos = math.lerp(cur.pos, physPos, w), rot = rot, scale = cur.scale });
                    }
                    else s.SetWorldRotation(map.Bone[i], rot);
                }
            }
            for (int i = 0; i < RigDef.BodyCount; i++)
                DispPos[i] = s.GetWorldPose(map.Bone[i]).pos;
            em.SetComponentData(ch, disp);
        }
    }
}
