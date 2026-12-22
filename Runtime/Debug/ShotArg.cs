using System.Collections;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

public static partial class ViceArgs
{
    /// Player: -vice-shot <dir> writes what the player sees (the screen, UI included) as shot-<s>.png at the seconds in
    /// -vice-shotat (comma list, realtime since start). Lets an agent look at a smoke run's frames.
    [AutoStaticsCleanup]
    public static string Shot = "";
    [AutoStaticsCleanup]
    public static string ShotAt = "15,25,35";
    /// Console lines at given seconds before the shots: "12=spawn.car_2;14=car.burn" ('_' = space).
    [AutoStaticsCleanup]
    public static string ShotCmd = "";
}

/// -vice-shot in the player (smoke frames). The Editor ignores it.
static class ShotArg
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Start()
    {
        if (Application.isEditor) return;
        ViceArgs.Parse();
        if (string.IsNullOrEmpty(ViceArgs.Shot)) return;
        var go = new GameObject("ViceShot") { hideFlags = HideFlags.HideAndDontSave };
        Object.DontDestroyOnLoad(go);
        go.AddComponent<ShotRunner>();
    }

    sealed class ShotRunner : MonoBehaviour
    {
        IEnumerator Start()
        {
            System.IO.Directory.CreateDirectory(ViceArgs.Shot);
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var steps = new System.Collections.Generic.List<(float at, string cmd)>();
            foreach (var s in ViceArgs.ShotAt.Split(','))
                if (float.TryParse(s, System.Globalization.NumberStyles.Float, ci, out float at)) steps.Add((at, null));
            foreach (var s in ViceArgs.ShotCmd.Split(';'))
            {
                int eq = s.IndexOf('=');
                if (eq > 0 && float.TryParse(s.Substring(0, eq), System.Globalization.NumberStyles.Float, ci, out float at)) steps.Add((at, s.Substring(eq + 1).Replace('_', ' ')));
            }
            steps.Sort((a, b) => a.at != b.at ? a.at.CompareTo(b.at) : (a.cmd == null ? 1 : 0) - (b.cmd == null ? 1 : 0));
            foreach (var (at, cmd) in steps)
            {
                while (Time.realtimeSinceStartup < at) yield return null;
                if (cmd != null) { Debug.Log($"[Vice] shot cmd {cmd}: {ViceConsole.Run(cmd)}"); continue; }
                string path = System.IO.Path.Combine(ViceArgs.Shot, $"shot-{at:0}.png");
                ScreenCapture.CaptureScreenshot(path);   // written at the end of this frame
                Debug.Log($"[Vice] shot {path}");
            }
        }
    }
}
