using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;
using UnityEngine;
using ViceLife;

/// Headless Life scenario (-vice-test life: in-process server + 1 client, no bot). BS Brain budget 60 on the Vice town:
/// the player punches a pedestrian in view of others with its own fists (client CharInput Attack presses -> the real melee ->
/// witnesses -> heat -> stars on the client HUD), the police answer (beat cop, dispatched foot cops, a patrol car with its
/// siren that other drivers pull over for) and a cop's landed hit busts the player (police station respawn), the player walks into the gang's block (5 slots, 2 attack tokens, real melee
/// hits), then leaves town while the detective works the case file. NPC drivers on promoted cars run the Driver brain
/// through the car autopilot all along. Writes one JSON line (ViceArgs.Out) and quits.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(LifeGroup))]
public partial class LifeScenarioSystem : SystemBase
{
    public static bool Active => ViceArgs.Test == "life";
    float m_Start = -1;
    int m_Phase = -1;
    bool m_Done;
    int m_Frames, m_MaxLive, m_LaneSamples, m_LaneOff, m_PedNonLane, m_MaxStarsClient, m_CopTags, m_CopNear, m_GangEngaged, m_GangTokens;
    int m_PromotedDrivers, m_DriverTicks, m_SirenHeard, m_PoliceBusy;
    float m_MaxStars;
    float m_CopMin = 1e9f, m_DetStartDist = -1, m_DetMinArea = 1e9f, m_DetAreaStart = -1;
    float3 m_DetStart;
    // the crime: the player's own fists on a pedestrian (Attack presses through the client input path)
    Entity m_Victim; int m_Presses, m_PressTick, m_NidPlayer; float2 m_SentMove; int m_SentAttack = -1;
    // wanted -> chase: nearest patrol car with its siren on / foot cop to the player, drivers pulled over near a siren
    float m_PatrolMin = 1e9f, m_FootCopMin = 1e9f, m_PullOverDist = 1e9f;
    readonly HashSet<Entity> m_PulledOver = new();
    readonly Dictionary<Entity, float3> m_SirenStart = new(); float m_SirenTravel;   // police_car: a siren car that actually drives
    double m_BrainMs, m_PerceptionMs, m_TotalMs;
    readonly HashSet<int> m_GangAttackers = new();
    int m_Hits0;

    static readonly float3 Spawn = new(10f, 0.45f, 30f), GangSpot = new(160f, 0.45f, 62f), Away = new(-290f, 0.45f, -280f);

    protected override void OnCreate()
    {
        if (!Active) { Enabled = false; return; }
        RequireForUpdate<GameReady>(); RequireForUpdate<SimClock>();
    }

    protected override void OnUpdate()
    {
        if (m_Done) return;
        var em = EntityManager;
        if (m_Start < 0) m_Start = UnityEngine.Time.realtimeSinceStartup;
        float t = UnityEngine.Time.realtimeSinceStartup - m_Start - ViceArgs.Warmup;
        if (t < 0) return;
        Entity player = Entity.Null;
        int low = int.MaxValue;   // player 1 (lowest NetworkId) acts; with -vice-clients 2 the other client watches
        foreach (var (own, e) in SystemAPI.Query<RefRO<GhostOwner>>().WithAll<PlayerTag>().WithEntityAccess())
            if (own.ValueRO.NetworkId < low) { low = own.ValueRO.NetworkId; player = e; }
        if (player == Entity.Null || !em.HasComponent<Pid>(player)) return;
        m_NidPlayer = low;
        var single = SystemAPI.GetSingletonEntity<SimClock>();
        var clock = em.GetComponentData<SimClock>(single);

        int phase = t < PhaseGang ? 0 : t < PhaseAway ? 1 : 2;
        if (phase != m_Phase)
        {
            if (m_Phase < 0) em.SetComponentData(single, new Profile());   // cost counters from t = 0
            m_Phase = phase;
            var to = phase == 0 ? Spawn : phase == 1 ? GangSpot : Away;
            em.SetComponentData(player, LocalTransform.FromPositionRotation(to, quaternion.identity));
            var kb = em.GetComponentData<KinematicCharacterBody>(player); kb.RelativeVelocity = 0; em.SetComponentData(player, kb);
            Debug.Log($"[Vice] LIFE phase {phase} -> {to} live={BrainHost.Live} drivers={LifeBootSystem.Drivers}");
            if (phase == 0 && em.Exists(LifeBootSystem.Detective)) m_DetStart = em.GetComponentData<LocalTransform>(LifeBootSystem.Detective).Position;
        }

        // the crime: from t = 8 s the player runs up to a pedestrian that other pedestrians can see and punches it until
        // 3 hits landed (the client's CharInput Attack, the real melee; LifeOutSystem turns the hits into the crime)
        uint tick = SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick;
        if (phase == 0 && t > 8) Punch(em, player, tick);
        else Want(float2.zero);
        SendWant();

        // ---- samples every frame
        m_Frames++;
        m_MaxLive = math.max(m_MaxLive, BrainHost.Live);
        { var hb = em.GetBuffer<HeatRec>(single); int pid0 = em.GetComponentData<Pid>(player).Value; for (int i = 0; i < hb.Length; i++) if (hb[i].Offender == pid0) m_MaxStars = math.max(m_MaxStars, hb[i].Stars); }
        var pp = em.GetComponentData<LocalTransform>(player).Position;
        if (em.Exists(LifeBootSystem.Cop))
        {
            var cp = em.GetComponentData<LocalTransform>(LifeBootSystem.Cop).Position;
            if (phase == 0 && t > 15) { float d = math.distance(cp.xz, pp.xz); m_CopMin = math.min(m_CopMin, d); if (d < 3f) m_CopNear++; }
            if (em.GetComponentData<BrainSlot>(LifeBootSystem.Cop).StateTag != 0) m_CopTags++;
        }
        if (phase == 0) Chase(em, pp, t);
        if (m_Frames % 30 == 0)
        {
            // pedestrians walking their pavement lane stay on it; count brains that left the lane (fleeing, reporting, looking)
            foreach (var (cmd, xf, w, e) in SystemAPI.Query<RefRO<MoveCmd>, RefRO<LocalTransform>, RefRO<PedWalker>>().WithAll<Promoted>().WithNone<LifeNpc>().WithEntityAccess())
            {
                if (cmd.ValueRO.Mode == MoveMode.Lane)
                {
                    var p = xf.ValueRO.Position; int b = Lanes.BlockOf(p);
                    Lanes.PedPose(b, Lanes.Project(b, p, Lanes.PedOffset, Lanes.PedCorner), out var q, out _);
                    m_LaneSamples++; if (math.distance(q.xz, p.xz) > 3f) m_LaneOff++;
                }
                else m_PedNonLane++;
            }
            foreach (var (slot, _) in SystemAPI.Query<RefRO<BrainSlot>, RefRO<DriverOf>>().WithAll<Promoted>()) { m_PromotedDrivers++; if (slot.ValueRO.StateTag != 0) m_DriverTicks++; }
            // game loop: other drivers hear police sirens (Siren fact), police drivers act on Dest / ChaseT
            foreach (var df in SystemAPI.Query<RefRO<DriveFacts>>()) if (df.ValueRO.Siren != 0) m_SirenHeard++;
            foreach (var (slot, ap) in SystemAPI.Query<RefRO<BrainSlot>, RefRO<Autopilot>>().WithAll<Promoted, DriverOf>()) if (ap.ValueRO.On != 0 && slot.ValueRO.StateTag != 0) m_PoliceBusy++;
            var groups = em.GetBuffer<GroupRec>(single);
            for (int i = 0; i < groups.Length; i++) if (groups[i].Target != Entity.Null) m_GangEngaged++;
            foreach (var g in LifeBootSystem.Gang)
                if (em.Exists(g) && em.GetComponentData<SlotFact>(g).MyTurn != 0) m_GangTokens++;
            foreach (var w in ClientWanted()) m_MaxStarsClient = math.max(m_MaxStarsClient, w);
            if (m_DetAreaStart < 0 && em.GetBuffer<AreaCell>(single).Length > 0) m_DetAreaStart = AreaDist(em, single, m_DetStart);
            if (m_DetAreaStart >= 0 && em.Exists(LifeBootSystem.Detective))
                m_DetMinArea = math.min(m_DetMinArea, AreaDist(em, single, em.GetComponentData<LocalTransform>(LifeBootSystem.Detective).Position));
        }
        foreach (var g in LifeBootSystem.Gang)
            if (em.Exists(g) && em.GetComponentData<MeleeActor>(g).Move != 0) m_GangAttackers.Add(g.Index);

        var prof = em.GetComponentData<Profile>(single);
        m_BrainMs = prof.BrainMs; m_PerceptionMs = prof.PerceptionMs;
        m_TotalMs = prof.GridMs + prof.PerceptionMs + prof.HearingMs + prof.PromoteMs + prof.BrainMs + prof.ActionMs + prof.DataMs;

        if (t > PhaseEnd) Finish(em, single, player);
    }

    const float PhaseGang = 45, PhaseAway = 80, PhaseEnd = 115;

    /// Server director of the player's fists: walk at the victim (world XZ move), stop in reach and press Attack.
    void Punch(EntityManager em, Entity player, uint tick)
    {
        var pp = em.GetComponentData<LocalTransform>(player).Position;
        if (LifeOutSystem.PlayerLanded >= 3 || em.GetComponentData<PlayerSeat>(player).Car != Entity.Null || em.GetComponentData<PlayerFate>(player).Kind != 0) { Want(float2.zero); return; }
        if (m_Victim == Entity.Null || !em.Exists(m_Victim) || em.GetComponentData<MeleeBody>(m_Victim).Dead != 0) m_Victim = PickVictim(em, pp);
        if (m_Victim == Entity.Null) { Want(float2.zero); return; }
        var vp = em.GetComponentData<LocalTransform>(m_Victim).Position;
        var d = (vp - pp).xz; float dist = math.length(d);
        if (dist > 1.1f) { Want(d / dist, dist > 4f); return; }
        Want(float2.zero);
        if (em.GetComponentData<MeleeActor>(player).Move == 0 && tick - (uint)m_PressTick > 24)
        {
            // the player faces its last move (toward the victim); the press goes out as the client's CharInput Attack
            m_Presses++; m_PressTick = (int)tick;
            Debug.Log($"[Vice] LIFE punch {m_Presses} at {dist:0.0} m, t={UnityEngine.Time.realtimeSinceStartup - m_Start - ViceArgs.Warmup:0.0} (landed so far {LifeOutSystem.PlayerLanded})");
        }
    }

    /// A pedestrian (not a Life NPC) within 60 m with the most other pedestrians within 20 m of it (witnesses), away from the
    /// beat cop (a cop in arm's reach busts the player before any patrol car is on its way).
    Entity PickVictim(EntityManager em, float3 pp)
    {
        var peds = new List<(Entity e, float3 p)>();
        foreach (var (xf, body, e) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<MeleeBody>>().WithAll<PedWalker, Pid>().WithNone<LifeNpc, PlayerTag>().WithEntityAccess())
            if (body.ValueRO.Dead == 0) peds.Add((e, xf.ValueRO.Position));
        Entity best = Entity.Null; float bs = float.MinValue;
        bool cop = em.Exists(LifeBootSystem.Cop); float3 cp = cop ? em.GetComponentData<LocalTransform>(LifeBootSystem.Cop).Position : default;
        foreach (var (e, p) in peds)
        {
            float d = math.distance(p.xz, pp.xz);
            if (d > 60f || (cop && math.distance(p.xz, cp.xz) < 40f)) continue;
            int near = 0; foreach (var (o, q) in peds) if (o != e && math.distance(p.xz, q.xz) < 20f) near++;
            float score = near * 10f - d;
            if (score > bs) { bs = score; best = e; }
        }
        if (best != Entity.Null) Debug.Log($"[Vice] LIFE victim {best} {math.distance(em.GetComponentData<LocalTransform>(best).Position.xz, pp.xz):0.0} m away, {peds.Count} pedestrians");
        return best;
    }

    void Want(float2 move, bool sprint = false) { m_SentMove = move; m_SentSprint = (byte)(sprint ? 1 : 0); }
    byte m_SentSprint, m_LastSprint = 255;

    /// The wanted input to the player's client (MeleeWantRpc, applied by MeleeScenarioInputSystem) when it changes.
    float2 m_LastMove = new(float.NaN, 0);
    void SendWant()
    {
        if (math.all(m_SentMove == m_LastMove) && m_SentAttack == m_Presses && m_SentSprint == m_LastSprint) return;
        var em = EntityManager;
        Entity conn = Entity.Null;
        foreach (var (nid, c) in SystemAPI.Query<RefRO<NetworkId>>().WithAll<NetworkStreamInGame>().WithEntityAccess())
            if (nid.ValueRO.Value == m_NidPlayer) { conn = c; break; }   // the acting player's client
        if (conn == Entity.Null) return;
        var r = em.CreateEntity();
        em.AddComponentData(r, new MeleeWantRpc { Move = m_SentMove, Sprint = m_SentSprint, Attack = m_Presses });
        em.AddComponentData(r, new SendRpcCommandRequest { TargetConnection = conn });
        m_LastMove = m_SentMove; m_SentAttack = m_Presses; m_LastSprint = m_SentSprint;
    }

    /// Wanted -> chase samples: the nearest patrol car with its siren on and foot cop to the player; other drivers whose
    /// car is within 30 m of a siren and whose brain ordered the car to pull over.
    void Chase(EntityManager em, float3 pp, float t)
    {
        bool car0 = m_PatrolMin < 15f, foot0 = m_FootCopMin < 3f, pull0 = m_PulledOver.Count > 0;
        foreach (var kv in PoliceDispatchSystem.Cars)
        {
            var car = kv.Key;
            if (!em.Exists(car) || !em.HasComponent<ViceLife.Car>(car) || em.GetComponentData<ViceLife.Car>(car).Siren == 0) continue;
            var cp = em.GetComponentData<LocalTransform>(car).Position;
            m_PatrolMin = math.min(m_PatrolMin, math.distance(cp.xz, pp.xz));
            if (!m_SirenStart.TryGetValue(car, out var c0)) m_SirenStart[car] = c0 = cp;
            m_SirenTravel = math.max(m_SirenTravel, math.distance(cp.xz, c0.xz));
            foreach (var (drv, e) in SystemAPI.Query<RefRO<DriverOf>>().WithEntityAccess())
            {
                var other = drv.ValueRO.Car;
                if (other == car || PoliceDispatchSystem.Cars.ContainsKey(other) || !em.Exists(other) || !em.HasComponent<AutoPilot>(other)) continue;
                float d = math.distance(em.GetComponentData<LocalTransform>(other).Position.xz, cp.xz);
                if (d < 30f && em.GetComponentData<AutoPilot>(other).Order == (byte)DriveMode.PullOver) { m_PulledOver.Add(e); m_PullOverDist = math.min(m_PullOverDist, d); }
            }
        }
        foreach (var cop in PoliceDispatchSystem.Cops) FootCop(em, cop, pp);
        FootCop(em, LifeBootSystem.Cop, pp);
        if (!car0 && m_PatrolMin < 15f) Debug.Log($"[Vice] LIFE patrol car {m_PatrolMin:0.0} m from the player at t={t:0.0}");
        if (!foot0 && m_FootCopMin < 3f) Debug.Log($"[Vice] LIFE foot cop {m_FootCopMin:0.0} m from the player at t={t:0.0}");
        if (!pull0 && m_PulledOver.Count > 0) Debug.Log($"[Vice] LIFE a driver pulls over {m_PullOverDist:0.0} m from a siren at t={t:0.0}");
    }

    void FootCop(EntityManager em, Entity cop, float3 pp)
    {
        if (cop == Entity.Null || !em.Exists(cop) || !em.HasComponent<LocalTransform>(cop)) return;
        m_FootCopMin = math.min(m_FootCopMin, math.distance(em.GetComponentData<LocalTransform>(cop).Position.xz, pp.xz));
    }

    static float AreaDist(EntityManager em, Entity single, float3 p)
    {
        var areas = em.GetBuffer<AreaCell>(single);
        float best = 1e9f;   // nearest case-file area (the detective's pick weighs p against distance)
        for (int i = 0; i < areas.Length; i++) best = math.min(best, math.distance(areas[i].Center.xz, p.xz));
        return best;
    }

    static List<int> ClientWanted()
    {
        var r = new List<int>();
        foreach (var w in World.All)
        {
            if (!w.IsClient()) continue;
            using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Wanted>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
            using var ws = q.ToComponentDataArray<Wanted>(Allocator.Temp);
            foreach (var x in ws) r.Add(x.Stars);
        }
        return r;
    }

    void Finish(EntityManager em, Entity single, Entity player)
    {
        m_Done = true;
        var heat = em.GetBuffer<HeatRec>(single);
        float stars = m_MaxStars;
        int evidence = em.GetBuffer<Evidence>(single).Length, gossip = em.GetBuffer<Gossip>(single).Length, areas = em.GetBuffer<AreaCell>(single).Length;
        float detMoved = em.Exists(LifeBootSystem.Detective) ? math.distance(em.GetComponentData<LocalTransform>(LifeBootSystem.Detective).Position.xz, m_DetStart.xz) : 0;
        float laneOffFrac = m_LaneSamples > 0 ? (float)m_LaneOff / m_LaneSamples : 1;
        double perFrame = m_TotalMs / math.max(1, m_Frames);
        var ci = CultureInfo.InvariantCulture;
        var checks = new List<(string name, bool ok, string val)>
        {
            ("budget", m_MaxLive <= ViceArgs.Life && m_MaxLive >= 20, $"{m_MaxLive}/{ViceArgs.Life}"),
            ("ped_lane_off_frac", laneOffFrac < 0.1f && m_LaneSamples > 50, laneOffFrac.ToString("0.000", ci)),
            ("witness_stars_server", stars >= 1, stars.ToString("0", ci)),
            ("stars_on_client_hud", m_MaxStarsClient >= 1, $"{m_MaxStarsClient}"),
            ("evidence_gossip", evidence > 0 && gossip > 0, $"{evidence}/{gossip}"),
            ("cop_chased", m_CopTags > 0 && m_CopMin < 3f, m_CopMin.ToString("0.0", ci)),
            ("gang_engaged", m_GangEngaged > 0 && m_GangTokens > 0, $"{m_GangEngaged}/{m_GangTokens}"),
            ("gang_melee", m_GangAttackers.Count >= 2 && LifeOutSystem.GroupLanded >= 1, $"{m_GangAttackers.Count} attackers, {LifeOutSystem.GroupLanded} gang hits landed; all NPC presses {LifeAttackSystem.Presses}, landed {LifeAttackSystem.Landed}"),
            ("detective_works_case", areas > 0 && detMoved > 15f && m_DetMinArea < 30f, $"{detMoved:0} m, area {m_DetAreaStart:0}->{m_DetMinArea:0} m"),
            ("drivers", LifeBootSystem.Drivers >= 10 && m_PromotedDrivers > 0, $"{LifeBootSystem.Drivers} drivers, {LifeOutSystem.DriveOrders} orders, {LifeOutSystem.DriveAcks} acks"),
            ("wanted_chase", LifeOutSystem.PlayerLanded >= 3 && stars >= 1 && m_MaxStarsClient >= 1 && m_FootCopMin < 3f && m_PulledOver.Count >= 1 && GameLoopRules.Busts >= 1,
                $"{LifeOutSystem.PlayerLanded} hits landed ({m_Presses} presses), stars {stars:0}/{m_MaxStarsClient} server/client, patrol car {m_PatrolMin:0.0} m, foot cop {m_FootCopMin:0.0} m, {m_PulledOver.Count} pulled over (nearest {m_PullOverDist:0.0} m from a siren), {GameLoopRules.Busts} busts"),
            // split out of wanted_chase (night train 2026-12-10): on main after the car port the dispatched patrol car never
            // closes in before the foot cop busts the player (min distance = its pick distance, ~31 m); open product finding
            ("patrol_car_closes", m_PatrolMin < 15f, $"nearest siren car {m_PatrolMin:0.0} m"),
            ("police_foot", PoliceDispatchSystem.FootSpawned >= 1, $"{PoliceDispatchSystem.FootSpawned} spawned (max alive {PoliceDispatchSystem.MaxCopsAlive}), {PoliceDispatchSystem.BailOuts} bailed out, {PoliceDispatchSystem.Calls} calls, {GameLoopRules.Busts} busts"),
            ("police_car", PoliceDispatchSystem.CarsMade >= 1 && m_PoliceBusy > 0 && m_SirenTravel > 10f, $"{PoliceDispatchSystem.CarsMade} cars (max {PoliceDispatchSystem.MaxCarsAlive}), busy samples {m_PoliceBusy}, siren heard {m_SirenHeard}, siren car travelled {m_SirenTravel:0.0} m"),
            ("life_ms_per_frame", perFrame < 4.0, perFrame.ToString("0.00", ci)),
            ("invariants", ViceRun.InvariantFailures == 0, $"{ViceRun.InvariantFailures}"),
        };
        bool ok = checks.TrueForAll(c => c.ok);
        var sb = new System.Text.StringBuilder("{\"test\":\"life\",\"checks\":[");
        for (int i = 0; i < checks.Count; i++) sb.Append(i > 0 ? "," : "").Append($"{{\"name\":\"{checks[i].name}\",\"ok\":{(checks[i].ok ? "true" : "false")},\"value\":\"{checks[i].val}\"}}");
        sb.Append($"],\"frames\":{m_Frames},\"brainMsPerFrame\":{(m_BrainMs / math.max(1, m_Frames)).ToString("0.000", ci)},\"perceptionMsPerFrame\":{(m_PerceptionMs / math.max(1, m_Frames)).ToString("0.000", ci)}");
        sb.Append($",\"lifeMsPerFrame\":{perFrame.ToString("0.000", ci)},\"crimes\":{LifeOutSystem.Crimes},\"pedsOffLane\":{m_PedNonLane},\"copNearFrames\":{m_CopNear},\"driverBusy\":{m_DriverTicks}");
        sb.Append($",\"result\":\"{(ok ? "pass" : "fail")}\"}}");
        var json = sb.ToString();
        Debug.Log("[Vice] LIFE " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ViceArgs.Out))); File.WriteAllText(ViceArgs.Out, json); }
        ViceRun.Quit(ok ? 0 : 1);
    }
}
