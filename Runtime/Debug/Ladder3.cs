using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Ladder rung 3 (in-process server + N clients, -vice-test ladder3 -vice-clients N -vice-bot 1 -vice-duration S).
/// Each client publishes, at exact ticks, the state it derived from replication: every relevant traffic/ped row's lane
/// position at its interpolation tick (quantised to 1 cm) and its own predicted player position at its server tick.
/// The server side recomputes the same values from its own state for the same ghost ids and ticks and compares them.
/// Rows must match to the cm (a 1 cm difference is float rounding at a .5 cm edge and is counted apart); the predicted
/// player must be within 0.25 m at p95.
public static partial class Ladder3
{
    public struct ClientSample { public string World; public uint Tick; public Dictionary<int, int3> Rows; public uint PlayerTick; public int PlayerGhost; public float3 PlayerPos; }
    [AutoStaticsCleanup]
    public static readonly List<ClientSample> Pending = new();
    [AutoStaticsCleanup]
    public static long RowCompared, RowMismatch, RowOff1cm, PlayerCompared;
    [AutoStaticsCleanup]
    public static readonly List<float> PlayerErr = new();
    [AutoStaticsCleanup]
    public static int Clients;
    [AutoStaticsCleanup]
    static bool s_Done;
    [AutoStaticsCleanup]
    static float s_Start = -1;

    public static int3 Q(float3 p) => (int3)math.round(p * 100f);

    public static void Finish()
    {
        if (s_Done) return;
        s_Done = true;
        PlayerErr.Sort();
        float p95 = PlayerErr.Count > 0 ? PlayerErr[(int)math.min(PlayerErr.Count - 1, PlayerErr.Count * 0.95f)] : -1;
        bool pass = Clients == ViceArgs.Clients && RowCompared > 1000 && RowMismatch == 0 && PlayerCompared > 100 && p95 >= 0 && p95 < 0.25f && ViceRun.InvariantFailures == 0;
        var ci = CultureInfo.InvariantCulture;
        var json = $"{{\"rung\":3,\"result\":\"{(pass ? "pass" : "fail")}\",\"clients\":{Clients},\"rowCompared\":{RowCompared},\"rowMismatch\":{RowMismatch},\"rowOff1cm\":{RowOff1cm},\"playerCompared\":{PlayerCompared},\"playerErrP95\":{p95.ToString("0.0000", ci)},\"invariantFailures\":{ViceRun.InvariantFailures},\"invariantChecks\":{InvariantSystem.Checks}}}";
        Debug.Log("[Vice] LADDER3 " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ViceArgs.Out))); File.WriteAllText(ViceArgs.Out, json); }
        ViceRun.Quit(pass ? 0 : 1);
    }

    public static bool Active => ViceBootstrap.ActiveRole == "inproc" && (ViceArgs.Test == "ladder3" || ViceArgs.Test == "charnet");   // charnet: player error only (no Duration finish)
    public static void Tick(float now)
    {
        if (s_Start < 0) s_Start = now;
        if (ViceArgs.Duration > 0 && now - s_Start > ViceArgs.Duration + ViceArgs.Warmup) Finish();
    }
}

[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class Ladder3ClientSystem : SystemBase
{
    protected override void OnCreate() { if (!Ladder3.Active || World.IsServer()) Enabled = false; }

    protected override void OnUpdate()
    {
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.InterpolationTick.IsValid || !nt.ServerTick.IsValid) return;
        uint itick = nt.InterpolationTick.TickIndexForValidTick;
        var s = new Ladder3.ClientSample { World = World.Name, Tick = itick, Rows = new Dictionary<int, int3>() };
        foreach (var (r, gi) in SystemAPI.Query<RefRO<TrafficRow>, RefRO<GhostInstance>>())
        {
            TrafficGraph.CarPose(r.ValueRO, itick, out var p, out _, out _);
            s.Rows[gi.ValueRO.ghostId] = Ladder3.Q(p);
        }
        foreach (var (r, gi) in SystemAPI.Query<RefRO<PedRow>, RefRO<GhostInstance>>())
        {
            Lanes.PedPose(r.ValueRO.Block, Lanes.S(r.ValueRO.S0, r.ValueRO.Tick0, r.ValueRO.Speed, itick), out var p, out _);
            s.Rows[gi.ValueRO.ghostId] = Ladder3.Q(p);
        }
        if (!nt.IsPartialTick)
            foreach (var (xf, gi) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<GhostInstance>>().WithAll<PlayerTag, GhostOwnerIsLocal>())
            {
                s.PlayerTick = nt.ServerTick.TickIndexForValidTick; s.PlayerGhost = gi.ValueRO.ghostId; s.PlayerPos = xf.ValueRO.Position;
            }
        Ladder3.Pending.Add(s);
    }
}

[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup), OrderLast = true)]
public partial class Ladder3ServerSystem : SystemBase
{
    readonly Dictionary<int, Queue<(uint tick, float3 pos)>> m_PlayerHist = new();
    readonly HashSet<string> m_Clients = new();
    readonly Dictionary<int, (float4 data, uint changed)> m_RowChange = new();
    readonly List<(int ghost, uint tick, float3 pos)> m_PlayerWait = new(); // client predicted ticks run ahead of the server

    protected override void OnCreate() { if (!Ladder3.Active) Enabled = false; RequireForUpdate<GameReady>(); }

    protected override void OnUpdate()
    {
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        foreach (var (xf, gi) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<GhostInstance>>().WithAll<PlayerTag>())
        {
            if (!m_PlayerHist.TryGetValue(gi.ValueRO.ghostId, out var q)) m_PlayerHist[gi.ValueRO.ghostId] = q = new Queue<(uint, float3)>();
            q.Enqueue((tick, xf.ValueRO.Position));
            while (q.Count > 256) q.Dequeue();
        }
        var rows = new Dictionary<int, (byte kind, ushort block, short next, float s0, uint t0, float speed)>();
        foreach (var (r, gi) in SystemAPI.Query<RefRO<TrafficRow>, RefRO<GhostInstance>>())
            rows[gi.ValueRO.ghostId] = (ViceKinds.Traffic, r.ValueRO.Lane, r.ValueRO.Next, r.ValueRO.S0, r.ValueRO.Tick0, r.ValueRO.Speed);
        foreach (var (r, gi) in SystemAPI.Query<RefRO<PedRow>, RefRO<GhostInstance>>())
            rows[gi.ValueRO.ghostId] = (ViceKinds.PedRow, r.ValueRO.Block, (short)0, r.ValueRO.S0, r.ValueRO.Tick0, r.ValueRO.Speed);

        foreach (var kv in rows)
        {
            var d = new float4(kv.Value.block + (kv.Value.next + 1) * 1000f, kv.Value.s0, kv.Value.t0, kv.Value.speed);
            if (!m_RowChange.TryGetValue(kv.Key, out var c) || !c.data.Equals(d)) m_RowChange[kv.Key] = (d, tick);
        }
        bool measuring = UnityEngine.Time.realtimeSinceStartup > ViceArgs.Warmup;
        foreach (var s in Ladder3.Pending)
        {
            m_Clients.Add(s.World);
            if (!measuring) continue;
            foreach (var kv in s.Rows)
            {
                if (!rows.TryGetValue(kv.Key, out var r)) continue; // destroyed on the server
                if (tick - m_RowChange[kv.Key].changed < 30) continue; // rewritten recently: the client may still hold the old row
                // the server row may have been rewritten (promotion/respawn) after the client's copy: compare only same data
                float3 p;
                if (r.kind == ViceKinds.Traffic) TrafficGraph.CarPose(new TrafficRow { Lane = r.block, Next = r.next, S0 = Quant(r.s0), Tick0 = r.t0, Speed = Quant(r.speed) }, s.Tick, out p, out _, out _);
                else Lanes.PedPose(r.block, Lanes.S(Quant(r.s0), r.t0, Quant(r.speed), s.Tick), out p, out _);
                Ladder3.RowCompared++;
                var dq = math.abs(Ladder3.Q(p) - kv.Value);
                if (math.cmax(dq) == 1) { Ladder3.RowOff1cm++; continue; } // float rounding of the dequantised S0 at a .5 cm edge
                if (math.cmax(dq) > 1)
                {
                    Ladder3.RowMismatch++;
                    if (Ladder3.RowMismatch <= 5) Debug.LogError($"[Vice] LADDER3 row mismatch ghost {kv.Key} tick {s.Tick} client {kv.Value} server {Ladder3.Q(p)}");
                }
            }
            if (s.PlayerTick != 0) m_PlayerWait.Add((s.PlayerGhost, s.PlayerTick, s.PlayerPos));
        }
        for (int i = m_PlayerWait.Count - 1; i >= 0; i--)
        {
            var w = m_PlayerWait[i];
            if ((int)(tick - w.tick) < 0) continue; // the server has not simulated that tick yet
            if (m_PlayerHist.TryGetValue(w.ghost, out var hist))
                foreach (var h in hist)
                    if (h.tick == w.tick) { Ladder3.PlayerCompared++; Ladder3.PlayerErr.Add(math.distance(h.pos, w.pos)); break; }
            m_PlayerWait.RemoveAt(i);
        }
        Ladder3.Pending.Clear();
        Ladder3.Clients = m_Clients.Count;
        Ladder3.Tick(UnityEngine.Time.realtimeSinceStartup);
    }

    // the client sees the replicated values: GhostField(Quantization = 100)
    static float Quant(float v) => math.round(v * 100f) * (1f / 100f);
}
