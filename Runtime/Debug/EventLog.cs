using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Entities;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Structured event log: one JSON object per line (tick, world, entity, event, reason), one file per world under
/// ViceArgs.LogDir (Logs/vice-events-<world>.jsonl). Buffered; flushed every second and on quit.
public static partial class EventLog
{
    [AutoStaticsCleanup]
    static readonly Dictionary<string, StreamWriter> s_Writers = new();
    [AutoStaticsCleanup]
    static readonly Dictionary<string, int> s_Counts = new();
    [AutoStaticsCleanup]
    static float s_LastFlush;
    [AutoStaticsCleanup]
    public static bool Enabled = true;
    [AutoStaticsCleanup]
    public static int Total;
    [AutoStaticsCleanup]
    public static System.Action<World, string> Listener; // replay recorder

    public static void Write(World w, uint tick, Entity e, string ev, string reason, string extraJson = null)
    {
        if (!Enabled || w == null) return;
        var name = w.Name;
        if (!s_Writers.TryGetValue(name, out var sw))
        {
            try
            {
                Directory.CreateDirectory(ViceArgs.LogDir);
                string role = string.IsNullOrEmpty(ViceBootstrap.ActiveRole) ? "local" : ViceBootstrap.ActiveRole;
                var path = Path.Combine(ViceArgs.LogDir, $"vice-events-{role}-{name}-{System.Diagnostics.Process.GetCurrentProcess().Id}.jsonl");
                sw = new StreamWriter(path, false, new UTF8Encoding(false));
                s_Writers[name] = sw;
            }
            catch (System.Exception ex) { Debug.LogWarning("[Vice] event log off: " + ex.Message); Enabled = false; return; }
        }
        var sb = new StringBuilder(128);
        sb.Append("{\"tick\":").Append(tick)
          .Append(",\"t\":").Append(Time.realtimeSinceStartup.ToString("0.000", CultureInfo.InvariantCulture))
          .Append(",\"world\":\"").Append(name)
          .Append("\",\"entity\":\"").Append(e.Index).Append(':').Append(e.Version)
          .Append("\",\"event\":\"").Append(Esc(ev))
          .Append("\",\"reason\":\"").Append(Esc(reason)).Append('"');
        if (!string.IsNullOrEmpty(extraJson)) sb.Append(',').Append(extraJson);
        sb.Append('}');
        var line = sb.ToString();
        sw.WriteLine(line);
        Listener?.Invoke(w, line);
        Total++;
        s_Counts[ev] = s_Counts.TryGetValue(ev, out var c) ? c + 1 : 1;
        if (Time.realtimeSinceStartup - s_LastFlush > 1f) Flush();
    }

    public static int Count(string ev) => s_Counts.TryGetValue(ev, out var c) ? c : 0;

    public static void Flush()
    {
        s_LastFlush = Time.realtimeSinceStartup;
        foreach (var w in s_Writers.Values) w.Flush();
    }

    public static void CloseAll()
    {
        foreach (var w in s_Writers.Values) { w.Flush(); w.Dispose(); }
        s_Writers.Clear();
    }

    static string Esc(string s) => string.IsNullOrEmpty(s) ? "" : s.Replace("\\", "/").Replace("\"", "'");

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void Reset() { CloseAll(); s_Counts.Clear(); Total = 0; Enabled = true; Application.quitting -= CloseAll; Application.quitting += CloseAll; }
}
