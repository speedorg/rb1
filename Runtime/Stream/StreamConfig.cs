using System;
using System.Globalization;
using Unity.Scripting.LifecycleManagement;

/// Live-tunable streaming and test settings. Every field can be set from the command line as -stream-<name> <value>
/// (for example -stream-radiusDetail 250). Defaults are the desktop defaults.
public static partial class StreamConfig
{
    // --- streaming tunables (see docs/STATUS.md "Tunables") ---
    [AutoStaticsCleanup]
    public static float RadiusCollision = 160f;   // m, collision prestream radius (GTA mover collision: 150 m)
    [AutoStaticsCleanup]
    public static float RadiusDetail = 350f;      // m, near detail (buildings with LOD, props, streets)
    [AutoStaticsCleanup]
    public static float RadiusFar = 3000f;        // m, merged far LOD cells (shown where detail is not loaded)
    [AutoStaticsCleanup]
    public static float LookaheadSeconds = 3f;    // viewer position + velocity * this, scored along the segment
    [AutoStaticsCleanup]
    public static float LookaheadMax = 300f;      // m cap on the look-ahead segment
    [AutoStaticsCleanup]
    public static float Hysteresis = 1.25f;       // unload when distance > radius * this
    [AutoStaticsCleanup]
    public static int MaxInFlight = 6;            // section loads in flight at once
    [AutoStaticsCleanup]
    public static float BudgetMB = 1024f;         // estimated section memory budget; evict lowest score above it
    [AutoStaticsCleanup]
    public static float ImportanceScale = 1f;
    [AutoStaticsCleanup]
    public static float EvictMargin = 0.3f;       // a candidate evicts only sections scoring this much lower
    [AutoStaticsCleanup]
    public static float MinResidencySeconds = 3f; // wanted sections stay at least this long before budget eviction
    [AutoStaticsCleanup]
    public static bool CollisionOnly;             // server: no detail/far sections
    [AutoStaticsCleanup]
    public static bool CollisionAll;              // server comparison: load every collision section
    [AutoStaticsCleanup]
    public static bool Enabled = true;

    // --- rendering tunables ---
    [AutoStaticsCleanup]
    public static float LodBias = -1f;            // <0 = quality default
    [AutoStaticsCleanup]
    public static float FarClip = 3000f;
    [AutoStaticsCleanup]
    public static float FogEnd = 0f;              // 0 = no fog
    [AutoStaticsCleanup]
    public static bool Occlusion;                 // embedded Entities Graphics occluder test
    [AutoStaticsCleanup]
    public static int TargetFps = -1;             // -1 = platform default

    // --- test driver ---
    [AutoStaticsCleanup]
    public static string Test = "";               // suite | server | render | drive | "" (idle)
    [AutoStaticsCleanup]
    public static string Out = "";
    [AutoStaticsCleanup]
    public static int Viewers = 30;
    [AutoStaticsCleanup]
    public static float Minutes = 5f;
    [AutoStaticsCleanup]
    public static bool Quit = true;
    [AutoStaticsCleanup]
    public static float PassHitchMs = 100f;
    [AutoStaticsCleanup]
    public static float PassTeleportSec = 3f;

    [AutoStaticsCleanup]
    static bool s_Parsed;

    public static void Parse()
    {
        if (s_Parsed) return;
        s_Parsed = true;
        var a = Environment.GetCommandLineArgs();
        for (int i = 0; i < a.Length - 1; i++)
            if (a[i].StartsWith("-stream-", StringComparison.Ordinal))
                Set(a[i].Substring(8), a[i + 1]);
    }

    public static void Set(string name, string v)
    {
        var f = typeof(StreamConfig).GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.IgnoreCase);
        if (f == null) { UnityEngine.Debug.LogWarning($"[Stream] unknown setting {name}"); return; }
        var ci = CultureInfo.InvariantCulture;
        if (f.FieldType == typeof(float)) f.SetValue(null, float.Parse(v, ci));
        else if (f.FieldType == typeof(int)) f.SetValue(null, int.Parse(v, ci));
        else if (f.FieldType == typeof(bool)) f.SetValue(null, v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
        else f.SetValue(null, v);
    }

    public static string Dump()
    {
        var sb = new System.Text.StringBuilder("{");
        bool first = true;
        foreach (var f in typeof(StreamConfig).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
        {
            if (!first) sb.Append(',');
            first = false;
            var v = f.GetValue(null);
            string s = v is float fl ? fl.ToString("0.###", CultureInfo.InvariantCulture)
                : v is bool b ? (b ? "true" : "false")
                : v is string str ? "\"" + str.Replace("\\", "/") + "\"" : Convert.ToString(v, CultureInfo.InvariantCulture);
            sb.Append('"').Append(f.Name).Append("\":").Append(s);
        }
        return sb.Append('}').ToString();
    }
}
