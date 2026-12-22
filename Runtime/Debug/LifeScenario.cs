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
/// the player commits fights in view of pedestrians (witnesses -> heat -> stars on the client HUD), the beat cop chases and
/// takes the player down with the real melee, the player walks into the gang's block (5 slots, 2 attack tokens, real melee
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
    int m_CrimeN; float m_NextCrime;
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
        foreach (var (_, e) in SystemAPI.Query<RefRO<PlayerTag>>().WithEntityAccess()) player = e;
        if (player == Entity.Null || !em.HasComponent<Pid>(player)) return;
        var single = SystemAPI.GetSingletonEntity<SimClock>();
        var clock = em.GetComponentData<SimClock>(single);

        int phase = t < 45 ? 0 : t < 80 ? 1 : 2;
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

        // the crime: fights in view of the spawn block's pedestrians (3 incidents, 1.5 s apart, from t = 15 s)
        if (phase == 0 && t > 15 && m_CrimeN < 3 && t >= m_NextCrime)
        {
            LifeOutSystem.Commit(em, player, NoiseKind.Fight, 18f);
            m_CrimeN++; m_NextCrime = t + 1.5f;
            Debug.Log($"[Vice] LIFE crime {m_CrimeN} at t={t:0.0}");
        }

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

        if (t > 115) Finish(em, single, player);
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
            ("police_foot", PoliceDispatchSystem.FootSpawned >= 1, $"{PoliceDispatchSystem.FootSpawned} spawned (max alive {PoliceDispatchSystem.MaxCopsAlive}), {PoliceDispatchSystem.BailOuts} bailed out, {PoliceDispatchSystem.Calls} calls, {GameLoopRules.Busts} busts"),
            ("police_car", PoliceDispatchSystem.CarsMade >= 1 && m_PoliceBusy > 0, $"{PoliceDispatchSystem.CarsMade} cars (max {PoliceDispatchSystem.MaxCarsAlive}), busy samples {m_PoliceBusy}, siren heard {m_SirenHeard}"),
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
