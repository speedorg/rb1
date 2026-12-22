using System;
using UnityEngine;
using UnityEngine.Profiling;
using Unity.Scripting.LifecycleManagement;

/// Deck perf watch add-on to the deckbench (-vice-test deckbench). Debug only, no gameplay:
///   -dw-chaos <secs>    every <secs> after the bench starts: "carhit 11" (a car hits the walking player: car physics and
///                       a ragdoll on top of peds and traffic); the bench walks on once the player is up
///   -dw-profile <path>  development players only: Unity Profiler binary log (.raw) of -dw-frames frames (600), starting
///                       at -dw-profat seconds since start (62, inside the measured window); read with DeckWatchEditor.Top
public partial class DeckWatch : MonoBehaviour
{
    [AutoStaticsCleanup]
    static DeckWatch s_Self;
    float m_Chaos, m_NextChaos = -1f, m_ProfAt = 62f;
    int m_Frames = 600, m_Logged = -1;
    string m_Profile;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        var a = Environment.GetCommandLineArgs();
        if (Array.IndexOf(a, "-dw-chaos") < 0 && Array.IndexOf(a, "-dw-profile") < 0) return;
        if (s_Self != null) return;
        var go = new GameObject("DeckWatch");
        DontDestroyOnLoad(go);
        s_Self = go.AddComponent<DeckWatch>();
        s_Self.m_Chaos = F(a, "-dw-chaos", 0f);
        s_Self.m_ProfAt = F(a, "-dw-profat", 62f);
        s_Self.m_Frames = (int)F(a, "-dw-frames", 600f);
        int k = Array.IndexOf(a, "-dw-profile");
        s_Self.m_Profile = k >= 0 && k + 1 < a.Length ? a[k + 1] : null;
        Debug.Log($"[DeckWatch] chaos={s_Self.m_Chaos} profile={s_Self.m_Profile} at={s_Self.m_ProfAt} frames={s_Self.m_Frames} profilerSupported={Profiler.supported}");
    }

    static float F(string[] a, string k, float d)
    {
        int i = Array.IndexOf(a, k);
        return i >= 0 && i + 1 < a.Length && float.TryParse(a[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
    }

    void Update()
    {
        float now = Time.realtimeSinceStartup;
        if (m_Chaos > 0 && ViceCamera.HasTarget && now > 30f)
        {
            if (m_NextChaos < 0) m_NextChaos = now + m_Chaos;
            else if (now >= m_NextChaos) { m_NextChaos = now + m_Chaos; ViceConsole.Run("carhit 11"); }
        }
        if (m_Profile == null || !Profiler.supported) return;
        if (m_Logged < 0 && now >= m_ProfAt)
        {
            Profiler.maxUsedMemory = 256 * 1024 * 1024;
            Profiler.logFile = m_Profile;
            Profiler.enableBinaryLog = true;
            Profiler.enabled = true;
            m_Logged = 0;
            Debug.Log("[DeckWatch] profiling on");
        }
        else if (m_Logged >= 0 && Profiler.enabled && ++m_Logged >= m_Frames)
        {
            Profiler.enabled = false;
            Profiler.enableBinaryLog = false;
            Profiler.logFile = "";
            Debug.Log($"[DeckWatch] profiling off after {m_Logged} frames");
        }
    }
}
