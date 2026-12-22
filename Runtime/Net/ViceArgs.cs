using System;
using System.Globalization;
using System.Reflection;
using Unity.Scripting.LifecycleManagement;

/// Command-line settings: every public static field can be set as -vice-<name> <value> (case-insensitive),
/// e.g. -vice-role server -vice-port 7979 -vice-bot 1. The Editor defaults to a single-world host.
/// An MPPM virtual player (its data path is under Library/VP) defaults to a client of that host.
/// Reload Code is off: every setting is [AutoStaticsCleanup], so each Play starts from these defaults and Parse() reads
/// the command line again. Editor test tools set Next (same -vice-* syntax) before Play; it is used once and cleared.
public static partial class ViceArgs
{
    [AutoStaticsCleanup]
    public static string Role = "";            // host (default) | server | client | viewer
    [AutoStaticsCleanup]
    public static ushort Port = 7979;
    [AutoStaticsCleanup]
    public static string Address = "127.0.0.1";
    [AutoStaticsCleanup]
    public static int SimDelay;                // client-side Transport simulator: one-way delay ms
    [AutoStaticsCleanup]
    public static int SimJitter;
    [AutoStaticsCleanup]
    public static float SimLoss;               // percent per direction
    [AutoStaticsCleanup]
    public static bool Bot;                    // scripted input (walk, drive, crash)
    [AutoStaticsCleanup]
    public static int BotSeed;
    [AutoStaticsCleanup]
    public static float Duration;              // seconds after start, then quit (0 = run forever)
    [AutoStaticsCleanup]
    public static string Out = "";             // result JSON (ladder / measurements)
    [AutoStaticsCleanup]
    public static float Warmup = 15f;          // seconds before measuring
    [AutoStaticsCleanup]
    public static string Beats = "";           // charnet: run only these beats (comma list; empty = all)
    [AutoStaticsCleanup]
    public static string Skip = "";            // charnet: leave these beats out (comma list; quarantine)
    [AutoStaticsCleanup]
    public static string ReplayOut = "";       // server: save the replay ring here at the end of the run
    [AutoStaticsCleanup]
    public static string LogDir = "Logs";      // JSONL event logs
    [AutoStaticsCleanup]
    public static string Replay = "";          // viewer: replay file to play
    [AutoStaticsCleanup]
    public static bool ReplayCheck;            // viewer: play as fast as possible, verify, quit
    [AutoStaticsCleanup]
    public static int Traffic = 350;           // traffic cars on the server
    [AutoStaticsCleanup]
    public static int Peds = 600;              // pedestrians on the server
    [AutoStaticsCleanup]
    public static int Clients = 0;             // in-process extra clients (ladder rung 3)
    [AutoStaticsCleanup]
    public static string Test = "";            // ladder3 | melee | traffic | life (no role: in-process server + clients; with roles: across processes)
    [AutoStaticsCleanup]
    public static bool LagComp = true;          // server: melee hits against the rewound world (PhysicsWorldHistory)
    [AutoStaticsCleanup]
    public static int Occlusion = -1;          // software occlusion culling: -1 platform default (on desktop/Deck, off on phones), 0 off, 1 on
    [AutoStaticsCleanup]
    public static int Life = 60;               // server: BS Brain budget (live brains); 0 = no Life layer (no brains, cops, gangs)
    // netcode fork switches (also console: net skipresim 1)
    [AutoStaticsCleanup]
    public static bool SkipResim = true;       // on by default (2026-12-08 re-sim measurement); -vice-skipresim 0 turns it off
    [AutoStaticsCleanup]
    public static int InputSendInterval = 1;   // send commands every N ticks (1 = every tick)
    [AutoStaticsCleanup]
    public static bool InputSkipUnchanged;
    [AutoStaticsCleanup]
    public static bool SmallPhysics;           // client: far bodies leave the predicted physics world
    [AutoStaticsCleanup]
    public static float SmallPhysicsRadius = 60f;
    [AutoStaticsCleanup]
    public static int SkipResimTol = 8;        // float snapshot words only: quantization steps (Q1000: 8 mm, Q1: 8 units), unquantized: ULPs; integer words and [SkipResimExact] floats always exact
    [AutoStaticsCleanup]
    public static int SkipResimForce = 0;      // every N-th snapshot tick rolls back anyway (0 = never)
    [AutoStaticsCleanup]
    public static int InputKeepalive = 6;      // with InputSkipUnchanged: send at least every N ticks
    [AutoStaticsCleanup]
    public static bool LegacySpawnCleanup;     // netcode fork: stock end-of-frame GhostCleanup buffer (crashes under catch-up ticks; A/B proof only)
    [AutoStaticsCleanup]
    public static float Lab;                   // >0: tiny lab (CharLab scene): only the city cells within this radius (m) of the origin get
                                               // collision and detail (far LOD elsewhere), traffic and peds spawn inside it, walls at its edge
    [AutoStaticsCleanup]
    public static bool Split;                  // deckbench: 2-player split screen (two cameras, viewport rects, Cinemachine channels)
    [AutoStaticsCleanup]
    public static float BenchSecs = 180f;      // deckbench: measured seconds on the path
    [AutoStaticsCleanup]
    public static float BenchSpeed = 6f;       // deckbench: path speed m/s
    [AutoStaticsCleanup]
    public static float BenchWarm = 20f;       // deckbench: seconds on the start point before the path moves (streaming)
    [AutoStaticsCleanup]
    public static float BenchAt = 50f;         // deckbench: measuring starts at this realtimeSinceStartup at the earliest
    [AutoStaticsCleanup]
    public static float BotTp;                 // bots: teleport to a random sidewalk every N seconds (0 = off; fast streaming soak)
    [AutoStaticsCleanup]
    public static bool BotDrive;               // bots: walk to the nearest car, then stay in it and drive the city (re-sim cost runs)
    [AutoStaticsCleanup]
    public static int PredBatch = 1;           // client: netcode ClientTickRate.MaxPredictionStepBatchSizeRepeatedTick (1 = off)
    [AutoStaticsCleanup]
    public static int Fps;                     // >0: Application.targetFrameRate (headless measurement runs at a game frame rate)
    [AutoStaticsCleanup]
    public static bool SysProf;                // measured runs: per-system marker totals -> <vice-out>.sys.txt (development player / Editor)
    [AutoStaticsCleanup]
    public static bool ClientPhysicsMt;        // client: multithreaded physics step (default single-threaded: re-simulated small world)

    [AutoStaticsCleanup]
    static bool s_Parsed;
    [AutoStaticsCleanup]
    public static bool IsMppmClone;

    /// One-shot -vice-* args for the next Play in a warm Editor (test tools: run-net, ladder). Survives entering Play,
    /// applied after the command line, then cleared, so a later Play by hand starts clean.
    [NoAutoStaticsCleanup]
    public static string Next = "";

    public static void Parse()
    {
        if (s_Parsed) return;
        s_Parsed = true;
        var a = Environment.GetCommandLineArgs();
        for (int i = 0; i < a.Length; i++)
            if (a[i].StartsWith("-vice-", StringComparison.OrdinalIgnoreCase))
            {
                string v = i + 1 < a.Length && !a[i + 1].StartsWith("-vice-", StringComparison.OrdinalIgnoreCase) ? a[i + 1] : "1";
                Set(a[i].Substring(6), v);
            }
        if (!string.IsNullOrEmpty(Next))
        {
            var n = Tokens(Next);
            Next = "";
            for (int i = 0; i < n.Length; i++)
                if (n[i].StartsWith("-vice-", StringComparison.OrdinalIgnoreCase))
                    Set(n[i].Substring(6), i + 1 < n.Length && !n[i + 1].StartsWith("-vice-", StringComparison.OrdinalIgnoreCase) ? n[i + 1] : "1");
        }
        var dp = UnityEngine.Application.dataPath.Replace('\\', '/');
        IsMppmClone = dp.Contains("/Library/VP/");
        if (string.IsNullOrEmpty(Role) && IsMppmClone) Role = "client";
    }

    /// Splits on whitespace; "double quotes" keep a token with spaces (paths) together.
    static string[] Tokens(string s)
    {
        var list = new System.Collections.Generic.List<string>(); var cur = new System.Text.StringBuilder(); bool q = false, any = false;
        foreach (char c in s)
        {
            if (c == '"') { q = !q; any = true; }
            else if (char.IsWhiteSpace(c) && !q) { if (any) list.Add(cur.ToString()); cur.Clear(); any = false; }
            else { cur.Append(c); any = true; }
        }
        if (any) list.Add(cur.ToString());
        return list.ToArray();
    }

    public static bool Set(string name, string v)
    {
        var f = typeof(ViceArgs).GetField(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.IgnoreCase);
        if (f == null || f.IsLiteral) { UnityEngine.Debug.LogWarning($"[Vice] unknown setting {name}"); return false; }
        var ci = CultureInfo.InvariantCulture;
        if (f.FieldType == typeof(float)) f.SetValue(null, float.Parse(v, ci));
        else if (f.FieldType == typeof(int)) f.SetValue(null, int.Parse(v, ci));
        else if (f.FieldType == typeof(ushort)) f.SetValue(null, ushort.Parse(v, ci));
        else if (f.FieldType == typeof(bool)) f.SetValue(null, v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("on", StringComparison.OrdinalIgnoreCase));
        else f.SetValue(null, v);
        return true;
    }

    public static string Get(string name)
    {
        var f = typeof(ViceArgs).GetField(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.IgnoreCase);
        return f == null ? null : Convert.ToString(f.GetValue(null), CultureInfo.InvariantCulture);
    }
}
