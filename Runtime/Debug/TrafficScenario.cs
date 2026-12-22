using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Unity.CharacterController;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Headless traffic scenario (-vice-test traffic: in-process server + 1 client, no bot). The town streams through the
/// splitter's sections, 350 rows run on the lane graph, and the server teleports the player to a new sidewalk every
/// 25 s so cars are promoted near it and demoted behind it. Checks after the run: every row alive on a lane, promotions
/// and demotions happened, autopilot cars stay on their lanes and on the ground, no red-light runs, no gridlock, the
/// player never fell through the streamed ground. Writes one JSON line (ViceArgs.Out) and quits.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(TrafficSystem))]
public partial class TrafficScenarioSystem : SystemBase
{
    public static bool Active => ViceArgs.Test == "traffic";
    [NoAutoStaticsCleanup]
    static readonly float3[] k_Spots =
    {
        // west sidewalks (block's west kerb + 1.5 m), clear of the cut slab corners
        new(10f, 0.45f, 30f),       // centre (spawn block)
        new(-290f, 0.45f, -280f),   // next to the roundabout
        new(310f, 0.45f, 175f),
        new(-140f, 0.45f, 330f),
        new(160f, 0.45f, -420f),
        new(-440f, 0.45f, 60f),
    };
    const float HopSeconds = 25f;

    float m_Start = -1;
    int m_Hop = -1;
    bool m_Done;
    double m_StepMsSum; int m_StepN; double m_StepMsMax;
    int m_Fallen, m_PlayerFell, m_Samples, m_OffLane;
    float m_MaxWait;
    readonly HashSet<Entity> m_FallenSeen = new();

    protected override void OnCreate()
    {
        if (!Active) { Enabled = false; return; }
        RequireForUpdate<GameReady>();
    }

    protected override void OnUpdate()
    {
        if (m_Done) return;
        var em = EntityManager;
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        uint tick = nt.ServerTick.TickIndexForValidTick;
        if (m_Start < 0) m_Start = UnityEngine.Time.realtimeSinceStartup;
        float t = UnityEngine.Time.realtimeSinceStartup - m_Start - ViceArgs.Warmup;
        if (t < 0) return;
        var traffic = World.GetExistingSystemManaged<TrafficSystem>();
        if (traffic?.Sim == null) return;

        Entity player = Entity.Null;
        foreach (var (_, e) in SystemAPI.Query<RefRO<PlayerTag>>().WithEntityAccess()) player = e;
        if (player == Entity.Null) return;

        int hop = (int)(t / HopSeconds);
        if (hop != m_Hop && hop < k_Spots.Length)
        {
            m_Hop = hop;
            var xf = LocalTransform.FromPositionRotation(k_Spots[hop], quaternion.identity);
            em.SetComponentData(player, xf);
            var kb = em.GetComponentData<KinematicCharacterBody>(player); kb.RelativeVelocity = 0; em.SetComponentData(player, kb);
            Debug.Log($"[Vice] TRAFFIC hop {hop} -> {k_Spots[hop]} promoted={traffic.Promoter.Cars.Count}");
        }

        if (tick % TrafficSystem.StepTicks == 0)
        {
            m_StepMsSum += TrafficSystem.StepMs; m_StepN++; m_StepMsMax = math.max(m_StepMsMax, TrafficSystem.StepMs);
        }
        if (tick % 30 == 0)
        {
            m_Samples++;
            var pp = em.GetComponentData<LocalTransform>(player).Position;
            if (pp.y < -2f) m_PlayerFell++;
            foreach (var (xf, e) in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<AutoPilot>().WithEntityAccess())
                if (xf.ValueRO.Position.y < -2f && m_FallenSeen.Add(e)) m_Fallen++;
            var rows = traffic.Sim.Rows;
            for (int i = 0; i < rows.Length; i++) { m_MaxWait = math.max(m_MaxWait, rows[i].Wait); if (rows[i].Lane < 0 && rows[i].Spot < 0) m_OffLane++; }
        }

        if (t > HopSeconds * k_Spots.Length) Finish();
    }

    void Finish()
    {
        m_Done = true;
        var traffic = World.GetExistingSystemManaged<TrafficSystem>();
        var pr = traffic.Promoter;
        var st = traffic.Sim.SumStats();
        float lat = pr.TrackLatN > 0 ? pr.TrackLatSum / pr.TrackLatN : 0;
        float offFrac = pr.TrackLatN > 0 ? (float)pr.TrackOff / pr.TrackLatN : 0;
        float simSeconds = traffic.Sim.Time;
        float keysPerRowSecond = TrafficSystem.Keyframes / math.max(1f, traffic.Sim.Rows.Length * simSeconds);
        float demJump = 0; foreach (var j in pr.DemoteJump) demJump = math.max(demJump, j);
        var checks = new List<(string name, bool ok, string val)>
        {
            ("rows", m_OffLane == 0 && traffic.Sim.Rows.Length == ViceArgs.Traffic, $"{traffic.Sim.Rows.Length}"),
            ("promotions", pr.Promotions >= 20, $"{pr.Promotions}"),
            ("demotions", pr.Demotions >= 10, $"{pr.Demotions}"),
            ("autopilot_lateral_mean_m", lat < 0.5f, lat.ToString("0.00", CultureInfo.InvariantCulture)),
            ("autopilot_off_lane_frac", offFrac < 0.02f, offFrac.ToString("0.000", CultureInfo.InvariantCulture)),
            ("promoted_fallen", m_Fallen == 0, $"{m_Fallen}"),
            ("red_runs", st.RedRuns + pr.RedRuns == 0, $"{st.RedRuns + pr.RedRuns}"),
            ("max_wait_s", m_MaxWait < 180f, m_MaxWait.ToString("0", CultureInfo.InvariantCulture)),
            ("player_fell", m_PlayerFell == 0, $"{m_PlayerFell}"),
            ("invariants", ViceRun.InvariantFailures == 0, $"{ViceRun.InvariantFailures}"),
        };
        bool ok = checks.TrueForAll(c => c.ok);
        var ci = CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder("{\"test\":\"traffic\",\"checks\":[");
        for (int i = 0; i < checks.Count; i++) sb.Append(i > 0 ? "," : "").Append($"{{\"name\":\"{checks[i].name}\",\"ok\":{(checks[i].ok ? "true" : "false")},\"value\":\"{checks[i].val}\"}}");
        sb.Append($"],\"simSeconds\":{simSeconds.ToString("0", ci)},\"keyframesPerRowSecond\":{keysPerRowSecond.ToString("0.000", ci)},\"stepMsAvg\":{(m_StepMsSum / math.max(1, m_StepN)).ToString("0.000", ci)},\"stepMsMax\":{m_StepMsMax.ToString("0.000", ci)}");
        sb.Append($",\"held\":{pr.Held},\"farDemotes\":{pr.FarDemotes},\"released\":{pr.Released},\"clearance\":{st.Clearance + pr.Clearance},\"demoteJumpMaxM\":{demJump.ToString("0.00", ci)},\"laneChanges\":{st.LaneChanges},\"parked\":{st.Parked},\"meanSpeed\":{(st.VCount > 0 ? st.VSum / st.VCount : 0).ToString("0.0", ci)}");
        sb.Append($",\"result\":\"{(ok ? "pass" : "fail")}\"}}");
        var json = sb.ToString();
        Debug.Log("[Vice] TRAFFIC " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ViceArgs.Out))); File.WriteAllText(ViceArgs.Out, json); }
        ViceRun.Quit(ok ? 0 : 1);
    }
}
