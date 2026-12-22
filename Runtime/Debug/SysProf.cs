using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Entities;
using Unity.Netcode;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using Unity.Scripting.LifecycleManagement;

/// -vice-sysprof 1 (development player or Editor): sums every profiler marker of the client/server worlds' systems over
/// the measured frames (ProfilerRecorder, main thread; a system's own job waits are inside its marker) and writes the
/// top 60 as "<ms per frame>  <calls per frame>  <marker>" to <vice-out>.sys.txt. Release players have no markers.
public static partial class SysProf
{
    [AutoStaticsCleanup]
    static List<(string name, ProfilerRecorder rec, double sum, long calls)> s_Recs;
    [AutoStaticsCleanup]
    static long s_Frames;

    public static void Start()
    {
        if (!ViceArgs.SysProf) return;
        var prefixes = new List<string>();
        foreach (var w in World.All) if (w.IsClient() || w.IsServer()) prefixes.Add(w.Name + " ");
        var all = new List<ProfilerRecorderHandle>();
        ProfilerRecorderHandle.GetAvailable(all);
        s_Recs = new List<(string, ProfilerRecorder, double, long)>();
        foreach (var h in all)
        {
            var d = ProfilerRecorderHandle.GetDescription(h);
            bool mine = d.Name == "PlayerLoop";
            foreach (var p in prefixes) if (d.Name.StartsWith(p)) mine = true;
            if (mine) s_Recs.Add((d.Name, ProfilerRecorder.StartNew(d.Category, d.Name, 1, ProfilerRecorderOptions.SumAllSamplesInFrame | ProfilerRecorderOptions.CollectOnlyOnCurrentThread | ProfilerRecorderOptions.StartImmediately), 0, 0));
        }
        s_Frames = 0;
    }

    public static void Frame()
    {
        if (s_Recs == null) return;
        s_Frames++;
        for (int i = 0; i < s_Recs.Count; i++)
        {
            var r = s_Recs[i];
            r.sum += r.rec.LastValue; r.calls += r.rec.LastValueAsDouble > 0 ? 1 : 0;
            s_Recs[i] = r;
        }
    }

    public static void Write(string outPath)
    {
        if (s_Recs == null || string.IsNullOrEmpty(outPath)) return;
        s_Recs.Sort((a, b) => b.sum.CompareTo(a.sum));
        var sb = new StringBuilder($"frames {s_Frames}\n");
        var ci = CultureInfo.InvariantCulture;
        for (int i = 0; i < s_Recs.Count && i < 60; i++)
            sb.Append((s_Recs[i].sum / s_Frames / 1e6).ToString("0.0000", ci)).Append(" ms  ").Append(s_Recs[i].name).Append('\n');
        foreach (var r in s_Recs) r.rec.Dispose();
        s_Recs = null;
        File.WriteAllText(outPath + ".sys.txt", sb.ToString());
    }
}
