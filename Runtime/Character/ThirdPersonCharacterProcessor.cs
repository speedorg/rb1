using System;
using Unity.Entities;
using Unity.CharacterController;
using Unity.Mathematics;
using Unity.Physics;
using UnityEngine;

public struct ThirdPersonCharacterUpdateContext
{
    public uint Tick;                       // the predicted server tick (actions start / end on ticks)
    public bool TraceOn;                    // ability trace: the server, or a client's first prediction of this tick (no rollback duplicates)
    // Here, you may add additional global data for your character updates, such as ComponentLookups, Singletons, NativeCollections, etc...
    // The data you add here will be accessible in your character updates and all of your character "callbacks".

    public void OnSystemCreate(ref SystemState state)
    {
    }

    public void OnSystemUpdate(ref SystemState state)
    {
        Tick = 0;
        var q = state.GetEntityQuery(ComponentType.ReadOnly<Unity.Netcode.NetcodeTime.NetworkTime>());   // cached by the state; no query in the job struct
        TraceOn = false;
        if (q.CalculateEntityCount() == 1) { var nt = q.GetSingleton<Unity.Netcode.NetcodeTime.NetworkTime>(); if (nt.ServerTick.IsValid) Tick = nt.ServerTick.TickIndexForValidTick; TraceOn = nt.IsFirstTimeFullyPredictingTick || (state.WorldUnmanaged.Flags & WorldFlags.GameServer) == WorldFlags.GameServer; }
    }
}

public struct ThirdPersonCharacterProcessor : IKinematicCharacterProcessor<ThirdPersonCharacterUpdateContext>
{
    public KinematicCharacterDataAccess CharacterDataAccess;
    public RefRW<ThirdPersonCharacterComponent> CharacterComponent;
    public RefRW<ThirdPersonCharacterControl> CharacterControl;
    // ability trace (ledger 11): set by the job for characters that carry the ring (players)
    public DynamicBuffer<AbilityTrace> Trace;
    public RefRW<AbilityTraceHead> TraceHead;
    public bool HasTrace;
    bool m_Tracing, m_JumpReq, m_CoverReq;
    ushort m_Line;
    uint m_Tick;

    /// The source line that ended (or refused) something this tick, for the trace.
    void Mark([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => m_Line = (ushort)(1000 + line);

    void Log(byte kind, byte id, ushort why)
    {
        if (!m_Tracing) return;
        ref readonly var c = ref CharacterControl.ValueRO;
        TraceKind.Write(Trace, ref TraceHead.ValueRW, m_Tick, kind, id, why, c.Mode, c.Act);
    }

    /// A probe refused a requested start: logged only when the input asked for it this tick (auto-probes stay quiet).
    void Refuse(byte ab, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        bool asked = ab == Ab.Cover ? m_CoverReq : m_JumpReq;
        if (asked) Log(TraceKind.Refused, ab, (ushort)(1000 + line));
    }

    /// GAS-style gate: the ability's BlockedBy mask against the owned state now (and the archetype's granted set).
    bool Allowed(byte ab, uint tick, bool grounded)
    {
        ref readonly var c = ref CharacterControl.ValueRO;
        int why = AbilityRules.Why(ab, AbilityRules.State(c, grounded, tick, c.Act != CharAct.None), AbilityRules.Granted(CharacterComponent.ValueRO));
        if (why >= 0 && (ab == Ab.Cover ? m_CoverReq : m_JumpReq && ab != Ab.Swim && ab != Ab.Para && ab != Ab.Ladder && ab != Ab.DropHang)) Log(TraceKind.Refused, ab, (ushort)why);
        return why < 0;
    }

    public void PhysicsUpdate(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext)
    {
        m_Tracing = HasTrace && context.TraceOn && context.Tick != 0;
        m_Tick = context.Tick; m_Line = 0;
        m_JumpReq = CharacterControl.ValueRO.Jump; m_CoverReq = CharacterControl.ValueRO.CoverPress;
        if (m_JumpReq) Log(TraceKind.Request, Ab.Jump, 0);
        if (m_CoverReq) Log(TraceKind.Request, Ab.Cover, 0);
        PhysicsUpdateCore(ref context, ref baseContext);
        if (m_Tracing) TraceKind.Diff(Trace, ref TraceHead.ValueRW, CharacterControl.ValueRO, context.Tick, m_Line);
    }

    void PhysicsUpdateCore(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext)
    {
        ref ThirdPersonCharacterComponent characterComponent = ref CharacterComponent.ValueRW;
        ref KinematicCharacterBody characterBody = ref CharacterDataAccess.CharacterBody.ValueRW;
        ref float3 characterPosition = ref CharacterDataAccess.LocalTransform.ValueRW.Position;
        if (CharacterControl.ValueRO.Seated != 0 || CharacterControl.ValueRO.Frozen != 0) { characterBody.RelativeVelocity = 0; return; }
        CoverInput(ref context, ref baseContext, ref characterBody);
        {   // starts, one family per tick in priority order (BSCharacterECS ModeArbitration); gates are BlockedBy masks
            uint tick = context.Tick; bool gnd = characterBody.IsGrounded;
            if (CharacterControl.ValueRO.Jump && Allowed(Ab.Zip, tick, gnd))
            {
                TryZip(ref context);
                if (CharacterControl.ValueRO.Zip == 0 && Allowed(Ab.Climb, tick, gnd)) TryClimb(ref context, ref baseContext, ref characterBody);
            }
            if (Allowed(Ab.Ladder, tick, gnd)) TryLadder(ref context, ref baseContext);   // walk into it (Sol slice-10: not while sprinting or crouched)
            if (CharacterControl.ValueRO.Ladder == 0)
            {
                if (Allowed(Ab.Grab, tick, gnd)) TryGrab(ref context, ref baseContext, ref characterBody);
                else if (Allowed(Ab.DropHang, tick, gnd)) TryDropToHang(ref context, ref baseContext);
            }
        }
        if (Allowed(Ab.Para, context.Tick, characterBody.IsGrounded) || CharacterControl.ValueRO.Para != 0) ParaState(ref baseContext, ref characterBody);
        if (AbilityRules.Granted(CharacterComponent.ValueRO) == ~0ul && context.Tick != 0) SwimState(ref context, ref baseContext, ref characterBody);
        if (CharacterControl.ValueRO.Jump && Allowed(Ab.Vault, context.Tick, characterBody.IsGrounded))
            TryVault(ref context, ref baseContext);
        ResolveStance(ref baseContext);
        if (CharacterControl.ValueRO.Push != 0 && (CharacterControl.ValueRO.Knocked != 0 || CharacterControl.ValueRO.LetGo || context.Tick == 0))
            CharacterControl.ValueRW.Push = 0;   // let go before the scripted branch: a knockdown keeps its launch (Sol slice-19)
        byte act = CharacterControl.ValueRO.Act;
        byte path = act != CharAct.None ? AbilityDefs.Act(act).Path : ActPath.None;
        byte mode = CharacterControl.ValueRO.Mode;
        if (path != ActPath.None || mode == CharMode.Hang || mode == CharMode.Surface || mode == CharMode.Zip || mode == CharMode.Push)
        {   // scripted paths: no KCC this tick, so drop what it would have consumed (shoves, platform parent)
            CharacterDataAccess.DeferredImpulsesBuffer.Clear();
            characterBody.ParentEntity = Entity.Null;
            if (path == ActPath.Typed) CarMove(ref context, ref baseContext, ref characterBody, ref characterPosition);
            else if (path != ActPath.None) ActMove(ref context, ref baseContext, ref characterBody, ref characterPosition);
            else if (mode == CharMode.Surface) SurfaceMove(ref context, ref baseContext, ref characterBody, ref characterPosition);
            else if (mode == CharMode.Hang) HangMove(ref context, ref baseContext, ref characterBody, ref characterPosition);
            else if (mode == CharMode.Zip) ZipMove(ref context, ref baseContext, ref characterBody, ref characterPosition);
            else if (mode == CharMode.Push) PushMove(ref context, ref baseContext, ref characterBody, ref characterPosition);
            return;
        }

        // First phase of default character update
        KinematicCharacterUtilities.Update_Initialize(
            in this,
            ref context,
            ref baseContext,
            ref characterBody,
            CharacterDataAccess.CharacterHitsBuffer,
            CharacterDataAccess.DeferredImpulsesBuffer,
            CharacterDataAccess.VelocityProjectionHits,
            baseContext.Time.DeltaTime);

        KinematicCharacterUtilities.Update_ParentMovement(
            in this,
            ref context,
            ref baseContext,
            CharacterDataAccess.CharacterEntity,
            ref characterBody,
            CharacterDataAccess.CharacterProperties.ValueRO,
            CharacterDataAccess.PhysicsCollider.ValueRO,
            CharacterDataAccess.LocalTransform.ValueRO,
            ref characterPosition,
            characterBody.WasGroundedBeforeCharacterUpdate);

        KinematicCharacterUtilities.Update_Grounding(
            in this,
            ref context,
            ref baseContext,
            ref characterBody,
            CharacterDataAccess.CharacterEntity,
            CharacterDataAccess.CharacterProperties.ValueRO,
            CharacterDataAccess.PhysicsCollider.ValueRO,
            CharacterDataAccess.LocalTransform.ValueRO,
            CharacterDataAccess.VelocityProjectionHits,
            CharacterDataAccess.CharacterHitsBuffer,
            ref characterPosition);

        Landing(ref context, ref characterBody);

        // Update desired character velocity after grounding was detected, but before doing additional processing that depends on velocity
        HandleVelocityControl(ref context, ref baseContext);

        // Second phase of default character update
        KinematicCharacterUtilities.Update_PreventGroundingFromFutureSlopeChange(
            in this,
            ref context,
            ref baseContext,
            CharacterDataAccess.CharacterEntity,
            ref characterBody,
            CharacterDataAccess.CharacterProperties.ValueRO,
            CharacterDataAccess.PhysicsCollider.ValueRO,
            in characterComponent.StepAndSlopeHandling);

        KinematicCharacterUtilities.Update_GroundPushing(
            in this,
            ref context,
            ref baseContext,
            ref characterBody,
            CharacterDataAccess.CharacterProperties.ValueRO,
            CharacterDataAccess.LocalTransform.ValueRO,
            CharacterDataAccess.DeferredImpulsesBuffer,
            characterComponent.Gravity);

        KinematicCharacterUtilities.Update_MovementAndDecollisions(
            in this,
            ref context,
            ref baseContext,
            CharacterDataAccess.CharacterEntity,
            ref characterBody,
            CharacterDataAccess.CharacterProperties.ValueRO,
            CharacterDataAccess.PhysicsCollider.ValueRO,
            CharacterDataAccess.LocalTransform.ValueRO,
            CharacterDataAccess.VelocityProjectionHits,
            CharacterDataAccess.CharacterHitsBuffer,
            CharacterDataAccess.DeferredImpulsesBuffer,
            ref characterPosition);

        KinematicCharacterUtilities.Update_MovingPlatformDetection(
            ref baseContext,
            ref characterBody);

        KinematicCharacterUtilities.Update_ParentMomentum(
            ref baseContext,
            ref characterBody,
            CharacterDataAccess.LocalTransform.ValueRO.Position);

        KinematicCharacterUtilities.Update_ProcessStatefulCharacterHits(
            CharacterDataAccess.CharacterHitsBuffer,
            CharacterDataAccess.StatefulHitsBuffer);
    }

    /// Landing (slice 2, GTA SA land types + BSCharacter main thresholds): a long fall ends in a roll when moving, a hard
    /// landing when not; otherwise the ground move keeps the momentum (SA JUMP_LAND). Actions end on their tick count.
    void Landing(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterBody body)
    {
        ref var c = ref CharacterControl.ValueRW;
        uint tick = context.Tick;
        if (c.Act != CharAct.None && (c.Knocked != 0 || (tick != 0 && CharAct.Ticks(c.Act) > 0 && tick - c.ActTick >= CharAct.Ticks(c.Act)))) c.Act = CharAct.None; Mark();
        if (!body.IsGrounded) { c.PeakFall = math.max(c.PeakFall, -body.RelativeVelocity.y); return; }
        if (c.Act == CharAct.Bail && tick != 0)
        {   // bail-out touchdown: always the roll, along the way we were thrown (GTA V dive-out)
            float3 v = body.RelativeVelocity; v.y = 0;
            c.Act = CharAct.LandRoll; c.ActTick = tick; c.ActDir = math.normalizesafe(v, math.forward(CharacterDataAccess.LocalTransform.ValueRO.Rotation));
            c.PeakFall = 0;
            return;
        }
        if (c.PeakFall > 0 && c.Act == CharAct.None && c.Knocked == 0 && c.Forced == 0 && tick != 0)   // first grounded tick after air (KCC grounds inside the move, so WasGrounded is already set)
        {
            bool moving = math.lengthsq(c.MoveVector) > 0.01f;
            if (c.PeakFall >= CharAct.LandRollSpeed && moving) { c.Act = CharAct.LandRoll; c.ActTick = tick; c.ActDir = math.normalizesafe(new float3(c.MoveVector.x, 0, c.MoveVector.z)); }
            else if (c.PeakFall >= CharAct.HardLandSpeed) { c.Act = CharAct.HardLand; c.ActTick = tick; c.ActDir = 0; }
            else if (c.PeakFall >= CharAct.SoftLandSpeed) body.RelativeVelocity *= CharAct.SoftLandKeep;   // UCC Land / SA JUMP_LAND: a real drop costs some run speed
        }
        c.PeakFall = 0;
    }

    /// Vault (slice 3; probes after UCC Vault + GTA V's jump-to-vault): jump in front of a static obstacle 0.45..1.3 m high
    /// and at most 0.9 m deep with room above it. The start, height and travel are ghosted, so the arc replays the same.
    void TryVault(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext)
    {
        ref var c = ref CharacterControl.ValueRW;
        var xf = CharacterDataAccess.LocalTransform.ValueRO;
        float3 p = xf.Position, up = new float3(0, 1, 0);
        float3 dir = c.Cover == 1 ? -c.CoverN : math.lengthsq(c.MoveVector) > 0.01f ? c.MoveVector : math.forward(xf.Rotation);
        dir.y = 0; dir = math.normalizesafe(dir);
        if (math.lengthsq(dir) < 0.5f) { Refuse(Ab.Vault); return; }
        ref var world = ref baseContext.PhysicsWorld;
        if (!StaticRay(ref world, p + up * 0.35f, dir * CharAct.VaultReach, out var face) || math.dot(face.SurfaceNormal, -dir) < 0.5f) { Refuse(Ab.Vault); return; }
        float d = math.dot(face.Position - p, dir);
        float3 top0 = face.Position + dir * 0.15f;
        if (!StaticRay(ref world, new float3(top0.x, p.y + CharAct.VaultMaxH + 0.3f, top0.z), -up * (CharAct.VaultMaxH + 0.3f), out var top)) { Refuse(Ab.Vault); return; }
        float h = top.Position.y - p.y;
        if (h < CharAct.VaultMinH || h > CharAct.VaultMaxH) { Refuse(Ab.Vault); return; }
        float depth = -1;
        for (float k = 0.3f; k <= CharAct.VaultMaxDepth + 0.01f; k += 0.3f)
        {
            float3 q = face.Position + dir * k; q.y = top.Position.y + 0.3f;
            if (!StaticRay(ref world, q, -up * 0.55f, out _)) { depth = k; break; }   // past the far edge (nothing within 0.25 m below the top)
        }
        if (depth < 0) { Refuse(Ab.Vault); return; }                                                           // too deep: a climb, not a vault
        float len = d + depth + 0.45f;
        if (StaticRay(ref world, p + up * (h + 0.3f), dir * len, out _) || StaticRay(ref world, p + up * (h + 0.9f), dir * len, out _)) { Refuse(Ab.Vault); return; }   // no room over it
        // the crouched capsule along the arc (up, then across) must touch nothing: cars, people, ceilings (Sol slice-3)
        var crouch = CharacterComponent.ValueRO.SweepCrouch;
        float3 apex = p + up * (h + 0.1f);
        if (crouch.IsCreated && (CapsuleBlocked(ref world, crouch, xf.Rotation, p + up * 0.05f, apex) || CapsuleBlocked(ref world, crouch, xf.Rotation, apex, apex + dir * len))) { Refuse(Ab.Vault); return; }
        c.Cover = 0; Mark();
        c.Act = CharAct.Vault; c.ActTick = context.Tick; c.ActDir = dir; c.ActPos = p; c.ActH = h; c.ActLen = len; c.Jump = false;
    }

    bool CapsuleBlocked(ref PhysicsWorld world, BlobAssetReference<Unity.Physics.Collider> col, quaternion rot, float3 from, float3 to, bool staticOnly = false)
    {
        var hits = new Unity.Collections.NativeList<ColliderCastHit>(8, Unity.Collections.Allocator.Temp);
        world.CastCollider(new ColliderCastInput(col, from, to, rot), ref hits);
        var self = CharacterDataAccess.CharacterEntity;
        foreach (var hit in hits) if (hit.Entity != self && PhysicsUtilities.IsCollidable(hit.Material) && (!staticOnly || hit.RigidBodyIndex >= world.NumDynamicBodies)) return true;   // triggers / volumes do not block
        return false;
    }

    static bool StaticRay(ref PhysicsWorld world, float3 from, float3 delta, out Unity.Physics.RaycastHit closest)
    {
        closest = default;
        var hits = new Unity.Collections.NativeList<Unity.Physics.RaycastHit>(8, Unity.Collections.Allocator.Temp);
        world.CastRay(new RaycastInput { Start = from, End = from + delta, Filter = CollisionFilter.Default }, ref hits);
        float best = 2f;
        foreach (var hit in hits)
            if (hit.RigidBodyIndex >= world.NumDynamicBodies && hit.Fraction > 1e-4f && hit.Fraction < best && PhysicsUtilities.IsCollidable(hit.Material)) { best = hit.Fraction; closest = hit; }   // static world only; not volumes we start inside, not triggers
        return best <= 1f;
    }


    /// Cover (slice 6; GTA V cover search, Invector Shooter Cover clips): Q with a gun probes along the stick (else the
    /// aim) for a static wall within 2.5 m at hip height, then slides in (16 ticks) and sticks: move slides along it,
    /// edges stop you, aiming pops up over low cover or steps out at a high cover's edge, jump vaults low cover, Q /
    /// sprint / walking away leaves it. Only the wall normal and the type are ghosted; the rest is probed each tick.
    void CoverInput(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body)
    {
        ref var c = ref CharacterControl.ValueRW;
        if (c.Cover != 0)
        {
            bool away = math.dot(c.MoveVector, c.CoverN) > 0.7f;
            if (c.CoverPress || c.Knocked != 0 || c.Sprint || away || !body.IsGrounded || !WallAt(ref baseContext, 0f, c.Cover == 2 ? CharAct.CoverHighRow : CharAct.CoverLowRow, 1.2f, out _)
                && !WallAt(ref baseContext, -CoverSideSign() * 0.5f, CharAct.CoverLowRow, 1.2f, out _))
                c.Cover = 0; Mark();
            c.CoverPress = false;
            return;
        }
        if (!c.CoverPress || c.Act != CharAct.None || !body.IsGrounded || context.Tick == 0) return;
        c.CoverPress = false;
        var xf = CharacterDataAccess.LocalTransform.ValueRO;
        float3 dir = math.lengthsq(c.MoveVector) > 0.01f ? c.MoveVector : new float3(math.sin(c.FaceYaw), 0, math.cos(c.FaceYaw));
        dir.y = 0; dir = math.normalizesafe(dir);
        ref var world = ref baseContext.PhysicsWorld;
        float3 up = new float3(0, 1, 0);
        if (!StaticRay(ref world, xf.Position + up * CharAct.CoverLowRow, dir * CharAct.CoverReach, out var hit) || math.abs(hit.SurfaceNormal.y) > 0.3f) { Refuse(Ab.Cover); return; }
        float3 n = hit.SurfaceNormal; n.y = 0; n = math.normalize(n);
        if (math.dot(n, -dir) < 0.3f) { Refuse(Ab.Cover); return; }
        // tall enough to hide a crouched body (>= 0.8 m)?
        float3 top0 = hit.Position - n * 0.1f;
        if (StaticRay(ref world, new float3(top0.x, xf.Position.y + 2.2f, top0.z), -up * 2.2f, out var top) && top.Position.y - xf.Position.y < 0.8f) { Refuse(Ab.Cover); return; }
        bool high = StaticRay(ref world, xf.Position + up * CharAct.CoverHighRow, dir * (CharAct.CoverReach + 0.3f), out _);
        float3 at = hit.Position + n * CharAct.CoverGap; at.y = xf.Position.y;
        var slideCol = CharacterComponent.ValueRO.SweepCrouch;   // the slide in must not cross anything (Sol slice-6)
        if (slideCol.IsCreated && CapsuleBlocked(ref world, slideCol, xf.Rotation, xf.Position + up * 0.05f, at + up * 0.05f)) { Refuse(Ab.Cover); return; }
        c.Act = CharAct.CoverIn; c.ActTick = context.Tick; c.ActPos = at; c.ActDir = n; c.ActLen = high ? 2 : 1;
        c.CoverN = n; c.WantCrouch = 0;
        float3 right = new float3(-n.z, 0, n.x);   // the right hand when facing the wall
        c.CoverSide = (byte)(math.dot(c.MoveVector, right) < -0.1f ? 1 : 0);
    }

    float CoverSideSign() => CharacterControl.ValueRO.CoverSide == 0 ? 1f : -1f;

    /// A wall behind the cover line at this lateral offset (along the facing-the-wall right) and row height.
    bool WallAt(ref KinematicCharacterUpdateContext baseContext, float lateral, float row, float reach, out float dist)
    {
        ref readonly var c = ref CharacterControl.ValueRO;
        float3 n = c.CoverN, right = new float3(-n.z, 0, n.x);
        float3 from = CharacterDataAccess.LocalTransform.ValueRO.Position + new float3(0, row, 0) + right * lateral;
        bool ok = StaticRay(ref baseContext.PhysicsWorld, from, -n * reach, out var h);
        dist = ok ? h.Fraction * reach : reach;
        return ok;
    }


    /// Ground velocity in cover: along the wall, held at the gap, stopped at edges; high cover peeks past its edge.
    float3 CoverVelocity(ref KinematicCharacterUpdateContext baseContext)
    {
        ref var c = ref CharacterControl.ValueRW;
        float3 n = c.CoverN, right = new float3(-n.z, 0, n.x);
        float row = c.Cover == 2 ? CharAct.CoverHighRow : CharAct.CoverLowRow;
        float m = math.dot(c.MoveVector, right);
        bool here = WallAt(ref baseContext, 0f, row, 1.2f, out float d);
        if (here && !(c.Cover == 2 && c.CoverPop))
        {   // the side follows the stick only behind the wall (a peek keeps its side until it is back)
            if (m > 0.1f) c.CoverSide = 0; else if (m < -0.1f) c.CoverSide = 1;
        }
        float s = CoverSideSign();
        float3 v = 0;
        if (c.Cover == 2 && c.CoverPop)
        {   // step out past the edge on the facing side if it is close; back in when the wall is too far behind
            if (here && !WallAt(ref baseContext, s * CharAct.CoverPeek, row, 1.2f, out _)) v = right * s * CharAct.CoverSpeed;
            else if (!WallAt(ref baseContext, -s * 0.45f, row, 1.2f, out _)) v = -right * s * CharAct.CoverSpeed;
        }
        else if (!here) v = -right * s * CharAct.CoverSpeed;                                   // back behind the wall after a peek
        else if (math.abs(m) > 0.1f && WallAt(ref baseContext, math.sign(m) * 0.35f, row, 1.2f, out _)) v = right * m * CharAct.CoverSpeed;   // edges stop you
        if (here && d > CharAct.CoverGap + 0.05f) v += -n * math.min(d - CharAct.CoverGap, 0.5f) * 6f;                   // stay on the wall
        return v;
    }

    /// Ledge hang (slice 8; UCC Agility Hang + GTA V ledge grab): in the air in front of a static ledge whose top is
    /// 0.5..2.4 m above the feet (chest to raised hands), grab it. Hanging: the stick shimmies along the ledge (stops where it ends), jump pulls
    /// up when the crouched body fits on top, else transfers to a ledge beside (stick left/right) or above; jump with the
    /// stick back pushes off the wall; crouch lets go. Crouch-walking off a drop of 1.5 m+ turns and drops to hang.
    /// Ghosted: Hang, the wall normal (CoverN) and the act; the ledge itself is probed again every tick.
    void TryGrab(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body)
    {
        ref var c = ref CharacterControl.ValueRW;
        if (body.RelativeVelocity.y > 3f || c.PeakFall > 9f) { Refuse(Ab.Grab); return; }   // too fast up or down to catch it
        if (context.Tick - c.ActTick < 30) { Refuse(Ab.Grab); return; }                      // just let go / pushed off / ended an act: no regrab
        var xf = CharacterDataAccess.LocalTransform.ValueRO;
        float3 p = xf.Position, up = new float3(0, 1, 0);
        float3 dir = math.lengthsq(c.MoveVector) > 0.01f ? c.MoveVector : math.forward(xf.Rotation);
        dir.y = 0; dir = math.normalizesafe(dir);
        if (math.lengthsq(dir) < 0.5f) { Refuse(Ab.Grab); return; }
        ref var world = ref baseContext.PhysicsWorld;
        if (!StaticRay(ref world, p + up * 0.4f, dir * 0.9f, out var face) || math.abs(face.SurfaceNormal.y) > 0.3f) { Refuse(Ab.Grab); return; }
        float3 n = face.SurfaceNormal; n.y = 0; n = math.normalize(n);
        if (math.dot(n, -dir) < 0.5f) { Refuse(Ab.Grab); return; }
        if (!LedgeTop(ref world, face.Position, n, p.y + CharAct.HangMaxH + 0.2f, CharAct.HangMaxH + 0.2f - 0.4f, out float top)) { Refuse(Ab.Grab); return; }
        float h = top - p.y;
        if (h < CharAct.HangMinH || h > CharAct.HangMaxH) { Refuse(Ab.Grab); return; }
        float3 at = face.Position + n * CharAct.HangGap; at.y = top - CharAct.HangDrop;
        var col = CharacterComponent.ValueRO.SweepStand;
        if (col.IsCreated && CapsuleBlocked(ref world, col, xf.Rotation, p, at + n * 0.04f)) { Refuse(Ab.Grab); return; }
        c.Hang = 1; c.CoverN = n; c.Act = CharAct.HangIn; c.ActTick = context.Tick; c.ActPos = at; c.ActLen = 0;
        c.WantCrouch = 0; c.PeakFall = 0; c.Jump = false;
    }

    /// The ledge top over a wall face point: a ray down just behind the face from fromY, at most len, must find a flat top
    /// with nothing standing on the edge above it (the face itself must end there).
    static bool LedgeTop(ref PhysicsWorld world, float3 facePoint, float3 n, float fromY, float len, out float top)
    {
        top = 0;
        float3 o = facePoint - n * 0.12f; o.y = fromY;
        if (!StaticRay(ref world, o, new float3(0, -len, 0), out var t) || t.SurfaceNormal.y < 0.7f) return false;
        top = t.Position.y;
        float3 above = facePoint + n * 0.3f; above.y = top + 0.15f;
        return !StaticRay(ref world, above, -n * 0.5f, out _);           // the wall goes on up: not a ledge
    }

    void TryDropToHang(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext)
    {
        ref var c = ref CharacterControl.ValueRW;
        var xf = CharacterDataAccess.LocalTransform.ValueRO;
        float3 p = xf.Position, up = new float3(0, 1, 0);
        float3 dir = c.MoveVector; dir.y = 0; dir = math.normalizesafe(dir);
        ref var world = ref baseContext.PhysicsWorld;
        if (StaticRay(ref world, p + dir * 0.55f + up * 0.3f, -up * 1.8f, out _)) return;           // ground ahead within 1.5 m: no drop
        if (!StaticRay(ref world, p + dir * 0.9f - up * 0.3f, -dir * 0.9f, out var face) || math.dot(face.SurfaceNormal, dir) < 0.7f) return;
        float3 n = face.SurfaceNormal; n.y = 0; n = math.normalize(n);
        if (!LedgeTop(ref world, face.Position, n, p.y + 0.3f, 0.6f, out float top)) return;
        float3 at = face.Position + n * CharAct.HangGap; at.y = top - CharAct.HangDrop;
        var col = CharacterComponent.ValueRO.SweepStand;
        float3 outAt = new float3(at.x, p.y + 0.05f, at.z);
        if (col.IsCreated && (CapsuleBlocked(ref world, col, xf.Rotation, p + up * 0.05f, outAt) || CapsuleBlocked(ref world, col, xf.Rotation, outAt, at + n * 0.04f))) return;
        c.Hang = 1; c.CoverN = n; c.Act = CharAct.HangIn; c.ActTick = context.Tick; c.ActPos = at; c.ActLen = 1; c.WantCrouch = 0; c.PeakFall = 0;
    }


    void HangMove(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body, ref float3 pos)
    {
        ref var c = ref CharacterControl.ValueRW;
        ref var rot = ref CharacterDataAccess.LocalTransform.ValueRW.Rotation;
        float3 n = c.CoverN, right = new float3(-n.z, 0, n.x), up = new float3(0, 1, 0);
        body.IsGrounded = false; c.PeakFall = 0;
        if (c.Knocked != 0 || context.Tick == 0) { c.Hang = 0; Mark(); return; }
        ref var world = ref baseContext.PhysicsWorld;
        bool held = HangAt(ref world, pos, n, 0f, out float3 anchor);
        if (!held || c.LetGo) { c.Hang = 0; Mark(); c.ActTick = context.Tick; body.RelativeVelocity = n * 1f; c.LetGo = false; return; }
        float mr = math.dot(c.MoveVector, right), mb = math.dot(c.MoveVector, n);
        // holding into the wall once the hang-in has played pulls up by itself (MiniCity run-up climb; agent default, owner may overrule)
        bool autoUp = !c.Jump && mb < -0.7f && math.abs(mr) < 0.5f && !CharAct.ActRunning(c, context.Tick) && context.Tick - c.ActTick >= 24;   // 0.4 s on the edge first
        if (c.Jump || autoUp)
        {
            bool jumped = c.Jump;
            c.Jump = false;
            if (jumped && mb > 0.5f) { c.Hang = 0; Mark(); c.ActTick = context.Tick; body.RelativeVelocity = n * 3.5f + up * 3.5f; return; }      // push off the wall
            if (jumped && math.abs(mr) > 0.5f)
            {   // transfer across a gap to a ledge beside (UCC TransferLeft/Right)
                for (float d = 0.9f; d <= 1.81f; d += 0.3f)
                    if (HangAt(ref world, pos, n, math.sign(mr) * d, out float3 side) && !HangAt(ref world, pos, n, math.sign(mr) * (d - 0.45f), out _) && !StepBlocked(ref baseContext, pos, side))
                    { Shift(ref c, context.Tick, side, mr > 0 ? (byte)3 : (byte)2); return; }
            }
            // pull up: the crouched body must fit on top (UCC PullUp cast)
            float top = anchor.y + CharAct.HangDrop;
            float3 face = anchor - n * CharAct.HangGap;
            float3 stand = face - n * 0.45f; stand.y = top + 0.02f;
            float3 over = anchor; over.y = top + 0.05f;
            var crouch = CharacterComponent.ValueRO.SweepCrouch;
            if (crouch.IsCreated && !CapsuleBlocked(ref world, crouch, rot, pos + up * 0.05f, over) && !CapsuleBlocked(ref world, crouch, rot, over, stand + up * 0.03f))
            {
                c.Hang = 0; Mark(); c.Act = CharAct.PullUp; c.ActTick = context.Tick; c.ActPos = stand; c.ActH = top; c.WantCrouch = 0; c.ActLen = 0;
                body.RelativeVelocity = 0;
                return;
            }
            // else a ledge above on the same wall (UCC TransferUp)
            for (float d = 0.6f; jumped && d <= 1.51f; d += 0.3f)
                if (HangAt(ref world, pos + up * d, n, 0f, out float3 above) && above.y > anchor.y + 0.4f && !StepBlocked(ref baseContext, pos, above)) { Shift(ref c, context.Tick, above, 0); return; }
        }
        float3 v = 0;
        if (math.abs(mr) > 0.1f && HangAt(ref world, pos, n, math.sign(mr) * CharAct.HangShimmy, out _)
            && !StepBlocked(ref baseContext, pos, pos + right * math.sign(mr) * 0.1f)) v = right * mr * CharAct.HangSpeed;   // ledge ends or something in the way: stop
        float3 to = anchor - pos; to -= right * math.dot(to, right);                                  // hold height and gap, not the slide
        float3 next = pos + v / 60f + to * 0.5f;
        rot = quaternion.LookRotationSafe(-n, math.up());
        body.RelativeVelocity = (next - pos) * 60f;
        pos = next;
    }

    /// A scripted step pos -> next (lifted 5 cm off any floor) meets static geometry or a car.
    bool StepBlocked(ref KinematicCharacterUpdateContext baseContext, float3 pos, float3 next, bool crouched = false, bool staticOnly = false)
    {
        var col = crouched ? CharacterComponent.ValueRO.SweepCrouch : CharacterComponent.ValueRO.SweepStand;
        if (!col.IsCreated || math.lengthsq(next - pos) < 1e-8f) return false;
        float3 up = new float3(0, 0.05f, 0);
        return CapsuleBlocked(ref baseContext.PhysicsWorld, col, CharacterDataAccess.LocalTransform.ValueRO.Rotation, pos + up, next + up, staticOnly);
    }

    static void Shift(ref ThirdPersonCharacterControl c, uint tick, float3 to, byte kind)
    {
        c.Act = CharAct.HangShift; c.ActTick = tick; c.ActPos = to; c.ActLen = kind;   // kind: 0 up, 2 left, 3 right
    }

    /// A ledge to hold at this lateral offset (along the hanging right) from a hanging position: the wall face at the
    /// hands and a top within 0.5 m of where the hands are. anchor = the hanging feet position there.
    static bool HangAt(ref PhysicsWorld world, float3 pos, float3 n, float lateral, out float3 anchor)
    {
        anchor = 0;
        float3 right = new float3(-n.z, 0, n.x);
        float3 hands = pos + right * lateral + new float3(0, CharAct.HangDrop - 0.2f, 0);
        if (!StaticRay(ref world, hands, -n * (CharAct.HangGap + 0.4f), out var face) || math.dot(face.SurfaceNormal, n) < 0.7f) return false;
        if (!LedgeTop(ref world, face.Position, n, hands.y + 0.7f, 1.2f, out float top) || math.abs(top - (pos.y + CharAct.HangDrop)) > 0.5f) return false;
        anchor = face.Position + n * CharAct.HangGap; anchor.y = top - CharAct.HangDrop;
        return true;
    }


    /// Swimming (slice 10 part 2; UCC Swimming + GTA V): deeper than 1.5 m of tagged water swims at the surface (feet
    /// 1.2 m under it); crouch dives to 3 m and back; shallower than 1.3 m walks again; jump at a wall whose top is within
    /// 1 m of the surface climbs out (the pull-up path, ActLen 1 = the water clip). ActH carries the surface height.
    /// Parachute (slice 12): falling fast with ParaMinAir of clear air below is a sky dive (Para 2: no fall ragdoll, the
    /// landing still kills the fall); jump opens the canopy (Para 1); crouch cuts it away; ground, water, a ledge or a
    /// knockdown ends it.
    void ParaState(ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body)
    {
        ref var c = ref CharacterControl.ValueRW;
        if (c.Para != 0)
        {
            if (body.IsGrounded || c.Knocked != 0 || c.Swim != 0 || c.Hang != 0 || c.Act != CharAct.None) { c.Para = 0; Mark(); return; }
            if (c.Para == 1)
            {
                if (c.LetGo) { c.LetGo = false; c.Para = 2; }             // cut away: sky dive again
                c.Jump = false; c.PeakFall = 0;
                return;
            }
            if (c.Jump)
            {   // sky dive: jump opens the canopy if there is room for it
                c.Jump = false;
                var p0 = CharacterDataAccess.LocalTransform.ValueRO.Position;
                if (!StaticRay(ref baseContext.PhysicsWorld, p0, new float3(0, -CharAct.ParaMinOpen, 0), out _)) { c.Para = 1; c.PeakFall = 0; c.WantCrouch = 0; }
            }
            return;
        }
        if (body.RelativeVelocity.y > -CharAct.ParaMinFall) return;
        var p = CharacterDataAccess.LocalTransform.ValueRO.Position;
        if (StaticRay(ref baseContext.PhysicsWorld, p, new float3(0, -CharAct.ParaMinAir, 0), out _)) return;
        c.Para = 2; c.WantCrouch = 0;                                     // high enough to open: a sky dive (no fall ragdoll)
        if (c.Jump) { c.Jump = false; c.Para = 1; c.PeakFall = 0; }
    }

    static bool Contains(Unity.Collections.NativeList<DistanceHit> l, int body) { foreach (var d in l) if (d.RigidBodyIndex == body) return true; return false; }

    /// The top of the water volume the feet are in (Sol slice-11: not a raised pool overhead).
    static bool WaterSurface(ref PhysicsWorld world, float3 p, out float surface)
    {
        surface = 0;
        var hits = new Unity.Collections.NativeList<Unity.Physics.RaycastHit>(8, Unity.Collections.Allocator.Temp);
        world.CastRay(new RaycastInput { Start = p + new float3(0, 4f, 0), End = p - new float3(0, 1f, 0), Filter = CollisionFilter.Default }, ref hits);
        bool any = false;
        var inside = new Unity.Collections.NativeList<DistanceHit>(4, Unity.Collections.Allocator.Temp);
        world.CalculateDistance(new PointDistanceInput { Position = p + new float3(0, 0.1f, 0), MaxDistance = 0f, Filter = CollisionFilter.Default }, ref inside);
        foreach (var h in hits)
            if (Contains(inside, h.RigidBodyIndex) && h.RigidBodyIndex >= world.NumDynamicBodies && h.Material.CollisionResponse == CollisionResponsePolicy.RaiseTriggerEvents
                && (h.Material.CustomTags & CharAct.WaterTag) != 0 && (!any || h.Position.y > surface)) { surface = h.Position.y; any = true; }
        return any;
    }

    void SwimState(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body)
    {
        ref var c = ref CharacterControl.ValueRW;
        if (!Allowed(Ab.Swim, context.Tick, body.IsGrounded)) return;   // riding a cable over water is not swimming (Sol slice-14)
        var xf = CharacterDataAccess.LocalTransform.ValueRO;
        ref var world = ref baseContext.PhysicsWorld;
        bool wet = WaterSurface(ref world, xf.Position, out float surface);
        float depth = wet ? surface - xf.Position.y : 0f;
        if (c.Swim == 0)
        {
            if (!wet || depth < CharAct.SwimStartDepth || c.Knocked != 0) return;
            c.Swim = 1; c.ActH = surface; c.Cover = 0; Mark(); c.WantCrouch = 0; c.PeakFall = 0; c.Jump = false;
            return;
        }
        c.ActH = surface; c.PeakFall = 0;
        bool floorNear = StaticRay(ref world, xf.Position + new float3(0, 0.1f, 0), new float3(0, -0.25f, 0), out _);
        if (!wet || c.Knocked != 0 || (depth < CharAct.SwimStopDepth && floorNear)) { c.Swim = 0; Mark(); return; }   // wading out
        byte was = c.Swim;
        if (c.Swim == 2 && c.Jump) { c.WantCrouch = 0; c.Jump = false; }  // diving: jump swims back up
        c.Swim = (byte)(c.WantCrouch != 0 ? 2 : 1);                     // crouch toggles the dive (the crouch toggle itself)
        if (c.Swim == 2 && was != 2) c.Depth = CharAct.DiveDepth;
        if (c.Swim == 2) c.Depth = math.min(c.Depth, depth + 0.3f);    // the floor stops the dive (no runaway target)
        if (c.Jump && c.Swim == 1)
        {   // climb out at a wall in front (UCC ClimbFromWater)
            c.Jump = false;
            float3 dir = math.lengthsq(c.MoveVector) > 0.01f ? c.MoveVector : math.forward(xf.Rotation); dir.y = 0; dir = math.normalizesafe(dir);
            float3 up = new float3(0, 1, 0);
            float3 from = xf.Position; from.y = surface - 0.3f;
            if (StaticRay(ref world, from, dir * 1.0f, out var face) && math.abs(face.SurfaceNormal.y) < 0.3f)
            {
                float3 n = face.SurfaceNormal; n.y = 0; n = math.normalize(n);
                if (LedgeTop(ref world, face.Position, n, surface + 1.3f, 1.6f, out float top) && top - surface < 1.0f && top - surface > -0.3f)
                {
                    float3 stand = face.Position - n * 0.45f; stand.y = top + 0.02f;
                    float3 over = xf.Position; over.y = top + 0.05f;
                    var crouch = CharacterComponent.ValueRO.SweepCrouch;
                    if (crouch.IsCreated && !CapsuleBlocked(ref world, crouch, xf.Rotation, xf.Position + up * 0.05f, over, true) && !CapsuleBlocked(ref world, crouch, xf.Rotation, over, stand + up * 0.03f, true))
                    {
                        c.Swim = 0; Mark(); c.Act = CharAct.PullUp; c.ActTick = context.Tick; c.ActPos = stand; c.ActH = top; c.ActLen = 1;
                        CharacterDataAccess.LocalTransform.ValueRW.Rotation = quaternion.LookRotationSafe(-n, up);
                        body.RelativeVelocity = 0;
                    }
                }
            }
        }
        c.Jump = false;
    }

    /// Ladders (slice 10; UCC Climbing + GTA V): walk into a ladder's foot = mount from the bottom; walk off a top edge
    /// that has a ladder below = mount from the top. On it: stick forward climbs, back descends (the feet reaching ground
    /// step off), climbing past its top steps off onto the top; jump pushes off, crouch lets go. Ladders are static bodies
    /// with CharAct.LadderTag in their material's custom tags. Ghosted: Ladder, CoverN (normal) and the mount/dismount act.
    static bool LadderRay(ref PhysicsWorld world, float3 from, float3 delta, out Unity.Physics.RaycastHit hit)
        => StaticRay(ref world, from, delta, out hit) && (hit.Material.CustomTags & CharAct.LadderTag) != 0;

    void TryLadder(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext)
    {
        ref var c = ref CharacterControl.ValueRW;
        var xf = CharacterDataAccess.LocalTransform.ValueRO;
        float3 p = xf.Position, up = new float3(0, 1, 0);
        float3 dir = c.MoveVector; dir.y = 0; dir = math.normalizesafe(dir);
        ref var world = ref baseContext.PhysicsWorld;
        var col = CharacterComponent.ValueRO.SweepStand;
        if (LadderRay(ref world, p + up * 1.0f, dir * 0.8f, out var hit) && math.dot(hit.SurfaceNormal, -dir) > 0.6f)
        {   // bottom
            float3 n = hit.SurfaceNormal; n.y = 0; n = math.normalize(n);
            float3 at = hit.Position + n * CharAct.LadderGap; at.y = p.y + 0.15f;
            if (col.IsCreated && CapsuleBlocked(ref world, col, xf.Rotation, p + up * 0.05f, at, true)) return;
            c.Ladder = 1; c.CoverN = n; c.Act = CharAct.LadderOn; c.ActTick = context.Tick; c.ActPos = at; c.ActLen = 0; c.WantCrouch = 0;
            return;
        }
        // top: no ground just ahead and a ladder face looking out of the drop
        if (StaticRay(ref world, p + dir * 0.6f + up * 0.3f, -up * 1.2f, out _)) return;
        if (!LadderRay(ref world, p + dir * 0.9f - up * 0.5f, -dir * 1.0f, out var face) || math.dot(face.SurfaceNormal, dir) < 0.6f) return;
        {
            float3 n = face.SurfaceNormal; n.y = 0; n = math.normalize(n);
            float3 at = face.Position + n * CharAct.LadderGap; at.y = p.y - 1.6f;
            float3 outAt = new float3(at.x, p.y + 0.05f, at.z);
            if (col.IsCreated && (CapsuleBlocked(ref world, col, xf.Rotation, p + up * 0.05f, outAt, true) || CapsuleBlocked(ref world, col, xf.Rotation, outAt, at, true))) return;
            c.Ladder = 1; c.CoverN = n; c.Act = CharAct.LadderOn; c.ActTick = context.Tick; c.ActPos = at; c.ActLen = 1; c.WantCrouch = 0;
        }
    }





    static bool SurfRay(ref PhysicsWorld world, byte tag, float3 from, float3 delta, out Unity.Physics.RaycastHit hit)
        => StaticRay(ref world, from, delta, out hit) && (hit.Material.CustomTags & tag) != 0;

    /// SurfaceHold (step C, ledger 10C; Unreal Mover mode, UCC Climbing + Invector FreeClimb): ladders and climbable
    /// walls are one mode with two AbilityTable parameter sets (ModeV 1 ladder, 2 wall). Hands / feet rays hold it;
    /// the stick toward it climbs, away descends (feet on other ground step off), sideways shimmies where allowed;
    /// past the top the TopAct pulls up onto it; jump pushes off, crouch lets go.
    void SurfaceMove(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body, ref float3 pos)
    {
        ref var c = ref CharacterControl.ValueRW;
        ref var rot = ref CharacterDataAccess.LocalTransform.ValueRW.Rotation;
        var modes = AbilityDefs.Modes;
        var sd = c.ModeV == CharMode.SurfLadder ? modes.Ladder : modes.Wall;
        float3 n = c.CoverN, up = new float3(0, 1, 0), right = new float3(-n.z, 0, n.x);
        body.IsGrounded = false; c.PeakFall = 0;
        if (c.Knocked != 0 || context.Tick == 0) { ClearMode(CharMode.Surface); return; }
        ref var world = ref baseContext.PhysicsWorld;
        bool hands = SurfRay(ref world, sd.Tag, pos + up * sd.HandsY, -n * sd.Reach, out var hh);
        bool feet = SurfRay(ref world, sd.Tag, pos + up * sd.FeetY, -n * sd.Reach, out var fh);
        if ((!hands && !feet) || c.LetGo) { ClearMode(CharMode.Surface); c.LetGo = false; c.ActTick = context.Tick; body.RelativeVelocity = n * 1f; return; }
        if (c.Jump) { c.Jump = false; ClearMode(CharMode.Surface); c.ActTick = context.Tick; body.RelativeVelocity = n * sd.PushOut + up * sd.PushUp; return; }   // push off
        float mUp = math.dot(c.MoveVector, -n), mSide = math.dot(c.MoveVector, right);
        float3 v = 0;
        if (mUp > sd.Dead)
        {
            if (!SurfRay(ref world, sd.Tag, pos + up * sd.TopY, -n * sd.Reach, out _))
            {   // it ends above the hands: pull up onto the top if there is one
                float3 face = hands ? hh.Position : fh.Position; face.y = pos.y;
                if (StaticRay(ref world, new float3(face.x, pos.y + 3.2f, face.z) - n * sd.TopBack, -up * 2.2f, out var top) && top.SurfaceNormal.y > 0.7f)
                {
                    float3 stand = face - n * sd.TopBack; stand.y = top.Position.y + 0.02f;
                    float3 over = pos; over.y = top.Position.y + 0.05f;
                    var crouch = CharacterComponent.ValueRO.SweepCrouch;
                    if (crouch.IsCreated && !CapsuleBlocked(ref world, crouch, rot, pos + up * 0.05f, over, true) && !CapsuleBlocked(ref world, crouch, rot, over, stand + up * 0.03f, true))
                    { ClearMode(CharMode.Surface); c.Act = sd.TopAct; c.ActTick = context.Tick; c.ActPos = stand; c.ActH = top.Position.y; c.ActLen = sd.TopVariant; body.RelativeVelocity = 0; return; }
                }
            }
            else v = up * mUp * sd.Speed;
        }
        else if (mUp < -sd.Dead)
        {
            if (StaticRay(ref world, pos + up * 0.1f, -up * 0.15f, out var g) && (g.Material.CustomTags & sd.Tag) == 0)
            { ClearMode(CharMode.Surface); c.ActTick = context.Tick; body.RelativeVelocity = 0; return; }   // feet on the ground: step off
            v = up * mUp * sd.Speed;
        }
        else if (sd.Side != 0 && math.abs(mSide) > sd.Dead && SurfRay(ref world, sd.Tag, pos + up * 1.2f + right * math.sign(mSide) * 0.45f, -n * sd.Reach, out _))
            v = right * mSide * sd.Speed;                                  // shimmy while there is surface to the side
        float3 face2 = hands ? hh.Position : fh.Position;
        float3 hold = face2 + n * sd.Gap; hold.y = pos.y;
        float3 hd = hold - pos;
        if (sd.Side != 0) hd -= right * math.dot(hd, right);               // a wall keeps the side position; a ladder centres on it
        float3 next = pos + v / 60f + hd * 0.5f;
        if (StepBlocked(ref baseContext, pos, next, false, true)) next = pos;
        rot = quaternion.LookRotationSafe(-n, math.up());
        body.RelativeVelocity = (next - pos) * 60f;
        pos = next;
    }

    static bool ClimbRay(ref PhysicsWorld world, float3 from, float3 delta, out Unity.Physics.RaycastHit hit)
        => StaticRay(ref world, from, delta, out hit) && (hit.Material.CustomTags & CharAct.ClimbTag) != 0;

    /// Free climb (slice 12 part 3): jump facing a climbable wall within ClimbReach at the chest.
    void TryClimb(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body)
    {
        ref var c = ref CharacterControl.ValueRW;
        var xf = CharacterDataAccess.LocalTransform.ValueRO;
        float3 dir = math.lengthsq(c.MoveVector) > 0.04f ? c.MoveVector : math.forward(xf.Rotation); dir.y = 0; dir = math.normalizesafe(dir);
        ref var world = ref baseContext.PhysicsWorld;
        if (!ClimbRay(ref world, xf.Position + new float3(0, 1.2f, 0), dir * CharAct.ClimbReach, out var hit) || math.dot(hit.SurfaceNormal, -dir) < 0.6f) { Refuse(Ab.Climb); return; }
        if (!ClimbRay(ref world, xf.Position + new float3(0, 1.7f, 0), dir * (CharAct.ClimbReach + 0.2f), out _)) { Refuse(Ab.Climb); return; }   // the hands need wall too
        float3 n = hit.SurfaceNormal; n.y = 0; n = math.normalize(n);
        c.Climb = 1; c.CoverN = n; c.Jump = false; c.WantCrouch = 0; c.Cover = 0; Mark(); c.PeakFall = 0; c.ActTick = context.Tick;
        body.RelativeVelocity = 0;
    }



    /// Zipline grab (slice 12 part 2): the hands (ZipDrop above the feet) within ZipGrab of a cable, 2 m short of its end.
    void TryZip(ref ThirdPersonCharacterUpdateContext context)
    {
        ref var c = ref CharacterControl.ValueRW;
        float3 hands = CharacterDataAccess.LocalTransform.ValueRO.Position + new float3(0, CharAct.ZipDrop, 0);
        for (int i = 0; i < CharAct.ZipA.Length; i++)
        {
            float3 a = CharAct.ZipA[i], ab = CharAct.ZipB[i] - a;
            float len = math.length(ab), s = math.clamp(math.dot(hands - a, ab / len), 0f, len);
            if (s > len - 2f || math.distance(a + ab / len * s, hands) > CharAct.ZipGrab) continue;
            c.Zip = (byte)(i + 1); c.ActH = s; c.Jump = false; c.WantCrouch = 0; c.Cover = 0; Mark(); c.PeakFall = 0;
            return;
        }
        Refuse(Ab.Zip);
    }


    /// Riding: the feet ZipDrop under the cable point ActH metres along it; crouch, the end or a static blocker lets go
    /// with the ride's velocity.
    void ZipMove(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body, ref float3 pos)
    {
        ref var c = ref CharacterControl.ValueRW;
        int i = c.Zip - 1;
        if (i < 0 || i >= CharAct.ZipA.Length || c.Knocked != 0 || context.Tick == 0) { c.Zip = 0; Mark(); return; }
        float3 a = CharAct.ZipA[i], ab = CharAct.ZipB[i] - a;
        float len = math.length(ab); float3 dir = ab / len;
        float v = CharAct.ZipSpeed(c.ActH);
        float3 flat = dir; flat.y = 0; flat = math.normalizesafe(flat);
        CharacterDataAccess.LocalTransform.ValueRW.Rotation = quaternion.LookRotationSafe(flat, math.up());
        body.IsGrounded = false; c.PeakFall = 0;
        if (c.LetGo || c.ActH + v / 60f >= len - 0.3f) { c.LetGo = false; c.Zip = 0; Mark(); body.RelativeVelocity = dir * v; return; }   // drop / the end
        float s = c.ActH + v / 60f;
        float3 next = a + dir * s - new float3(0, CharAct.ZipDrop, 0);
        if (math.distance(next, pos) < 1f && StepBlocked(ref baseContext, pos, next, false, true)) { c.Zip = 0; Mark(); body.RelativeVelocity = 0; return; }
        c.ActH = s;
        body.RelativeVelocity = dir * v;                                 // the ride's speed, not the grab snap (Sol slice-14)
        pos = next;
    }


    /// Pushing / pulling a crate (slice 11 part 3): face the push axis; step onto the stand spot first, then the stick along
    /// the axis pushes or pulls. A push stops at static walls or an edge ahead of the crate (the same rays on every peer);
    /// a pull stops at static walls behind the player. Crouch lets go (server: F, knockdown).
    void PushMove(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body, ref float3 pos)
    {
        ref var c = ref CharacterControl.ValueRW;
        CharacterDataAccess.LocalTransform.ValueRW.Rotation = quaternion.LookRotationSafe(c.ActDir, math.up());
        body.IsGrounded = true;
        float dt = baseContext.Time.DeltaTime;
        uint k = context.Tick - c.ActTick;
        float3 next = pos;
        if (k < CharAct.PushAlign)
        {
            float3 to = c.ActPos - pos; to.y = 0;
            next = pos + to / math.max(1f, CharAct.PushAlign - k);
        }
        else
        {
            float along = math.dot(c.MoveVector, c.ActDir);
            if (along > 0.3f)
            {
                float3 step = c.ActDir * CharAct.PushSpeed * dt;
                if (!CrateBlocked(ref baseContext.PhysicsWorld, pos + c.ActDir * CharAct.PushHold + new float3(0, CharAct.CrateHalf, 0), c.ActDir, CharAct.PushSpeed * dt)) next = pos + step;
            }
            else if (along < -0.3f)
            {
                float3 step = -c.ActDir * CharAct.PullSpeed * dt;
                if (!StepBlocked(ref baseContext, pos, pos + step * 4f, false, true)
                    && StaticRay(ref baseContext.PhysicsWorld, pos + step * 4f + new float3(0, 0.3f, 0), new float3(0, -0.6f, 0), out _)) next = pos + step;   // ground behind (Sol slice-19)
            }
        }
        body.RelativeVelocity = (next - pos) / math.max(dt, 1e-4f);
        pos = next;
        c.PeakFall = 0;
    }

    /// A crate (CrateHalf box at centre) moving d along dir meets static geometry or loses the ground under its front.
    static bool CrateBlocked(ref PhysicsWorld world, float3 centre, float3 dir, float d)
    {
        float3 right = new float3(dir.z, 0, -dir.x);
        float h = CharAct.CrateHalf;
        for (int i = -1; i <= 1; i++)
            for (int j = 0; j < 2; j++)
            {
                float3 from = centre + right * (i * (h - 0.08f)) + new float3(0, j == 0 ? -h + 0.12f : h - 0.1f, 0);
                if (StaticRay(ref world, from, dir * (h + d + 0.03f), out _)) return true;
            }
        float3 front = centre + dir * (h + d + 0.05f);
        return !StaticRay(ref world, front, new float3(0, -(h + 0.3f), 0), out _);   // an edge: no ground ahead
    }

    /// Step B: every timed act row runs here, driven by its AbilityTable row (path shape, sweep, facing, flags, ticks).
    /// Shapes (Unreal Mover layered moves; the slices' movers as data): Arc = vault (up 40 %, across, released forward),
    /// EaseFlat = cover-in (close the flat gap), Ease = to ActPos over the ticks (hang grab / shift, ladder mount),
    /// OutThenDown = half out over the edge then down (drop to hang, ladder from the top), RiseThenStep = rise to the top,
    /// then over (pull-up, ladder off, climb out of water), AlignHold = step to the spot, then hold or track it (pickup,
    /// takedown), FaceOnly = turn and hold (the takedown victim). A sweep hit ends the act (or holds, HoldOnBlock).
    void ActMove(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body, ref float3 pos)
    {
        ref var c = ref CharacterControl.ValueRW;
        ref var rot = ref CharacterDataAccess.LocalTransform.ValueRW.Rotation;
        var d = AbilityDefs.Act(c.Act);
        bool alt = c.ActLen >= 1;
        byte path = alt && d.AltPath != ActPath.None ? d.AltPath : d.Path;
        byte sweep = alt && d.AltSweep != ActSweep.None ? d.AltSweep : d.Sweep;
        uint T = CharAct.TicksOf(c), k = context.Tick - c.ActTick;
        float3 up = new float3(0, 1, 0);
        if (path == ActPath.AlignHold || path == ActPath.FaceOnly)
        {
            body.RelativeVelocity = 0; c.PeakFall = 0;
            if (context.Tick == 0 || k >= T || c.Knocked != 0) { c.Act = CharAct.None; Mark(); return; }
            if (d.Face == ActFace.Dir) rot = quaternion.LookRotationSafe(c.ActDir, up);
            if (path == ActPath.FaceOnly) return;
            float3 to = c.ActPos - c.ActDir * d.StandBack - pos; to.y = 0;
            float3 hold = (d.Flags & ActFlags.TrackAfterAlign) != 0 ? to : 0;
            float3 nx = pos + (k < d.PhaseA ? to / math.max(1f, d.PhaseA - k) : hold);
            if (Blocked(ref baseContext, sweep, pos, nx)) nx = pos;
            pos = nx;
            return;
        }
        if (c.Knocked != 0 || context.Tick == 0) { c.Act = CharAct.None; Mark(); ClearMode(d.ClearMode); return; }
        if (path == ActPath.Arc)
        {
            float s = math.saturate(k / (float)T);
            float y = (c.ActH + 0.08f) * math.smoothstep(0f, 0.4f, s);
            float3 nx = c.ActPos + c.ActDir * (c.ActLen * s) + new float3(0, y, 0);
            if ((d.Flags & ActFlags.Airborne) != 0) body.IsGrounded = false;
            body.RelativeVelocity = (nx - pos) * 60f;
            pos = nx;
            c.PeakFall = 0;
            if (s >= 1f) { c.Act = CharAct.None; Mark(); body.RelativeVelocity = c.ActDir * d.ExitSpeed; }
            return;
        }
        if (d.Face == ActFace.NegDir) rot = quaternion.LookRotationSafe(-c.ActDir, up);
        float3 next = pos, toP = c.ActPos - pos;
        if (path == ActPath.EaseFlat) { toP.y = 0; next = pos + toP / math.max(1f, T - k); }
        else if (path == ActPath.Ease) next = pos + toP / math.max(1f, T - k);
        else if (path == ActPath.OutThenDown)
        {   // half the time out to the edge, the rest down to the anchor (down only once out past the lip, Sol slice-8)
            float half = T / 2f;
            next.xz += k < half ? toP.xz / math.max(1f, half - k) : toP.xz;
            if (k >= half) next.y += toP.y / math.max(1f, T - k);
        }
        else if (path == ActPath.RiseThenStep)
        {
            uint rise = (uint)(T * d.RiseFrac + 1e-3f);
            if (k < rise) next.y += (c.ActH + 0.05f - pos.y) / math.max(1f, rise - k);
            else { next.y = math.max(pos.y, c.ActH + 0.05f); next.xz += (c.ActPos.xz - pos.xz) / math.max(1f, T - k); }
        }
        if (Blocked(ref baseContext, sweep, pos, next))
        {   // a car came in / blocked mid-way: let go, drop back
            c.Act = CharAct.None; Mark(); ClearMode(d.ClearMode); c.ActTick = context.Tick;
            if (path == ActPath.RiseThenStep) body.RelativeVelocity = 0;
            return;
        }
        if (d.Face == ActFace.Wall) rot = quaternion.LookRotationSafe(-c.CoverN, up);
        if ((d.Flags & ActFlags.Airborne) != 0) body.IsGrounded = false;
        body.RelativeVelocity = (next - pos) * 60f;
        pos = next;
        if (path != ActPath.EaseFlat) c.PeakFall = 0;
        if (k + 1 >= T)
        {
            byte variant = (byte)c.ActLen;
            c.Act = CharAct.None; Mark();
            if ((d.Flags & ActFlags.EndSnap) != 0) pos = c.ActPos;
            body.RelativeVelocity = 0;
            if (d.EndMode != CharMode.None) { c.Mode = d.EndMode; c.ModeV = variant; }
        }
    }

    void ClearMode(byte m) { ref var c = ref CharacterControl.ValueRW; if (m != CharMode.None && c.Mode == m) { c.Mode = CharMode.None; c.ModeV = 0; Mark(); } }

    bool Blocked(ref KinematicCharacterUpdateContext baseContext, byte sweep, float3 pos, float3 next)
        => sweep != ActSweep.None && StepBlocked(ref baseContext, pos, next, sweep == ActSweep.Crouch || sweep == ActSweep.CrouchStatic, sweep == ActSweep.StandStatic || sweep == ActSweep.CrouchStatic);

    void CarMove(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext, ref KinematicCharacterBody body, ref float3 pos)
    {
        ref var c = ref CharacterControl.ValueRW;
        ref var rot = ref CharacterDataAccess.LocalTransform.ValueRW.Rotation;
        if (c.Knocked != 0 || context.Tick == 0) { c.Act = CharAct.None; Mark(); return; }
        uint k = context.Tick - c.ActTick, T = CharAct.TicksOf(c);
        float3 door = c.ActPos, fwd = c.ActDir;
        if (c.Act == CharAct.CarIn && c.ActCar != Entity.Null)   // the jacker owns the car (predicted); a victim no longer does: ghosted door (Sol slice-9)
        {   // slice 9: the door moves with the car (moving entry, jacking); the ghosted start door is the fallback
            int bi = baseContext.PhysicsWorld.GetRigidBodyIndex(c.ActCar);
            if (bi >= 0)
            {
                var cb = baseContext.PhysicsWorld.Bodies[bi].WorldFromBody;
                float3 f = math.rotate(cb.rot, new float3(0, 0, 1)); f.y = 0;
                if (math.lengthsq(f) > 1e-4f)
                {
                    fwd = math.normalize(f);
                    door = cb.pos + math.rotate(quaternion.LookRotationSafe(fwd, math.up()), CharAct.DoorLocalOf(c.SeatSide)); door.y = c.ActPos.y;   // the seat's own side
                }
            }
        }
        var carRot = quaternion.LookRotationSafe(fwd, math.up());
        float3 seat = door + math.rotate(carRot, CharAct.SeatLocalOf(c.SeatSide) - CharAct.DoorLocalOf(c.SeatSide)); seat.y = door.y + c.ActH;
        uint jack = c.Act == CharAct.CarIn && c.ActLen >= 1 ? CharAct.JackTicks : 0u;
        float3 next;
        body.IsGrounded = c.Act == CharAct.CarIn && k < CharAct.CarAlignTicks + jack;
        if (c.Act == CharAct.CarIn)
        {
            if (k < CharAct.CarAlignTicks)
            {
                float3 to = door - pos; to.y = 0;
                next = pos + to / (CharAct.CarAlignTicks - k);
                if (math.lengthsq(to) > 1e-4f) rot = quaternion.LookRotationSafe(math.normalize(to), math.up());
            }
            else if (k < CharAct.CarAlignTicks + jack) { next = door; rot = carRot; }   // kicking the driver out
            else
            {
                float s = math.saturate((k - CharAct.CarAlignTicks - jack) / (float)(CharAct.CarInTicks - CharAct.CarAlignTicks));
                next = math.lerp(door, seat, math.smoothstep(0.2f, 1f, s));
                rot = carRot;
            }
            if (k >= T) { c.Act = CharAct.None; Mark(); c.Seated = 1; next = seat; }
        }
        else if (c.Act == CharAct.Jacked)
        {   // the victim: in the seat while the jacker reaches the door, then pulled out to it
            // ActPos = the clear spot beside the jacker the server picked; from wherever the seat left us, closing the gap
            uint pull = CharAct.CarAlignTicks + CharAct.JackTicks * 7 / 10;
            next = k < CharAct.CarAlignTicks ? pos : pos + (c.ActPos - pos) / math.max(1f, (float)pull - k);
            if (k >= pull) next = c.ActPos;
            rot = carRot;
            if (k >= T) { c.Act = CharAct.None; Mark(); next = c.ActPos; }
        }
        else
        {
            float s = math.saturate(k / (float)CharAct.CarOutTicks);
            next = math.lerp(seat, door, math.smoothstep(0f, 0.8f, s));
            rot = carRot;
            if (k >= CharAct.CarOutTicks) { c.Act = CharAct.None; Mark(); next = door; }
        }
        body.RelativeVelocity = (next - pos) * 60f;
        if (c.Act == CharAct.None) body.RelativeVelocity = 0;
        pos = next;
        c.PeakFall = 0;
    }

    /// Stance from the ghosted mode every tick, never as an enter/exit side effect (rollback-safe): crouch at once, stand
    /// only when the standing capsule has head room (Invector ceiling check). The collider is one of two immutable blobs.
    void ResolveStance(ref KinematicCharacterUpdateContext baseContext)
    {
        ref var c = ref CharacterControl.ValueRW;
        ref readonly var comp = ref CharacterComponent.ValueRO;
        if (!comp.StandCollider.IsCreated || !comp.CrouchCollider.IsCreated) return;
        bool low = (c.Act != CharAct.None && (AbilityDefs.Act(c.Act).Flags & ActFlags.Crouched) != 0)   // the row's stance (rolls use the crouch capsule, BSCharacter)
                   || (c.Cover == 1 && !c.CoverPop) || (c.Act == CharAct.CoverIn && c.ActLen == 1);   // rolls use the crouch capsule (BSCharacter)
        if ((c.WantCrouch != 0 || low) && c.Knocked == 0) c.Crouched = 1;
        else if (c.Crouched != 0 && HeadRoom(ref baseContext, comp.StandCollider)) c.Crouched = 0;
        var target = c.Crouched != 0 ? comp.CrouchCollider : comp.StandCollider;
        ref var pc = ref CharacterDataAccess.PhysicsCollider.ValueRW;
        if (pc.Value != target) pc.Value = target;
    }

    bool HeadRoom(ref KinematicCharacterUpdateContext baseContext, BlobAssetReference<Unity.Physics.Collider> stand)
    {
        var xf = CharacterDataAccess.LocalTransform.ValueRO;
        var hits = new Unity.Collections.NativeList<DistanceHit>(8, Unity.Collections.Allocator.Temp);
        baseContext.PhysicsWorld.CalculateDistance(new ColliderDistanceInput(stand, 0.02f, new RigidTransform(xf.Rotation, xf.Position)), ref hits);
        var self = CharacterDataAccess.CharacterEntity;
        foreach (var h in hits)
            if (h.Entity != self && h.Position.y - xf.Position.y > RagdollFactory.CrouchTop - 0.1f) return false;   // something above the crouched head
        return true;
    }

    void HandleVelocityControl(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext)
    {
        float deltaTime = baseContext.Time.DeltaTime;
        ref KinematicCharacterBody characterBody = ref CharacterDataAccess.CharacterBody.ValueRW;
        ref ThirdPersonCharacterComponent characterComponent = ref CharacterComponent.ValueRW;
        ref ThirdPersonCharacterControl characterControl = ref CharacterControl.ValueRW;

        // Rotate move input and velocity to take into account parent rotation
        if (characterBody.ParentEntity != Entity.Null)
        {
            characterControl.MoveVector = math.rotate(characterBody.RotationFromParent, characterControl.MoveVector);
            characterBody.RelativeVelocity = math.rotate(characterBody.RotationFromParent, characterBody.RelativeVelocity);
        }

        if (characterControl.Para == 1 && characterControl.Knocked == 0)
        {   // under the canopy: glide along the stick (forward of the facing dives: faster, sinks faster), else drift ahead
            float3 face = math.forward(CharacterDataAccess.LocalTransform.ValueRO.Rotation); face.y = 0; face = math.normalizesafe(face);
            float3 mv = characterControl.MoveVector; mv.y = 0;
            float push = math.dot(mv, face);
            float glide = math.lengthsq(mv) > 0.01f ? math.lerp(CharAct.ParaGlide, CharAct.ParaDive, math.saturate(push)) : CharAct.ParaIdleGlide;
            float3 dir = math.lengthsq(mv) > 0.01f ? math.normalize(mv) : face;
            float3 tv = dir * glide;
            tv.y = -math.lerp(CharAct.ParaSink, CharAct.ParaSinkDive, math.saturate(push));
            characterBody.RelativeVelocity = math.lerp(characterBody.RelativeVelocity, tv, 1f - math.exp(-2.5f * deltaTime));
            return;
        }

        if (characterControl.Swim != 0 && characterControl.Knocked == 0)
        {   // swimming: the stroke on the stick, the body held at the float line (surface) or the dive depth (under)
            float3 tv = characterControl.MoveVector * (characterControl.Sprint ? CharAct.SwimFast : CharAct.SwimSpeed);
            float y = CharacterDataAccess.LocalTransform.ValueRO.Position.y;
            if (characterControl.Swim == 2)
            {   // free dive (UCC Dive / GTA V): the forward stroke follows the camera pitch; looking up past the float line surfaces
                float3 aimF = new float3(math.sin(characterControl.FaceYaw), 0, math.cos(characterControl.FaceYaw));
                float fwd = math.max(0f, math.dot(characterControl.MoveVector, aimF));
                float pitch = characterControl.Pitch;
                pitch = math.abs(pitch) < CharAct.DiveDead ? 0f : pitch - math.sign(pitch) * CharAct.DiveDead;
                float sp = characterControl.Sprint ? CharAct.SwimFast : CharAct.SwimSpeed;
                tv -= aimF * fwd * sp * (1f - math.cos(pitch));            // the climb or sink takes from the forward stroke
                characterControl.Depth -= math.sin(pitch) * fwd * sp * deltaTime;
                if (characterControl.Depth < CharAct.DiveMin) { characterControl.Depth = CharAct.DiveMin; if (pitch > 0f && fwd > 0.3f) characterControl.WantCrouch = 0; }
            }
            float want = characterControl.ActH - (characterControl.Swim == 2 ? characterControl.Depth : CharAct.SwimFloat);
            tv.y = math.clamp((want - y) * 3f, -2.5f, 2.5f);
            characterBody.RelativeVelocity = math.lerp(characterBody.RelativeVelocity, tv, 1f - math.exp(-6f * deltaTime));
            characterBody.IsGrounded = false;
            return;
        }

        if (characterControl.Knocked != 0)
        {
            // Spike: knocked down. No input; friction on the ground, ballistic in the air.
            if (characterBody.IsGrounded)
                CharacterControlUtilities.StandardGroundMove_Interpolated(ref characterBody.RelativeVelocity, float3.zero, characterComponent.KnockGroundSharpness, deltaTime, characterBody.GroundingUp, characterBody.GroundHit.Normal);
            else
                CharacterControlUtilities.AccelerateVelocity(ref characterBody.RelativeVelocity, characterComponent.Gravity, deltaTime);
            return;
        }

        if (characterBody.IsGrounded)
        {
            // Move on ground
            float3 targetVelocity = characterControl.MoveVector * (characterControl.Sprint ? characterComponent.SprintMaxSpeed : characterComponent.GroundMaxSpeed)
                * (characterControl.SpeedScale > 0f ? characterControl.SpeedScale : 1f);
            float sharp = characterComponent.GroundedMovementSharpness;
            {   // feel pass. Slopes (UCC MotorSlopeForceUp): uphill trims the target speed, 30 deg = 0.7x. Accel / brake split
                // (Unreal MaxAcceleration vs BrakingDeceleration + GroundFriction): speeding up eases in, stopping and
                // reversing bite harder, so starts read as weight and stops stay crisp.
                float tl = math.length(targetVelocity);
                if (tl > 0.01f) targetVelocity *= 1f - 0.6f * math.saturate(-math.dot(targetVelocity / tl, characterBody.GroundHit.Normal));
                float vl = math.length(characterBody.RelativeVelocity);
                bool braking = tl < vl - 0.1f || (vl > 1f && math.dot(targetVelocity, characterBody.RelativeVelocity) < 0f);
                sharp *= braking ? CharAct.BrakeSharp : CharAct.AccelSharp;
            }
            if (characterControl.Forced != 0) { targetVelocity = characterControl.ForcedVelocity; sharp *= 3f; }
            if (characterControl.Cover != 0) { targetVelocity = CoverVelocity(ref baseContext); sharp *= 2f; }
            if (characterControl.Act == CharAct.Roll || characterControl.Act == CharAct.LandRoll) { targetVelocity = characterControl.ActDir * CharAct.RollSpeed; sharp *= 2f; }
            else if (characterControl.Act == CharAct.HardLand) { targetVelocity = 0; sharp *= 2f; }
            else if (characterControl.Act == CharAct.Slide && context.Tick != 0)
            {   // sprint slide: entry speed bleeds off along the entry direction; steering ignored
                float t = math.saturate((context.Tick - characterControl.ActTick) / (float)(CharAct.SlideTicks - 1));
                targetVelocity = characterControl.ActDir * math.lerp(characterControl.ActH, CharAct.SlideEnd, t); sharp *= 4f;
            }
            CharacterControlUtilities.StandardGroundMove_Interpolated(ref characterBody.RelativeVelocity, targetVelocity, sharp, deltaTime, characterBody.GroundingUp, characterBody.GroundHit.Normal);

            // Jump (a press buffered in the air just before touchdown counts too)
            bool buffered = context.Tick != 0 && characterControl.JumpBufTick != 0 && context.Tick - characterControl.JumpBufTick <= CharAct.JumpBufferTicks && characterControl.Crouched == 0;
            if ((characterControl.Jump || buffered) && characterControl.Act == CharAct.None)
            {
                CharacterControlUtilities.StandardJump(ref characterBody, characterBody.GroundingUp * characterComponent.JumpSpeed, true, characterBody.GroundingUp);
                characterControl.GroundTick = 0;
            }
            else if (context.Tick != 0) characterControl.GroundTick = context.Tick;
            characterControl.JumpBufTick = 0;
        }
        else
        {
            // Move in air
            if (characterControl.Act == CharAct.Slide) characterControl.Act = CharAct.None; Mark();   // slid off an edge: a plain fall (swim, para and land rolls stay open)
            if (characterControl.Jump && context.Tick != 0 && characterControl.Act == CharAct.None && characterControl.Para == 0 && characterControl.Crouched == 0)
            {   // coyote time: walked off an edge a moment ago and still falling = a normal jump; else remember the press
                if (characterControl.GroundTick != 0 && context.Tick - characterControl.GroundTick <= CharAct.CoyoteTicks && characterBody.RelativeVelocity.y <= 0.5f)
                {
                    characterBody.RelativeVelocity.y = characterComponent.JumpSpeed;
                    characterControl.GroundTick = 0; characterControl.Jump = false;
                }
                else characterControl.JumpBufTick = context.Tick;
            }
            float3 airAcceleration = characterControl.MoveVector * characterComponent.AirAcceleration;
            if (math.lengthsq(airAcceleration) > 0f)
            {
                float3 tmpVelocity = characterBody.RelativeVelocity;
                CharacterControlUtilities.StandardAirMove(ref characterBody.RelativeVelocity, airAcceleration, characterComponent.AirMaxSpeed, characterBody.GroundingUp, deltaTime, false);

                // Cancel air acceleration from input if we would hit a non-grounded surface (prevents air-climbing slopes at high air accelerations)
                if (characterComponent.PreventAirAccelerationAgainstUngroundedHits
                    && KinematicCharacterUtilities.MovementWouldHitNonGroundedObstruction(
                        in this,
                        ref context,
                        ref baseContext,
                        CharacterDataAccess.CharacterProperties.ValueRO,
                        CharacterDataAccess.LocalTransform.ValueRO,
                        CharacterDataAccess.CharacterEntity,
                        CharacterDataAccess.PhysicsCollider.ValueRO,
                        characterBody.RelativeVelocity * deltaTime,
                        out ColliderCastHit hit))
                {
                    characterBody.RelativeVelocity = tmpVelocity;
                }
            }

            // Gravity
            CharacterControlUtilities.AccelerateVelocity(ref characterBody.RelativeVelocity, characterComponent.Gravity, deltaTime);

            // Drag
            CharacterControlUtilities.ApplyDragToVelocity(ref characterBody.RelativeVelocity, deltaTime, characterComponent.AirDrag);
        }
    }

    public void VariableUpdate(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext)
    {
        ref KinematicCharacterBody characterBody = ref CharacterDataAccess.CharacterBody.ValueRW;
        ref ThirdPersonCharacterComponent characterComponent = ref CharacterComponent.ValueRW;
        ref ThirdPersonCharacterControl characterControl = ref CharacterControl.ValueRW;
        ref quaternion characterRotation = ref CharacterDataAccess.LocalTransform.ValueRW.Rotation;
        if (characterControl.Seated != 0 || characterControl.Frozen != 0 || characterControl.Knocked != 0) return;
        if (characterControl.Act == CharAct.CarIn || characterControl.Act == CharAct.CarOut || characterControl.Act == CharAct.CoverIn || characterControl.Act == CharAct.Jacked
            || characterControl.Hang != 0 || characterControl.Act == CharAct.PullUp
            || characterControl.Ladder != 0 || characterControl.Act == CharAct.LadderOn || characterControl.Act == CharAct.LadderOff
            || characterControl.Climb != 0 || characterControl.Zip != 0 || characterControl.Push != 0) return;   // scripted facing

        // Add rotation from parent body to the character rotation
        // (this is for allowing a rotating moving platform to rotate your character as well, and handle interpolation properly)
        KinematicCharacterUtilities.AddVariableRateRotationFromFixedRateRotation(ref characterRotation, characterBody.RotationFromParent, baseContext.Time.DeltaTime, characterBody.LastPhysicsUpdateDeltaTime);

        // Strafe (guns, first person): face the aim yaw, fast (UCC Combat movement)
        if (characterControl.Strafe != 0)
        {
            float3 face = new float3(math.sin(characterControl.FaceYaw), 0, math.cos(characterControl.FaceYaw));
            CharacterControlUtilities.SlerpRotationTowardsDirectionAroundUp(ref characterRotation, baseContext.Time.DeltaTime, face, MathUtilities.GetUpFromRotation(characterRotation), 30f);
        }
        // In cover: face the wall
        else if (characterControl.Cover != 0)
        {
            CharacterControlUtilities.SlerpRotationTowardsDirectionAroundUp(ref characterRotation, baseContext.Time.DeltaTime, -characterControl.CoverN, MathUtilities.GetUpFromRotation(characterRotation), 20f);
        }
        // Rotate towards move direction
        else if (math.lengthsq(characterControl.MoveVector) > 0f)
        {
            // turning (GTA sprint): a sprint turns wider, a walk or a standing turn snaps
            float rs = characterComponent.RotationSharpness * (characterControl.Sprint && characterBody.IsGrounded ? CharAct.SprintTurn : 1f);
            CharacterControlUtilities.SlerpRotationTowardsDirectionAroundUp(ref characterRotation, baseContext.Time.DeltaTime, math.normalizesafe(characterControl.MoveVector), MathUtilities.GetUpFromRotation(characterRotation), rs);
        }
    }

    #region Character Processor Callbacks

    public void UpdateGroundingUp(ref ThirdPersonCharacterUpdateContext context, ref KinematicCharacterUpdateContext baseContext)
    {
        ref KinematicCharacterBody characterBody = ref CharacterDataAccess.CharacterBody.ValueRW;

        KinematicCharacterUtilities.Default_UpdateGroundingUp(
            ref characterBody,
            CharacterDataAccess.LocalTransform.ValueRO.Rotation);
    }

    public bool CanCollideWithHit(
        ref ThirdPersonCharacterUpdateContext context,
        ref KinematicCharacterUpdateContext baseContext,
        in BasicHit hit)
    {
        return PhysicsUtilities.IsCollidable(hit.Material);
    }

    public bool IsGroundedOnHit(
        ref ThirdPersonCharacterUpdateContext context,
        ref KinematicCharacterUpdateContext baseContext,
        in BasicHit hit,
        int groundingEvaluationType)
    {
        ThirdPersonCharacterComponent characterComponent = CharacterComponent.ValueRO;

        return KinematicCharacterUtilities.Default_IsGroundedOnHit(
            in this,
            ref context,
            ref baseContext,
            CharacterDataAccess.CharacterEntity,
            CharacterDataAccess.PhysicsCollider.ValueRO,
            CharacterDataAccess.CharacterBody.ValueRO,
            CharacterDataAccess.CharacterProperties.ValueRO,
            in hit,
            in characterComponent.StepAndSlopeHandling,
            groundingEvaluationType);
    }

    public void OnMovementHit(
        ref ThirdPersonCharacterUpdateContext context,
        ref KinematicCharacterUpdateContext baseContext,
        ref KinematicCharacterHit hit,
        ref float3 remainingMovementDirection,
        ref float remainingMovementLength,
        float3 originalVelocityDirection,
        float hitDistance)
    {
        ref KinematicCharacterBody characterBody = ref CharacterDataAccess.CharacterBody.ValueRW;
        ref float3 characterPosition = ref CharacterDataAccess.LocalTransform.ValueRW.Position;
        ThirdPersonCharacterComponent characterComponent = CharacterComponent.ValueRO;

        KinematicCharacterUtilities.Default_OnMovementHit(
            in this,
            ref context,
            ref baseContext,
            ref characterBody,
            CharacterDataAccess.CharacterEntity,
            CharacterDataAccess.CharacterProperties.ValueRO,
            CharacterDataAccess.PhysicsCollider.ValueRO,
            CharacterDataAccess.LocalTransform.ValueRO,
            ref characterPosition,
            CharacterDataAccess.VelocityProjectionHits,
            ref hit,
            ref remainingMovementDirection,
            ref remainingMovementLength,
            originalVelocityDirection,
            hitDistance,
            characterComponent.StepAndSlopeHandling.StepHandling,
            characterComponent.StepAndSlopeHandling.MaxStepHeight,
            characterComponent.StepAndSlopeHandling.CharacterWidthForStepGroundingCheck);
    }

    public void OverrideDynamicHitMasses(
        ref ThirdPersonCharacterUpdateContext context,
        ref KinematicCharacterUpdateContext baseContext,
        ref PhysicsMass characterMass,
        ref PhysicsMass otherMass,
        BasicHit hit)
    {
        // Custom mass overrides
    }

    public void ProjectVelocityOnHits(
        ref ThirdPersonCharacterUpdateContext context,
        ref KinematicCharacterUpdateContext baseContext,
        ref float3 velocity,
        ref bool characterIsGrounded,
        ref BasicHit characterGroundHit,
        in DynamicBuffer<KinematicVelocityProjectionHit> velocityProjectionHits,
        float3 originalVelocityDirection)
    {
        ThirdPersonCharacterComponent characterComponent = CharacterComponent.ValueRO;

        KinematicCharacterUtilities.Default_ProjectVelocityOnHits(
            ref velocity,
            ref characterIsGrounded,
            ref characterGroundHit,
            in velocityProjectionHits,
            originalVelocityDirection,
            characterComponent.StepAndSlopeHandling.ConstrainVelocityToGroundPlane,
            in CharacterDataAccess.CharacterBody.ValueRO);
    }

    #endregion
}
