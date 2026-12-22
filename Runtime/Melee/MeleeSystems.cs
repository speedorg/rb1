using Unity.Burst;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Transforms;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Melee: predicted attack state on the owner, server-confirmed hits with lag compensation (NfE PhysicsWorldHistory),
// reactions through the ragdoll triggers (Partial = flinch/stagger, Ragdoll = knockdown).
// Hit-stop is real: the server pushes the attacker's Start back by HitStopTicks, the owner's prediction is corrected to it.
// =====================================================================================

/// Input -> melee state and character motion, every predicted tick (server once, owner client on every re-simulation).
[BurstCompile]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup))]
[UpdateAfter(typeof(PlayerControlSystem))]
[UpdateBefore(typeof(PhysicsSystemGroup))]
public partial struct MeleeControlSystem : ISystem
{
    EntityQuery m_Bodies;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<MeleeConfig>();
        m_Bodies = SystemAPI.QueryBuilder().WithAll<MeleeBody, LocalTransform, ThirdPersonCharacterControl>().Build();
    }

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        var cfg = SystemAPI.GetSingleton<MeleeConfig>();
        ref var m = ref cfg.Blob.Value;
        float dt = SystemAPI.Time.DeltaTime;
        var bodyEnts = m_Bodies.ToEntityArray(Allocator.Temp);
        var bodyXf = m_Bodies.ToComponentDataArray<LocalTransform>(Allocator.Temp);
        var bodyCtl = m_Bodies.ToComponentDataArray<ThirdPersonCharacterControl>(Allocator.Temp);

        foreach (var (actor, body, ctl, xf, kb, inp, e) in SystemAPI.Query<RefRW<MeleeActor>, RefRO<MeleeBody>, RefRW<ThirdPersonCharacterControl>,
                     RefRW<LocalTransform>, RefRO<KinematicCharacterBody>, RefRO<CharInput>>().WithAll<Simulate>().WithEntityAccess()) // players, and Life NPC fighters (server CharInput)
        {
            ref var a = ref actor.ValueRW;
            ref var c = ref ctl.ValueRW;
            c.Forced = 0;
            var i = inp.ValueRO;
            if (tick < body.ValueRO.StunUntil && c.Act == CharAct.Slide) c.Act = CharAct.None;   // a stun cuts a sprint slide
            if (c.Seated != 0 || c.Knocked != 0 || CharAct.Running(c, tick)) { a.Move = 0; a.Stance = 0; a.Buffered = 0; continue; }   // an action (roll, vault, landing) owns the body
            if (tick < body.ValueRO.StunUntil && body.ValueRO.StunTier == 255) { a.Move = 0; a.Stance = MeleeStance.Block; a.Buffered = 0; c.MoveVector = 0; c.Jump = false; continue; } // block stun
            if (tick < body.ValueRO.StunUntil) { a.Move = 0; a.Stance = 0; a.Buffered = 0; c.MoveVector = 0; c.Jump = false; continue; }

            if (a.Move != 0 && tick - a.Start >= m.Attacks[a.Move].Total) a.Move = 0;
            if (i.Attack.IsSet) { a.Buffered = 1; a.BufferedAt = tick; }
            if (i.Kick.IsSet) { a.Buffered = 2; a.BufferedAt = tick; }
            if (a.Buffered != 0 && tick - a.BufferedAt > m.InputBufferTicks) a.Buffered = 0;

            float3 pos = xf.ValueRO.Position;
            float3 fwd = math.forward(xf.ValueRO.Rotation);
            float3 aim = math.lengthsq(c.MoveVector) > 0.01f ? math.normalize(c.MoveVector) : fwd;

            // dodge (cancels recovery, not active frames)
            if (i.Dodge.IsSet && a.Stance != MeleeStance.Dodge && tick - a.StanceStart >= m.DodgeTicks + m.DodgeCooldown)
            {
                bool inActive = a.Move != 0 && tick - a.Start < m.Attacks[a.Move].Startup + m.Attacks[a.Move].Active;
                if (!inActive)
                {
                    a.Move = 0; a.Buffered = 0; a.Stance = MeleeStance.Dodge; a.StanceStart = tick;
                    a.DodgeDir = math.lengthsq(c.MoveVector) > 0.01f ? math.normalize(c.MoveVector) : -fwd;
                }
            }
            if (a.Stance == MeleeStance.Dodge)
            {
                uint t = tick - a.StanceStart;
                if (t >= m.DodgeTicks) a.Stance = 0;
                else
                {
                    c.Forced = 1; c.ForcedVelocity = t < m.DodgeTicks * 0.7f ? a.DodgeDir * m.DodgeSpeed : float3.zero;
                    c.Cover = 0;   // melee takes the body: out of cover
                    c.MoveVector = 0; c.Jump = false;
                    continue;
                }
            }

            // stealth takedown (slice 11): crouched, unarmed attack, a living body within reach that faces away
            if (a.Buffered == 1 && a.Move == 0 && c.Crouched != 0 && c.Cover == 0 && i.Weapon == GunSlot.Fists && SystemAPI.GetComponent<ThirdPersonCharacterComponent>(e).Agile != 0
                && SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pws))
            {
                int vi = -1; float best = CharAct.TakedownReach;
                for (int b = 0; b < bodyEnts.Length; b++)
                {
                    if (bodyEnts[b] == e) continue;
                    var vc = bodyCtl[b];
                    if (vc.Knocked != 0 || vc.Seated != 0 || vc.Hang != 0 || vc.Ladder != 0 || vc.Swim != 0 || CharAct.ActRunning(vc, tick)) continue;
                    float3 to = bodyXf[b].Position - pos;
                    if (math.abs(to.y) > 0.6f) continue;
                    to.y = 0; float d = math.length(to);
                    if (d >= best || d < 0.2f) continue;
                    float3 vf = math.forward(bodyXf[b].Rotation); vf.y = 0; vf = math.normalizesafe(vf);
                    if (math.dot(aim, to / d) < 0.5f || math.dot(vf, to / d) < 0.4f) continue;   // in front of me, and its back to me
                    if (SystemAPI.GetComponent<MeleeBody>(bodyEnts[b]).Dead != 0) continue;
                    if (!ClearLine(pws.CollisionWorld, pos + new float3(0, 0.9f, 0), bodyXf[b].Position + new float3(0, 0.9f, 0))) continue;   // Sol slice-11: not through walls
                    vi = b; best = d;
                }
                if (vi >= 0)
                {
                    float3 vf = math.forward(bodyXf[vi].Rotation); vf.y = 0; vf = math.normalizesafe(vf, fwd);
                    c.Act = CharAct.Takedown; c.ActTick = tick; c.ActDir = vf; c.ActLen = 0; c.ActCar = bodyEnts[vi];
                    c.ActPos = bodyXf[vi].Position - vf * CharAct.TakedownBehind; c.ActPos.y = pos.y;
                    c.WantCrouch = 0; c.MoveVector = 0; c.Jump = false;
                    a.Buffered = 0; a.Move = 0; a.Stance = 0;
                    continue;
                }
            }

            // start or chain an attack
            if (a.Buffered != 0)
            {
                byte next = 0;
                if (a.Move == 0)
                {
                    bool sprinting = c.Sprint && math.length(kb.ValueRO.RelativeVelocity.xz) >= m.SprintAttackMinSpeed;
                    if (FindTarget(ref m.Attacks[MeleeMove.Stomp], e, pos, aim, true, bodyEnts, bodyXf, bodyCtl) != Entity.Null) next = MeleeMove.Stomp;
                    else if (a.Buffered == 1) next = sprinting ? MeleeMove.SprintAttack : MeleeMove.Jab;
                    else next = MeleeMove.Kick;
                }
                else
                {
                    ref var cur = ref m.Attacks[a.Move];
                    uint since = tick - a.Start;
                    if (since >= cur.CancelBegin && since < cur.CancelEnd)
                    {
                        next = a.Buffered == 1 ? cur.NextOnAttack : cur.NextOnKick;
                        // the target went down mid-chain: finish it on the ground
                        if (next != 0 && FindTarget(ref m.Attacks[next], e, pos, aim, false, bodyEnts, bodyXf, bodyCtl) == Entity.Null
                            && FindTarget(ref m.Attacks[MeleeMove.Stomp], e, pos, aim, true, bodyEnts, bodyXf, bodyCtl) != Entity.Null) next = MeleeMove.Stomp;
                    }
                }
                if (next != 0)
                {
                    a.Move = next; a.Start = tick; a.Buffered = 0; a.Stance = 0;
                    ref var d = ref m.Attacks[next];
                    a.Target = FindTarget(ref d, e, pos, aim, d.DownedOnly != 0, bodyEnts, bodyXf, bodyCtl);
                    a.Connected = 0;
                    // the lunge is fixed now (direction and length), so re-simulating later ticks does not depend on
                    // where the client's interpolated view of the target has moved since
                    int ti0 = a.Target == Entity.Null ? -1 : bodyEnts.IndexOf(a.Target);
                    float3 to0 = ti0 >= 0 ? bodyXf[ti0].Position - pos : (math.lengthsq(c.MoveVector) > 0.01f ? aim : fwd) * (d.LungeDistance + d.StopDistance);
                    to0.y = 0;
                    float dist0 = math.length(to0);
                    a.LungeDir = dist0 > 1e-3f ? to0 / dist0 : fwd;
                    a.LungeDist = math.clamp(dist0 - d.StopDistance, 0f, d.LungeDistance);
                    xf.ValueRW.Rotation = quaternion.LookRotationSafe(a.LungeDir, math.up());
                }
            }

            if (a.Move != 0)
            {
                ref var d = ref m.Attacks[a.Move];
                uint since = tick - a.Start;
                if (since >= d.Total) { a.Move = 0; }
                else
                {
                    c.MoveVector = 0; c.Jump = false;
                    c.Forced = 1; c.ForcedVelocity = 0;
                    if (a.Connected == 0 && since >= d.LungeBegin && since < d.LungeEnd)
                        c.ForcedVelocity = a.LungeDir * (a.LungeDist / math.max(1, d.LungeEnd - d.LungeBegin) / dt);
                    continue;
                }
            }

            // block stance (held)
            if (i.Block != 0) { a.Stance = MeleeStance.Block; c.MoveVector *= m.BlockMoveScale; c.Jump = false; c.Sprint = false; }
            else if (a.Stance == MeleeStance.Block) a.Stance = 0;
        }
    }

    /// Best target in the move's cone and range: nearest by distance weighted by angle. Stomp looks for knocked bodies only.
    /// No collidable static geometry between a and b (cars and characters do not count).
    public static bool ClearLine(in CollisionWorld cw, float3 a, float3 b)
    {
        var hits = new NativeList<Unity.Physics.RaycastHit>(4, Allocator.Temp);
        cw.CastRay(new RaycastInput { Start = a, End = b, Filter = CollisionFilter.Default }, ref hits);
        foreach (var h in hits) if (h.RigidBodyIndex >= cw.NumDynamicBodies && PhysicsUtilities.IsCollidable(h.Material)) return false;
        return true;
    }

    public static Entity FindTarget(ref AttackDef d, Entity self, float3 pos, float3 aim, bool downedOnly,
        NativeArray<Entity> ents, NativeArray<LocalTransform> xfs, NativeArray<ThirdPersonCharacterControl> ctls)
    {
        Entity best = Entity.Null; float bestScore = float.MaxValue;
        for (int k = 0; k < ents.Length; k++)
        {
            if (ents[k] == self || ctls[k].Seated != 0) continue;
            bool downed = ctls[k].Knocked != 0;
            if (downedOnly != downed) continue;
            float3 to = xfs[k].Position - pos; to.y = 0;
            float dist = math.length(to);
            if (dist > d.MagnetRange || dist < 1e-3f) continue;
            float cos = math.dot(to / dist, aim);
            if (cos < d.MagnetCosHalf) continue;
            float score = dist * (2f - cos);
            if (score < bestScore) { bestScore = score; best = ents[k]; }
        }
        return best;
    }
}

/// Server, every predicted tick after the melee state: the defence ring (stance, knocked, facing) the hit check rewinds
/// into. Per tick, so a batched server update still has every tick the attacker may have seen.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup))]
[UpdateAfter(typeof(MeleeControlSystem))]
[UpdateBefore(typeof(PhysicsSystemGroup))]
public partial struct MeleeDefHistSystem : ISystem
{
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt) || !nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        var actors = SystemAPI.GetComponentLookup<MeleeActor>(true);
        foreach (var (hist, ctl, xf, e) in SystemAPI.Query<DynamicBuffer<MeleeDefHist>, RefRO<ThirdPersonCharacterControl>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            var va = actors.HasComponent(e) ? actors[e] : default;
            var hb = hist; hb[(int)(tick % 16)] = new MeleeDefHist { Tick = tick, Stance = va.Stance, StanceStart = va.StanceStart, Knocked = ctl.ValueRO.Knocked, Rot = xf.ValueRO.Rotation };
        }
    }
}

/// Server: hits during active ticks, against victims rewound to what the attacker saw (lag compensation, clamped).
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(PredictedSimulationSystemGroup))]
[UpdateBefore(typeof(RagdollAuthoritySystem))]
public partial class MeleeHitSystem : SystemBase
{
    [AutoStaticsCleanup]
    public static int Hits, Blocks, Dodges;
    /// Server: every resolved hit (attacker, victim, MeleeResult) while Record is on; the Life layer consumes it (crimes, acks).
    [AutoStaticsCleanup]
    public static bool Record;
    [AutoStaticsCleanup]
    public static readonly System.Collections.Generic.List<(Entity Attacker, Entity Victim, byte Result)> Recent = new();
    [AutoStaticsCleanup]
    public static long RewindQueries;
    [AutoStaticsCleanup]
    public static double RewindMs;  // server: attack checks incl. resolving hits (event log, reactions)
    [AutoStaticsCleanup]
    public static double QueryMs;   // server: rewound world + hit-sphere queries only
    NativeList<DistanceHit> m_Hits;

    protected override void OnCreate()
    {
        RequireForUpdate<MeleeConfig>();
        RequireForUpdate<PhysicsWorldSingleton>();
        m_Hits = new NativeList<DistanceHit>(32, Allocator.Persistent);
    }

    protected override void OnDestroy() => m_Hits.Dispose();

    protected override void OnUpdate()
    {
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        var cfg = SystemAPI.GetSingleton<MeleeConfig>();
        ref var m = ref cfg.Blob.Value;
        var em = EntityManager;
        var pw = SystemAPI.GetSingleton<PhysicsWorldSingleton>().PhysicsWorld;
        bool haveHistory = SystemAPI.TryGetSingleton<PhysicsWorldHistorySingleton>(out var history);
        float dt = SystemAPI.Time.DeltaTime;

        // poise regen, KO recovery
        foreach (var (body, ctl) in SystemAPI.Query<RefRW<MeleeBody>, RefRO<ThirdPersonCharacterControl>>())
        {
            ref var b = ref body.ValueRW;
            if (ctl.ValueRO.Knocked != 0) continue;
            if (b.Health <= 0f) { b.Health = m.HealthMax; b.Poise = m.PoiseMax; }
            if ((tick - b.LastHitTick) / 60f > m.PoiseRegenDelay) b.Poise = math.min(m.PoiseMax, b.Poise + m.PoiseRegen * dt);
        }

        var attackers = SystemAPI.QueryBuilder().WithAll<MeleeActor, LocalTransform, MeleeHitList>().Build().ToEntityArray(Allocator.Temp);
        foreach (var ae in attackers)
        {
            var a = em.GetComponentData<MeleeActor>(ae);
            if (a.Move == 0) continue;
            if ((em.HasComponent<MeleeBody>(ae) && em.GetComponentData<MeleeBody>(ae).Dead != 0)
                || (em.HasComponent<ThirdPersonCharacterControl>(ae) && (em.GetComponentData<ThirdPersonCharacterControl>(ae).Hang != 0 || em.GetComponentData<ThirdPersonCharacterControl>(ae).Ladder != 0 || em.GetComponentData<ThirdPersonCharacterControl>(ae).Swim != 0))) continue;   // the dead and the hanging land no blows (Sol slice-8)
            ref var d = ref m.Attacks[a.Move];
            if ((int)(tick - a.Start) < 0) continue;
            // every swing tick since the last check (the server may batch several ticks into one update)
            uint first = math.max(a.Start + d.Startup, a.LastHitCheck + 1), last = math.min(tick, a.Start + d.Startup + d.Active - 1u);
            a.LastHitCheck = tick; em.SetComponentData(ae, a);
            if ((int)(last - first) < 0) continue;
            if (a.HitListStart != a.Start) { em.GetBuffer<MeleeHitList>(ae).Clear(); a.HitListStart = a.Start; em.SetComponentData(ae, a); }

            var axf = em.GetComponentData<LocalTransform>(ae);
            uint delay = em.HasComponent<CommandDataInterpolationDelay>(ae) ? em.GetComponentData<CommandDataInterpolationDelay>(ae).Delay : 0;
            delay = math.min(delay, d.RewindMaxTicks);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            long tq = 0;

            uint start0 = a.Start;
            for (uint st = first; (int)(last - st) >= 0 && a.Start == start0; st++)
            {
                // the world as the attacker saw it at this swing tick (a batched update sweeps several ticks: each its own rewind)
                long tw = System.Diagnostics.Stopwatch.GetTimestamp();
                CollisionWorld cw;
                uint seenTick = st;
                if (haveHistory && (delay > 0 || st != tick))
                {
                    history.GetCollisionWorldFromTick(new NetworkTick(st), delay, ref pw, out cw, out _, out var got);
                    seenTick = got.IsValid ? got.TickIndexForValidTick : st - delay;
                }
                else cw = pw.CollisionWorld;
                tq += System.Diagnostics.Stopwatch.GetTimestamp() - tw;
                float f = (st - a.Start - d.Startup + 0.5f) / d.Active;
                float3 center = axf.Position + math.rotate(axf.Rotation, math.lerp(d.HitFrom, d.HitTo, f));
                m_Hits.Clear();
                long tq0 = System.Diagnostics.Stopwatch.GetTimestamp();
                cw.CalculateDistance(new PointDistanceInput { Position = center, MaxDistance = d.HitRadius, Filter = new CollisionFilter { BelongsTo = ~0u, CollidesWith = Layers.Capsule } }, ref m_Hits); // capsules only: skips the city compounds
                tq += System.Diagnostics.Stopwatch.GetTimestamp() - tq0;
                for (int h = 0; h < m_Hits.Length; h++)
                {
                    var ve = cw.Bodies[m_Hits[h].RigidBodyIndex].Entity;
                    if (ve == ae || !em.Exists(ve) || !em.HasComponent<MeleeBody>(ve) || em.GetComponentData<MeleeBody>(ve).Dead != 0) continue;   // no blows on the dead (Sol slice-7)
                    var list = em.GetBuffer<MeleeHitList>(ae);
                    bool seen = false;
                    for (int k = 0; k < list.Length; k++) if (list[k].Victim == ve) { seen = true; break; }
                    if (seen) continue;
                    var vctl = em.GetComponentData<ThirdPersonCharacterControl>(ve);
                    if (vctl.Seated != 0) continue;
                    var seen0 = Seen(em, ve, seenTick, vctl);
                    if ((seen0.Knocked != 0) != (d.DownedOnly != 0)) continue;
                    list.Add(new MeleeHitList { Victim = ve });
                    Resolve(em, ref m, ref d, ae, ve, a, tick, delay, seen0, cw.Bodies[m_Hits[h].RigidBodyIndex].WorldFromBody.pos);
                    a = em.GetComponentData<MeleeActor>(ae);
                }
            }
            RewindQueries++;
            RewindMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            QueryMs += tq * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }
    }

    /// The victim's defence at the tick the attacker saw (falls back to now when the ring has no entry for it).
    static MeleeDefHist Seen(EntityManager em, Entity ve, uint seenTick, ThirdPersonCharacterControl now)
    {
        if (em.HasBuffer<MeleeDefHist>(ve))
        {
            var h = em.GetBuffer<MeleeDefHist>(ve)[(int)(seenTick % 16)];
            if (h.Tick == seenTick) return h;
        }
        var va = em.HasComponent<MeleeActor>(ve) ? em.GetComponentData<MeleeActor>(ve) : default;
        return new MeleeDefHist { Tick = seenTick, Stance = va.Stance, StanceStart = va.StanceStart, Knocked = now.Knocked, Rot = em.GetComponentData<LocalTransform>(ve).Rotation };
    }

    void Resolve(EntityManager em, ref MeleeBlob m, ref AttackDef d, Entity ae, Entity ve, MeleeActor a, uint tick, uint delay, MeleeDefHist seen, float3 seenPos)
    {
        var body = em.GetComponentData<MeleeBody>(ve);
        var vxf = em.GetComponentData<LocalTransform>(ve);
        var axf = em.GetComponentData<LocalTransform>(ae);
        // direction and defence as the attacker saw them (rewound); damage and impulses go to the victim now
        float3 away = seenPos - axf.Position; away.y = 0; away = math.normalizesafe(away, math.forward(axf.Rotation));
        bool hasActor = em.HasComponent<MeleeActor>(ve);
        var va = hasActor ? em.GetComponentData<MeleeActor>(ve) : default;
        byte result = MeleeResult.Hit, tier = d.Tier;
        uint st = seen.Tick;

        // defence counts if it was up at the tick the attacker saw OR is up now (favour the defender: a dodge or block the
        // victim pressed in its own timeline is never lost to the attacker's older view; agent default, DECISIONS)
        bool dodgeSeen = seen.Stance == MeleeStance.Dodge && st - seen.StanceStart >= m.DodgeIFrameBegin && st - seen.StanceStart < m.DodgeIFrameEnd;
        bool dodgeNow = va.Stance == MeleeStance.Dodge && tick - va.StanceStart >= m.DodgeIFrameBegin && tick - va.StanceStart < m.DodgeIFrameEnd;
        float3 awayNow = vxf.Position - axf.Position; awayNow.y = 0; awayNow = math.normalizesafe(awayNow, away);
        bool blockSeen = seen.Stance == MeleeStance.Block && math.dot(math.forward(seen.Rot), -away) >= m.BlockCos;
        bool blockNow = va.Stance == MeleeStance.Block && math.dot(math.forward(vxf.Rotation), -awayNow) >= m.BlockCos;
        if (hasActor && (dodgeSeen || dodgeNow))
        {
            result = MeleeResult.Dodged; Dodges++;
        }
        else if (hasActor && d.Blockable != 0 && (blockSeen || blockNow))
        {
            body.Poise -= d.PoiseDamage * m.BlockPoiseScale;
            body.Health -= d.Damage * m.BlockDamageScale;
            body.LastHitTick = tick;
            if (body.Poise <= 0f)
            {
                result = MeleeResult.GuardBreak; tier = HitTier.Stagger; body.Poise = m.PoiseMax * 0.5f;
                body.StunUntil = tick + 36; body.StunTier = HitTier.Stagger;
                va.Stance = 0;
            }
            else
            {
                result = MeleeResult.Blocked; Blocks++;
                body.StunUntil = math.max(body.StunUntil, tick + d.BlockStunTicks); body.StunTier = 255;
            }
            Push(em, ve, away * d.Knockback * 0.4f);
            if (body.Health <= 0f) { result = MeleeResult.GuardBreak; tier = HitTier.Knockdown; KnockDown(em, ve, ref body, ref d, away, tick); }
        }
        else
        {
            bool stunned = tick < body.StunUntil && body.StunTier != 255;
            if (stunned) tier = (byte)math.max((int)tier, (int)d.TierIfStunned);
            body.Health -= d.Damage;
            body.Poise -= d.PoiseDamage;
            body.LastHitTickPrev = body.LastHitTick;
            body.LastHitTick = tick;
            if (body.Poise <= 0f && tier < HitTier.Stagger) { tier = HitTier.Stagger; body.Poise = m.PoiseMax; }
            if (body.Health <= 0f) tier = HitTier.Knockdown;
            // two hits on one victim in one tick: a knockdown already written this tick is not downgraded
            bool keepKnockdown = body.StunTier == HitTier.Knockdown && body.LastHitTickPrev == tick && tier < HitTier.Knockdown;
            if (d.DownedOnly == 0 && !keepKnockdown)
            {
                body.StunUntil = tick + (uint)(tier == HitTier.Stagger ? math.max((int)d.StunTicks, 30) : d.StunTicks);
                body.StunTier = tier;
                float imp = tier == HitTier.Knockdown ? math.max(d.RagdollImpulse, 90f) : tier == HitTier.Stagger ? math.min(d.RagdollImpulse, 38f) : math.min(d.RagdollImpulse, 24f);
                var trig = em.GetComponentData<RagdollTrigger>(ve);
                float3 point = vxf.Position + new float3(0, 1.2f, 0);
                RagdollAuthoritySystem.Write(ref trig, TriggerKind.Hit, d.RagdollBody, away * imp + new float3(0, tier == HitTier.Knockdown ? imp * 0.3f : 0f, 0), point, tick);
                em.SetComponentData(ve, trig);
                Push(em, ve, away * d.Knockback);
            }
            if (hasActor) { va.Move = 0; va.Buffered = 0; va.Stance = 0; } // interrupted
            Hits++;
        }
        em.SetComponentData(ve, body);
        if (hasActor) em.SetComponentData(ve, va);

        // hit-stop: the attacker's move timeline waits
        if (result != MeleeResult.Dodged && a.Connected == 0)
        {
            a.Connected = 1;
            if (d.HitStopTicks > 0) { a.Start += d.HitStopTicks; a.HitListStart = a.Start; }
            em.SetComponentData(ae, a);
        }

        var net = em.GetComponentData<MeleeNet>(ve);
        net.Seq++; net.Move = a.Move; net.Result = result; net.Tier = tier; net.Tick = tick; net.Attacker = ae;
        em.SetComponentData(ve, net);
        EventLog.Write(World, tick, ve, "melee_" + MeleeResult.Names[result], MeleeMove.Names[a.Move],
            $"\"attacker\":\"{ae.Index}:{ae.Version}\",\"tier\":\"{HitTier.Names[tier]}\",\"health\":{body.Health:0.0},\"poise\":{body.Poise:0.0},\"rewind\":{delay}");
        MeleeScenario.OnServerEvent(ae, ve, a.Move, result, tier, tick, body.Health);
        if (Record) Recent.Add((ae, ve, result));
    }

    static void KnockDown(EntityManager em, Entity ve, ref MeleeBody body, ref AttackDef d, float3 away, uint tick)
    {
        body.StunUntil = tick + d.StunTicks; body.StunTier = HitTier.Knockdown;
        var trig = em.GetComponentData<RagdollTrigger>(ve);
        float imp = math.max(d.RagdollImpulse, 90f);
        RagdollAuthoritySystem.Write(ref trig, TriggerKind.Hit, RigDef.Chest, away * imp + new float3(0, imp * 0.3f, 0), em.GetComponentData<LocalTransform>(ve).Position + new float3(0, 1.2f, 0), tick);
        em.SetComponentData(ve, trig);
    }

    static void Push(EntityManager em, Entity ve, float3 v)
    {
        if (!em.HasComponent<KinematicCharacterBody>(ve)) return;
        var kb = em.GetComponentData<KinematicCharacterBody>(ve);
        kb.RelativeVelocity += v;
        em.SetComponentData(ve, kb);
    }
}

/// Server: the paired half of a stealth takedown (slice 11). The attacker's act (predicted by its owner, decided again on
/// the server by MeleeControlSystem) pins the victim into TakenDown; the victim dies at TakedownKill. Either side lost
/// (attacker knocked, victim gone or already busy) ends both.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
public partial class TakedownSystem : SystemBase
{
    [AutoStaticsCleanup]
    public static int Takedowns;

    protected override void OnUpdate()
    {
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt) || !nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        var em = EntityManager;
        var q = SystemAPI.QueryBuilder().WithAll<ThirdPersonCharacterControl>().Build();
        using var ents = q.ToEntityArray(Allocator.Temp);
        foreach (var e in ents)
        {
            var c = em.GetComponentData<ThirdPersonCharacterControl>(e);
            if (c.Act == CharAct.Takedown)
            {
                if (!CharAct.ActRunning(c, tick)) continue;
                var v = c.ActCar;
                bool ok = v != Entity.Null && em.Exists(v) && em.HasComponent<ThirdPersonCharacterControl>(v) && c.Knocked == 0
                    && (!em.HasComponent<MeleeBody>(e) || em.GetComponentData<MeleeBody>(e).Dead == 0);   // a dead or downed attacker lets go (Sol slice-11)
                if (!ok) { c.Act = CharAct.None; em.SetComponentData(e, c); continue; }
                var vc = em.GetComponentData<ThirdPersonCharacterControl>(v);
                if (vc.ActCar == e && vc.ActLen == 1 && vc.Act != CharAct.TakenDown) continue;   // done: the attacker finishes its clip
                if (vc.Act != CharAct.TakenDown || vc.ActCar != e)
                {
                    bool free = vc.Knocked == 0 && vc.Seated == 0 && !CharAct.Running(vc, tick) && em.GetComponentData<MeleeBody>(v).Dead == 0;
                    if (!free || tick - c.ActTick > CharAct.TakedownAlign) { c.Act = CharAct.None; em.SetComponentData(e, c); continue; }
                    vc.Act = CharAct.TakenDown; vc.ActTick = c.ActTick; vc.ActDir = c.ActDir; vc.ActCar = e; vc.ActLen = 0;
                    vc.ActPos = em.GetComponentData<LocalTransform>(v).Position; vc.Cover = 0; vc.WantCrouch = 0;
                    em.SetComponentData(v, vc);
                    Takedowns++;
                    EventLog.Write(World, tick, e, "takedown", "stealth", $"\"victim\":\"{v.Index}:{v.Version}\"");
                }
                else if (tick - c.ActTick >= CharAct.TakedownAlign + 4 && tick - c.ActTick < CharAct.TakedownKill
                         && math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, c.ActPos.xz) > 0.3f)
                {   // stuck on the way behind the victim: both let go now, not at the kill (Sol slice-12)
                    vc.Act = CharAct.None; em.SetComponentData(v, vc);
                    c.Act = CharAct.None; em.SetComponentData(e, c);
                }
                else if (tick - c.ActTick >= CharAct.TakedownKill && vc.ActLen == 0)
                {
                    var vp = em.GetComponentData<LocalTransform>(v).Position;
                    float3 ap = em.GetComponentData<LocalTransform>(e).Position;
                    bool aligned = math.distance(ap.xz, c.ActPos.xz) < 0.3f && math.abs(ap.y - vp.y) < 0.6f;   // blocked on the way: no kill
                    bool killed = aligned && GunServerSystem.Damage(em, e, v, 1000f, c.ActDir * 0.5f - new float3(0, 1, 0), vp + new float3(0, 1.5f, 0), tick, "takedown");
                    vc = em.GetComponentData<ThirdPersonCharacterControl>(v);
                    vc.Act = CharAct.None; vc.ActLen = (byte)(killed ? 1 : 0); em.SetComponentData(v, vc);
                    if (!killed) { c.Act = CharAct.None; em.SetComponentData(e, c); }
                }
            }
            else if (c.Act == CharAct.TakenDown && CharAct.ActRunning(c, tick))
            {
                var at = c.ActCar;
                bool held = at != Entity.Null && em.Exists(at) && em.HasComponent<ThirdPersonCharacterControl>(at)
                    && em.GetComponentData<ThirdPersonCharacterControl>(at) is var ac && ac.Act == CharAct.Takedown && ac.ActCar == e && ac.Knocked == 0;
                if (!held) { c.Act = CharAct.None; em.SetComponentData(e, c); }
            }
        }
    }
}

