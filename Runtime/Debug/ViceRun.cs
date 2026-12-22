using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Networking.Transport.Analytics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.LowLevel;
using Debug = UnityEngine.Debug;
using Unity.Scripting.LifecycleManagement;

/// Headless run control and measurement (borrowed from EcsNetSpike's SpikeMetrics): frame CPU (PlayerLoop start to
/// PostLateUpdate end), prediction wall time, predicted/re-simulated ticks, transport bytes, client misprediction of
/// its own predicted ghosts, fork counters, server invariants. With -vice-duration N the process writes one JSON line
/// to -vice-out and quits (exit 1 when an invariant failed).
public static partial class ViceRun
{
    struct FrameBegin { }
    struct FrameEnd { }

    [AutoStaticsCleanup]
    static long s_FrameStart;
    static readonly double s_TickToMs = 1000.0 / Stopwatch.Frequency;
    [AutoStaticsCleanup]
    public static double PredMsThisFrame;
    [AutoStaticsCleanup]
    public static int TicksThisFrame, ResimTicksThisFrame;
    /// Since start, every role (tools/resim-small-change.sh samples them per segment): frames, client re-simulated ticks.
    [AutoStaticsCleanup] public static long ResimTotal;
    [AutoStaticsCleanup]
    static bool s_Measuring, s_Done, s_Installed;
    [AutoStaticsCleanup]
    static float s_StartTime, s_EndTime;
    [AutoStaticsCleanup]
    static readonly List<double> s_Frame = new(), s_Pred = new();
    [AutoStaticsCleanup]
    static long s_Ticks, s_Resim, s_Frames, s_DriveFrames;
    [AutoStaticsCleanup]
    public static readonly List<float> CharErr = new(), CarErr = new();
    [AutoStaticsCleanup]
    static DriverStatistics s_Start, s_End;
    [AutoStaticsCleanup]
    static long s_SkipStart0, s_SkipStart1, s_GateSent0, s_GateSkip0;
    [AutoStaticsCleanup]
    public static int InvariantFailures;
    [AutoStaticsCleanup]
    public static readonly Dictionary<string, int> FailureKinds = new();
    public static bool Measuring => s_Measuring;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        if (s_Installed) return;
        s_Installed = true;
        var loop = PlayerLoop.GetCurrentPlayerLoop();
        for (int i = 0; i < loop.subSystemList.Length; i++)
        {
            ref var sys = ref loop.subSystemList[i];
            var list = new List<PlayerLoopSystem>(sys.subSystemList ?? new PlayerLoopSystem[0]);
            if (sys.type == typeof(UnityEngine.PlayerLoop.Initialization))
                list.Insert(0, new PlayerLoopSystem { type = typeof(FrameBegin), updateDelegate = OnFrameBegin });
            else if (sys.type == typeof(UnityEngine.PlayerLoop.PostLateUpdate))
                list.Add(new PlayerLoopSystem { type = typeof(FrameEnd), updateDelegate = OnFrameEnd });
            else continue;
            sys.subSystemList = list.ToArray();
        }
        PlayerLoop.SetPlayerLoop(loop);
    }

    public static void Fail(World w, uint tick, Entity e, string kind, string detail)
    {
        InvariantFailures++;
        FailureKinds[kind] = FailureKinds.TryGetValue(kind, out var c) ? c + 1 : 1;
        EventLog.Write(w, tick, e, "invariant_fail", kind, $"\"detail\":\"{detail}\"");
        if (FailureKinds[kind] <= 3) Debug.LogError($"[Vice] INVARIANT {kind} tick={tick} entity={e.Index}:{e.Version} {detail}");
        if (InvariantFailures == 1 && ReplayRecorderSystem.Instance != null)
            ReplayRecorderSystem.Instance.Save(Path.Combine(ViceArgs.LogDir, $"replay-invariant-{kind}-{tick}.vrep"));
    }

    /// Ends the process now (bench results are written; skips the player's teardown).
    public static void QuitNow(int code)
    {
        EventLog.CloseAll();
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        System.Console.Out.Flush(); TerminateProcess(GetCurrentProcess(), (uint)code);
#endif
        Application.Quit(code);
    }

    public static void Quit(int code)
    {
        EventLog.CloseAll();
#if UNITY_EDITOR
        // only a run started from the command line (-vice-* args) closes the Editor; a run set up by eval in the warm
        // (batch) Editor just leaves Play mode
        if (!Application.isBatchMode || ViceArgs.Duration <= 0 || !System.Array.Exists(System.Environment.GetCommandLineArgs(), a => a.StartsWith("-vice-")))
        { UnityEditor.EditorApplication.ExitPlaymode(); return; }
        UnityEditor.EditorApplication.Exit(code);
#else
#if UNITY_STANDALONE_WIN
        // scripted headless runs: results are written; the player's own teardown crashed (Burst job vs transport
        // shutdown, exit 0xC0000005 after RESULT), so end the process here with the run's exit code
        if (ViceArgs.Duration > 0) { System.Console.Out.Flush(); TerminateProcess(GetCurrentProcess(), (uint)code); }
#endif
        Application.Quit(code);
#endif
    }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern System.IntPtr GetCurrentProcess();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool TerminateProcess(System.IntPtr process, uint exitCode);
#endif

    [AutoStaticsCleanup]
    static double s_Mem0, s_Alloc0, s_MemMid = -1, s_AllocMid;
    /// Process working set and Unity's allocated memory, in MB (soak budgets).
    static double MemMB(out double unityAllocMB)
    {
        unityAllocMB = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576.0;
        using var p = System.Diagnostics.Process.GetCurrentProcess();
        return p.WorkingSet64 / 1048576.0;
    }

    static void OnFrameBegin()
    {
        s_FrameStart = Stopwatch.GetTimestamp();
        PredMsThisFrame = 0; TicksThisFrame = 0; ResimTicksThisFrame = 0;
    }

    static void OnFrameEnd()
    {
        if (!Application.isPlaying) return;
        double frameMs = (Stopwatch.GetTimestamp() - s_FrameStart) * s_TickToMs;
        if (s_Done || ViceArgs.Duration <= 0 || ViceBootstrap.ActiveRole == "viewer" || ViceBootstrap.ActiveRole == "inproc") return; // ladder3 ends the run
        float now = Time.realtimeSinceStartup;
        if (!s_Measuring && now >= ViceArgs.Warmup)
        {
            if (!TryDriverStats(out s_Start)) return;
            ReadForkCounters(out s_SkipStart0, out s_SkipStart1, out s_GateSent0, out s_GateSkip0);
            s_Measuring = true; s_StartTime = now;
            s_Mem0 = MemMB(out s_Alloc0);
            CharErr.Clear(); CarErr.Clear();
            Debug.Log("[Vice] measuring");
            SysProf.Start();
        }
        if (!s_Measuring) return;
        s_Frames++; s_Frame.Add(frameMs); s_Pred.Add(PredMsThisFrame);
        s_Ticks += TicksThisFrame; s_Resim += ResimTicksThisFrame;
        if (BotBrain.DrivingNow) s_DriveFrames++;
        SysProf.Frame();
        if (s_MemMid < 0 && now - s_StartTime >= ViceArgs.Duration * 0.25f) s_MemMid = MemMB(out s_AllocMid);
        if (now - s_StartTime >= ViceArgs.Duration)
        {
            s_EndTime = now; s_Done = true;
            TryDriverStats(out s_End);
            if (!string.IsNullOrEmpty(ViceArgs.ReplayOut) && ReplayRecorderSystem.Instance != null) ReplayRecorderSystem.Instance.Save(ViceArgs.ReplayOut);
            Write();
            Quit(InvariantFailures > 0 ? 1 : 0);
        }
    }

    static World MainWorld()
    {
        foreach (var w in World.All) if (w.IsClient() && !w.IsServer()) return w;
        foreach (var w in World.All) if (w.IsServer()) return w;
        return null;
    }

    static bool TryDriverStats(out DriverStatistics total)
    {
        total = default;
        var w = MainWorld();
        if (w == null) return false;
        var em = w.EntityManager;
        em.CompleteAllTrackedJobs();
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkStreamDriver>());
        if (q.IsEmpty) return false;
        var drv = q.GetSingleton<NetworkStreamDriver>();
        ref var store = ref drv.DriverStore;
        for (int i = store.FirstDriver; i < store.LastDriver; i++)
        {
            var s = store.GetDriverRO(i).GetStatistics();
            total.RxTotalBytes += s.RxTotalBytes; total.TxTotalBytes += s.TxTotalBytes;
            total.RxTotalPackets += s.RxTotalPackets; total.TxTotalPackets += s.TxTotalPackets;
        }
        return true;
    }

    static void ReadForkCounters(out long compared, out long skipped, out long sent, out long gateSkipped)
    {
        compared = skipped = sent = gateSkipped = 0;
        var w = MainWorld();
        if (w == null || w.IsServer()) return;
        var em = w.EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<SkipResimulationStats>());
        if (!q.IsEmpty) { var s = q.GetSingleton<SkipResimulationStats>(); compared = s.Compared; skipped = s.Skipped; }
        using var g = em.CreateEntityQuery(ComponentType.ReadOnly<CommandSendGate>());
        if (!g.IsEmpty) { var s = g.GetSingleton<CommandSendGate>(); sent = s.Sent; gateSkipped = s.Skipped; }
    }

    static double Mean(List<double> l) { double s = 0; foreach (var v in l) s += v; return l.Count > 0 ? s / l.Count : 0; }
    static double Pct(List<double> l, double p) { if (l.Count == 0) return 0; var c = new List<double>(l); c.Sort(); return c[(int)math.min(c.Count - 1, math.floor(p * c.Count))]; }
    static List<double> D(List<float> l) { var r = new List<double>(l.Count); foreach (var v in l) r.Add(v); return r; }

    static void Write()
    {
        var ci = CultureInfo.InvariantCulture;
        double secs = s_EndTime - s_StartTime;
        var w = MainWorld();
        int ghosts = 0, predicted = 0, players = 0, cars = 0;
        string kind = w == null ? "" : w.IsHost() ? "host" : w.IsServer() ? "server" : "client";
        if (w != null)
        {
            var em = w.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<GhostInstance>())) ghosts = q.CalculateEntityCount();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PredictedGhost>())) predicted = q.CalculateEntityCount();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>())) players = q.CalculateEntityCount();
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ViceCar>())) cars = q.CalculateEntityCount();
        }
        ReadForkCounters(out var c1, out var s1, out var g1, out var gs1);
        ulong rx = s_End.RxTotalBytes - s_Start.RxTotalBytes, tx = s_End.TxTotalBytes - s_Start.TxTotalBytes;
        ulong rxp = s_End.RxTotalPackets - s_Start.RxTotalPackets, txp = s_End.TxTotalPackets - s_Start.TxTotalPackets;
        var ce = D(CharErr); var ka = D(CarErr);
        var sb = new StringBuilder("{");
        void F(string k, double v) => sb.Append($"\"{k}\":{v.ToString("0.####", ci)},");
        sb.Append($"\"role\":\"{ViceBootstrap.ActiveRole}\",\"world\":\"{kind}\",\"bot\":{(ViceArgs.Bot ? 1 : 0)},");
        sb.Append($"\"skipResim\":{(ViceArgs.SkipResim ? 1 : 0)},\"inputInterval\":{ViceArgs.InputSendInterval},\"inputSkip\":{(ViceArgs.InputSkipUnchanged ? 1 : 0)},\"smallPhysics\":{(ViceArgs.SmallPhysics ? 1 : 0)},");
        F("seconds", secs); F("frames", s_Frames); F("ticks", s_Ticks); F("resimTicks", s_Resim);
        F("frameMsMean", Mean(s_Frame)); F("frameMsP95", Pct(s_Frame, .95));
        F("predMsMean", Mean(s_Pred)); F("predMsP95", Pct(s_Pred, .95));
        F("predTicksPerFrame", s_Frames > 0 ? (double)s_Ticks / s_Frames : 0);
        F("resimTicksPerFrame", s_Frames > 0 ? (double)s_Resim / s_Frames : 0);
        F("drivingFrac", s_Frames > 0 ? (double)s_DriveFrames / s_Frames : 0); F("predBatch", ViceArgs.PredBatch);
        F("rxBytesPerSec", rx / secs); F("txBytesPerSec", tx / secs);
        F("rxPacketsPerSec", rxp / secs); F("txPacketsPerSec", txp / secs);
        F("snapshotsCompared", c1 - s_SkipStart0); F("snapshotsSkipped", s1 - s_SkipStart1);
        F("inputSent", g1 - s_GateSent0); F("inputSkipped", gs1 - s_GateSkip0);
        F("ghosts", ghosts); F("predictedGhosts", predicted); F("players", players); F("cars", cars);
        F("charCorrections", ce.Count); F("charErrMeanM", Mean(ce)); F("charErrP95M", Pct(ce, .95)); F("charErrMaxM", Pct(ce, 1));
        F("carCorrections", ka.Count); F("carErrMeanM", Mean(ka)); F("carErrP95M", Pct(ka, .95)); F("carErrMaxM", Pct(ka, 1));
        F("invariantFailures", InvariantFailures); F("events", EventLog.Total);
        F("delayMs", ViceArgs.SimDelay); F("lossPct", ViceArgs.SimLoss);
        double mem1 = MemMB(out var alloc1);
        F("memStartMB", s_Mem0); F("memQuarterMB", s_MemMid); F("memEndMB", mem1);
        F("unityAllocStartMB", s_Alloc0); F("unityAllocQuarterMB", s_AllocMid); F("unityAllocEndMB", alloc1);
        sb.Length--; sb.Append('}');
        var json = sb.ToString();
        Debug.Log("[Vice] RESULT " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ViceArgs.Out)));
            File.WriteAllText(ViceArgs.Out, json);
            SysProf.Write(ViceArgs.Out);
        }
    }
}

// ---------------- prediction timing ----------------

[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation | WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
[UpdateAfter(typeof(BeginSimulationEntityCommandBufferSystem))]
[UpdateBefore(typeof(PredictedSimulationSystemGroup))]
public partial class PredictionTimerBeginSystem : SystemBase
{
    [AutoStaticsCleanup]
    public static long Start;
    protected override void OnUpdate()
    {
        if (!ViceRun.Measuring) return;
        EntityManager.CompleteAllTrackedJobs();
        Start = Stopwatch.GetTimestamp();
    }
}

[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation | WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(PredictedSimulationSystemGroup))]
public partial class PredictionTimerEndSystem : SystemBase
{
    protected override void OnUpdate()
    {
        if (!ViceRun.Measuring) return;
        EntityManager.CompleteAllTrackedJobs();
        ViceRun.PredMsThisFrame += (Stopwatch.GetTimestamp() - PredictionTimerBeginSystem.Start) * 1000.0 / Stopwatch.Frequency;
    }
}

[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation | WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(PredictedSimulationSystemGroup), OrderFirst = true)]
public partial struct PredictionTickCounterSystem : ISystem
{
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt)) return;
        ViceRun.TicksThisFrame++;
        if (state.WorldUnmanaged.IsClient() && !state.WorldUnmanaged.IsServer() && !nt.IsFirstTimeFullyPredictingTick)
        { ViceRun.ResimTicksThisFrame++; ViceRun.ResimTotal++; }
    }
}

// ---------------- misprediction: own predicted position at tick T vs the server's for T ----------------

[InternalBufferCapacity(0)]
public struct PredHist : IBufferElementData { public uint Tick; public float3 Pos; }
public struct PredHistState : IComponentData { public NetworkTick LastApplied; }

[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PredictedSimulationSystemGroup), OrderFirst = true)]
[UpdateAfter(typeof(PredictionTickCounterSystem))]
public partial struct MispredictMeasureSystem : ISystem
{
    public void OnUpdate(ref SystemState state)
    {
        if (state.WorldUnmanaged.IsServer()) return;
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt) || !nt.IsFirstPredictionTick) return;
        state.CompleteDependency();
        var ecb = new EntityCommandBuffer(Allocator.Temp);
        foreach (var (pg, e) in SystemAPI.Query<RefRO<PredictedGhost>>().WithAll<GhostOwnerIsLocal>().WithNone<PredHist>().WithEntityAccess())
        {
            var buf = ecb.AddBuffer<PredHist>(e);
            buf.ResizeUninitialized(64);
            for (int i = 0; i < 64; i++) buf[i] = default;
            ecb.AddComponent<PredHistState>(e);
        }
        bool measuring = ViceRun.Measuring;
        foreach (var (pg, xf, hist, st, e) in SystemAPI.Query<RefRO<PredictedGhost>, RefRO<LocalTransform>, DynamicBuffer<PredHist>, RefRW<PredHistState>>()
                     .WithAll<GhostOwnerIsLocal>().WithEntityAccess())
        {
            var applied = pg.ValueRO.AppliedTick;
            if (!applied.IsValid || (st.ValueRO.LastApplied.IsValid && !applied.IsNewerThan(st.ValueRO.LastApplied))) continue;
            st.ValueRW.LastApplied = applied;
            var h = hist[(int)(applied.TickIndexForValidTick % 64)];
            if (h.Tick != applied.TickIndexForValidTick || !measuring) continue;
            // only a real rollback restores the snapshot and predicts again from applied + 1. A snapshot skipped by
            // skip-resimulation is marked applied without restoring: the position is then the latest prediction, not
            // tick `applied`, and comparing it would count the distance travelled since as error (seen: 0.37 m mean).
            if (nt.ServerTick.TicksSince(applied) != 1) continue;
            // and only this ghost's own rollback: when another ghost rolls back from the same snapshot tick while this one
            // was skipped, this one keeps its newer state and starts later (PredictionStartTick = its last predicted
            // tick, not `applied`); its position is then ~RTT of travel ahead (seen: 2.8 m car "error" at 150 ms driving)
            if (pg.ValueRO.PredictionStartTick != applied) continue;
            float err = math.distance(h.Pos, xf.ValueRO.Position);
            if (SystemAPI.HasComponent<ViceCar>(e)) ViceRun.CarErr.Add(err); else ViceRun.CharErr.Add(err);
        }
        ecb.Playback(state.EntityManager);
    }
}

[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PredictedSimulationSystemGroup), OrderLast = true)]
public partial struct MispredictRecordSystem : ISystem
{
    public void OnUpdate(ref SystemState state)
    {
        if (state.WorldUnmanaged.IsServer()) return;
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt) || nt.IsPartialTick || !nt.ServerTick.IsValid) return;
        state.CompleteDependency();
        uint tick = nt.ServerTick.TickIndexForValidTick;
        foreach (var (xf, histRO) in SystemAPI.Query<RefRO<LocalTransform>, DynamicBuffer<PredHist>>().WithAll<GhostOwnerIsLocal, Simulate>())
        {
            var hist = histRO;
            hist[(int)(tick % 64)] = new PredHist { Tick = tick, Pos = xf.ValueRO.Position };
        }
    }
}

// ---------------- server invariants (every tick) ----------------

/// Server: no NaN pose, nobody under the world, entity counts within budget, no ragdoll stuck down.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup), OrderLast = true)]
public partial class InvariantSystem : SystemBase
{
    public const float UnderWorldY = -5f, StuckSeconds = 20f;
    readonly Dictionary<Entity, float> m_Knocked = new();
    [AutoStaticsCleanup]
    public static int Checks;

    protected override void OnCreate() => RequireForUpdate<GameReady>();

    protected override void OnUpdate()
    {
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        CompleteDependency();
        Checks++;
        foreach (var (xf, e) in SystemAPI.Query<RefRO<LocalTransform>>().WithAny<PlayerTag, ViceCar, PedWalker>().WithEntityAccess())
        {
            var p = xf.ValueRO.Position;
            if (!math.all(math.isfinite(p)) || !math.all(math.isfinite(xf.ValueRO.Rotation.value))) ViceRun.Fail(World, tick, e, "nan", $"{p}");
            else if (p.y < UnderWorldY)
            {   // name the kind: the rung-4 lead (STATUS) is a traffic car or ped kept far from players where no ground is loaded
                string kind = EntityManager.HasComponent<PlayerTag>(e) ? "player" : EntityManager.HasComponent<ViceCar>(e)
                    ? (EntityManager.HasComponent<AutoPilot>(e) ? "traffic-car" : "free-car") : "ped";
                ViceRun.Fail(World, tick, e, "under_world", $"{kind} {p}");
            }
        }
        int players = 0, cars = 0, freeCars = 0, rows = 0, peds = 0, pedFull = 0;
        foreach (var _ in SystemAPI.Query<RefRO<PlayerTag>>()) players++;
        foreach (var _ in SystemAPI.Query<RefRO<ViceCar>>().WithAll<AutoPilot>()) cars++;
        foreach (var _ in SystemAPI.Query<RefRO<ViceCar>>().WithNone<AutoPilot>()) freeCars++;
        foreach (var _ in SystemAPI.Query<RefRO<TrafficRow>>()) rows++;
        foreach (var _ in SystemAPI.Query<RefRO<PedRow>>()) peds++;
        foreach (var _ in SystemAPI.Query<RefRO<PedWalker>>()) pedFull++;
        // traffic (rows + autopilot cars) is one row each; a car a player took leaves traffic and its row respawns, so
        // free cars (own, driven, abandoned) have their own budget: TrafficSystem caps abandoned ones at players + 8
        if (rows + cars > ViceArgs.Traffic + 8) ViceRun.Fail(World, tick, Entity.Null, "budget_cars", $"rows={rows} autopilot={cars} players={players}");
        if (freeCars > 3 * players + 8) ViceRun.Fail(World, tick, Entity.Null, "budget_freecars", $"free={freeCars} players={players}");
        if (peds + pedFull > ViceArgs.Peds + 8) ViceRun.Fail(World, tick, Entity.Null, "budget_peds", $"rows={peds} full={pedFull}");
        if (pedFull > PedSystem.MaxFullPeds) ViceRun.Fail(World, tick, Entity.Null, "budget_pedfull", $"full={pedFull}");

        float dt = SystemAPI.Time.DeltaTime;
        var seen = new List<Entity>();
        foreach (var (ctl, e) in SystemAPI.Query<RefRO<ThirdPersonCharacterControl>>().WithEntityAccess())
        {
            if (ctl.ValueRO.Knocked == 0) continue;
            seen.Add(e);
            if (!m_Knocked.TryGetValue(e, out var t)) EventLog.Write(World, tick, e, "knockdown", "knocked");
            t += dt;
            m_Knocked[e] = t;
            if (t > StuckSeconds && t - dt <= StuckSeconds) ViceRun.Fail(World, tick, e, "stuck_ragdoll", $"knocked {t:0.0}s");
        }
        if (m_Knocked.Count != seen.Count)
        {
            var keep = new HashSet<Entity>(seen);
            foreach (var k in new List<Entity>(m_Knocked.Keys)) if (!keep.Contains(k)) { if (EntityManager.Exists(k)) EventLog.Write(World, tick, k, "get_up", $"after {m_Knocked[k]:0.0}s"); m_Knocked.Remove(k); }
        }
    }
}
