using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Cinemachine;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;
using UnityEngine.Rendering.Universal;

/// Steam Deck graphics budget bench (-vice-test deckbench, host role). The local player runs a fixed sidewalk loop
/// (town lines 1..4 x 2..4, 1,420 m) at BenchSpeed m/s; the third-person camera looks along the path. With -vice-split 1
/// a second view (right half, vertical split, 640x800 on the Deck) follows the same loop in the opposite direction:
/// a second Camera with its own CinemachineBrain on Cinemachine channel 1, a stream viewer and an occlusion camera of
/// its own. P2 is a camera-only viewer (no second character sim): the test measures rendering. Writes one JSON to
/// -vice-out after BenchWarm + BenchSecs and quits. Frame stats: FrameTimingManager (needs "Frame Timing Stats"),
/// in-frustum peds and cars per view within 250 m, render counters when the player publishes them.
public partial class DeckBench : MonoBehaviour
{
    public static bool Active => ViceArgs.Test == "deckbench";
    static readonly float2[] Loop = { new(-290, -140), new(140, -140), new(140, 140), new(-290, 140) };
    const float StartS = 215f;            // (-75, -140): mid-block on the south edge
    [AutoStaticsCleanup]
    static float s_Perimeter;
    [AutoStaticsCleanup]
    static DeckBench s_Self;

    float m_T0 = -1f;                     // bench clock start (after warmup)
    bool m_Started, m_Done;
    int m_Teleports;
    Camera m_Cam1, m_Cam2;
    CinemachineCamera m_Vcam2;
    readonly List<float> m_Frame = new(), m_Main = new(), m_Render = new(), m_Gpu = new(), m_Cpu = new();
    readonly List<int> m_Peds1 = new(), m_Cars1 = new(), m_Peds2 = new(), m_Cars2 = new();
    readonly FrameTiming[] m_Ft = new FrameTiming[1];
    ProfilerRecorder m_Draws, m_Tris, m_Brg, m_SetPass;
    long m_DrawSum, m_TriSum, m_BrgSum, m_SetPassSum; int m_RecN;
    readonly Plane[] m_Planes = new Plane[6];
    float m_NextLog;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        ViceArgs.Parse();
        if (!Active || s_Self != null) return;
        var go = new GameObject("DeckBench");
        DontDestroyOnLoad(go);
        s_Self = go.AddComponent<DeckBench>();
    }

    void Start()
    {
        s_Perimeter = 0;
        for (int i = 0; i < Loop.Length; i++) s_Perimeter += math.distance(Loop[i], Loop[(i + 1) % Loop.Length]);
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        m_Draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
        m_Tris = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count");
        m_Brg = ProfilerRecorder.StartNew(ProfilerCategory.Render, "BRG Draw Calls Count");
        m_SetPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
        Debug.Log($"[Bench] deckbench split={ViceArgs.Split} secs={ViceArgs.BenchSecs} speed={ViceArgs.BenchSpeed} peds={ViceArgs.Peds} traffic={ViceArgs.Traffic} api={SystemInfo.graphicsDeviceType} {Screen.width}x{Screen.height} workers={Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount}");
    }

    void OnDestroy() { m_Draws.Dispose(); m_Tris.Dispose(); m_Brg.Dispose(); m_SetPass.Dispose(); }

    /// Path pose at arc length s (wraps): position on the sidewalk and the walking direction.
    public static void PathPose(float s, out float3 pos, out float3 dir)
    {
        s = Mathf.Repeat(s, s_Perimeter);
        for (int i = 0; i < Loop.Length; i++)
        {
            float2 a = Loop[i], b = Loop[(i + 1) % Loop.Length];
            float len = math.distance(a, b);
            if (s <= len || i == Loop.Length - 1)
            {
                float2 d = (b - a) / len, p = a + d * math.min(s, len);
                pos = new float3(p.x, 0, p.y); dir = new float3(d.x, 0, d.y);
                return;
            }
            s -= len;
        }
        pos = default; dir = new float3(0, 0, 1);
    }

    static float BenchTime => s_Self != null && s_Self.m_T0 >= 0 ? Time.realtimeSinceStartup - s_Self.m_T0 : 0f;

    /// ClientInputSystem hook: steer the local player toward its moving path target; teleport when it falls 12 m behind.
    public static void Steer(EntityManager em, Entity player, ref CharInput ci)
    {
        if (s_Self == null || !s_Self.m_Started || s_Self.m_Done) return;
        PathPose(StartS + BenchTime * ViceArgs.BenchSpeed, out var target, out var dir);
        var pos = em.GetComponentData<LocalTransform>(player).Position;
        float3 to = target + dir * 2f - pos; to.y = 0;
        float d = math.length(to);
        ViceCamera.BenchYaw = math.degrees(math.atan2(dir.x, dir.z));
        if (d > 12f && Time.realtimeSinceStartup - s_Self.m_LastTp > 2f)
        {
            s_Self.m_LastTp = Time.realtimeSinceStartup; s_Self.m_Teleports++;
            ViceConsole.Run(string.Format(CultureInfo.InvariantCulture, "tp {0:F1} {1:F1}", target.x, target.z));
            return;
        }
        ci.Move = d > 0.3f ? (to / d).xz : float2.zero;
        ci.Sprint = (byte)(d > 4f ? 1 : 0);
    }
    float m_LastTp;

    float m_QuitAt = -1f;

    void Update()
    {
        if (m_Done) { if (m_QuitAt > 0 && Time.realtimeSinceStartup >= m_QuitAt) { m_QuitAt = -1f; ViceRun.QuitNow(0); } return; }
        float now = Time.realtimeSinceStartup;
        if (!m_Started)
        {
            // wait for the local player, then put it on the loop and give streaming BenchWarm seconds
            if (!ViceCamera.HasTarget || now < 8f) return;
            m_Started = true;
            PathPose(StartS, out var p0, out _);
            ViceConsole.Run(string.Format(CultureInfo.InvariantCulture, "tp {0:F1} {1:F1}", p0.x, p0.z));
            if (ViceArgs.Split) SetupSplit();
            m_T0 = Mathf.Max(now + ViceArgs.BenchWarm, ViceArgs.BenchAt);   // after the warmup, at a fixed time since start (MangoHud autostart_log)
            Debug.Log("[Bench] started");
            return;
        }
        if (now < m_T0) { if (ViceArgs.Split) PoseP2(0f); return; }
    }

    void LateUpdate()
    {
        if (!m_Started || m_Done) return;
        float t = BenchTime;
        if (ViceArgs.Split) PoseP2(t);
        if (Time.realtimeSinceStartup < m_T0) return;

        FrameTimingManager.CaptureFrameTimings();
        if (FrameTimingManager.GetLatestTimings(1, m_Ft) > 0)
        {
            if (m_Ft[0].cpuMainThreadFrameTime > 0) { m_Main.Add((float)m_Ft[0].cpuMainThreadFrameTime); m_Render.Add((float)m_Ft[0].cpuRenderThreadFrameTime); }
            if (m_Ft[0].gpuFrameTime > 0) m_Gpu.Add((float)m_Ft[0].gpuFrameTime); m_Cpu.Add((float)m_Ft[0].cpuFrameTime);
        }
        if (m_Frame.Count == 0) Debug.Log("[Bench] measuring");   // the Deck script starts MangoHud logging on this line
        m_Frame.Add(Time.unscaledDeltaTime * 1000f);
        if (m_Draws.Valid) { m_DrawSum += m_Draws.LastValue; m_TriSum += m_Tris.LastValue; m_BrgSum += m_Brg.LastValue; m_SetPassSum += m_SetPass.LastValue; m_RecN++; }
        if (Time.frameCount % 10 == 0) Count();
        if (Time.realtimeSinceStartup >= m_NextLog)
        {
            m_NextLog = Time.realtimeSinceStartup + 10f;
            int n = m_Frame.Count;
            Debug.Log($"[Bench] t={t:0} frames={n} lastms={(n > 0 ? m_Frame[n - 1] : 0):0.0} peds1={Last(m_Peds1)} cars1={Last(m_Cars1)} peds2={Last(m_Peds2)} cars2={Last(m_Cars2)} tps={m_Teleports}");
        }
        if (t >= ViceArgs.BenchSecs) Finish();
    }

    static int Last(List<int> l) => l.Count > 0 ? l[^1] : -1;

    // ---------------- split screen (two cameras, viewport rects, Cinemachine 3 channels)
    void SetupSplit()
    {
        m_Cam1 = Camera.main;
        m_Cam1.rect = new Rect(0, 0, 0.5f, 1);
        if (m_Cam1.TryGetComponent<CinemachineBrain>(out var b1)) b1.ChannelMask = OutputChannels.Default;
        var go = new GameObject("BenchCam2");
        m_Cam2 = go.AddComponent<Camera>();
        m_Cam2.CopyFrom(m_Cam1);
        m_Cam2.rect = new Rect(0.5f, 0, 0.5f, 1);
        var d1 = m_Cam1.GetUniversalAdditionalCameraData(); var d2 = m_Cam2.GetUniversalAdditionalCameraData();
        d2.renderPostProcessing = d1.renderPostProcessing; d2.antialiasing = d1.antialiasing; d2.renderShadows = d1.renderShadows;
        var b2 = go.AddComponent<CinemachineBrain>();
        b2.ChannelMask = OutputChannels.Channel01;
        var vgo = new GameObject("BenchVcam2");
        m_Vcam2 = vgo.AddComponent<CinemachineCamera>();
        m_Vcam2.OutputChannel = OutputChannels.Channel01;
        m_Vcam2.Lens = LensSettings.Default; m_Vcam2.Lens.FieldOfView = 65f; m_Vcam2.Lens.NearClipPlane = 0.2f; m_Vcam2.Lens.FarClipPlane = 3000f;
        m_Vcam2.Priority = 10;
        OcclusionCulling.ExtraCamera = m_Cam2;
        Debug.Log("[Bench] split: cam1 rect left half, cam2 right half, channel 1");
    }

    void PoseP2(float t)
    {
        if (m_Vcam2 == null) return;
        PathPose(StartS - t * ViceArgs.BenchSpeed, out var p, out var dir);
        dir = -dir;                                            // walks the loop the other way
        float3 eye = p + new float3(0, 2.3f, 0) - dir * 3.2f;  // third-person chase pose (about ViceCamera's hip view)
        m_Vcam2.transform.SetPositionAndRotation(eye, Quaternion.LookRotation((Vector3)dir + Vector3.down * 0.15f));
        StreamViewerSystem.Extra = new float4(p, 1);
    }

    // ---------------- on-screen counts (frustum, 250 m; occlusion not counted)
    void Count()
    {
        var w = ViceCamera.ClientWorld();
        if (w == null) return;
        var em = w.EntityManager;
        var cam1 = m_Cam1 != null ? m_Cam1 : Camera.main;
        if (cam1 == null) return;
        var peds = new NativeList<float3>(Allocator.Temp); var cars = new NativeList<float3>(Allocator.Temp);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<VisualOf>()))
        using (var es = q.ToEntityArray(Allocator.Temp))
            foreach (var e in es)
            {
                var v = em.GetComponentData<VisualOf>(e).Visual;
                if (em.Exists(v) && em.HasComponent<LocalToWorld>(v)) peds.Add(em.GetComponentData<LocalToWorld>(v).Position);
            }
        using (var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<LocalToWorld>() }, Any = new[] { ComponentType.ReadOnly<ViceCar>(), ComponentType.ReadOnly<TrafficRow>() } }))
        using (var xs = q.ToComponentDataArray<LocalToWorld>(Allocator.Temp))
            foreach (var x in xs) cars.Add(x.Position);
        m_Peds1.Add(InView(cam1, peds, 1f)); m_Cars1.Add(InView(cam1, cars, 2.5f));
        if (m_Cam2 != null) { m_Peds2.Add(InView(m_Cam2, peds, 1f)); m_Cars2.Add(InView(m_Cam2, cars, 2.5f)); }
    }

    int InView(Camera cam, NativeList<float3> pts, float r)
    {
        GeometryUtility.CalculateFrustumPlanes(cam, m_Planes);
        float3 c = cam.transform.position;
        int n = 0;
        foreach (var p in pts)
        {
            float3 q = p + new float3(0, 0.9f, 0);
            if (math.distancesq(q, c) > 250f * 250f) continue;
            bool inside = true;
            for (int i = 0; i < 6 && inside; i++) inside = m_Planes[i].GetDistanceToPoint(q) > -r;
            if (inside) n++;
        }
        return n;
    }

    // ---------------- result
    void Finish()
    {
        m_Done = true;
        var sb = new StringBuilder("{");
        var ci = CultureInfo.InvariantCulture;
        void Num(string k, double v) => sb.Append('"').Append(k).Append("\":").Append(v.ToString("0.###", ci)).Append(',');
        void Str(string k, string v) => sb.Append('"').Append(k).Append("\":\"").Append(v).Append("\",");
        void Stats(string k, List<float> l)
        {
            if (l.Count == 0) return;
            var a = l.ToArray(); System.Array.Sort(a);
            double sum = 0; foreach (var x in a) sum += x;
            Num(k + "Mean", sum / a.Length); Num(k + "P50", a[a.Length / 2]); Num(k + "P95", a[(int)(a.Length * 0.95)]);
            Num(k + "P99", a[(int)(a.Length * 0.99)]); Num(k + "Max", a[^1]);
        }
        double Mean(List<int> l) { if (l.Count == 0) return -1; double s = 0; foreach (var x in l) s += x; return s / l.Count; }
        Str("api", SystemInfo.graphicsDeviceType.ToString()); Str("gpu", SystemInfo.graphicsDeviceName);
        Num("split", ViceArgs.Split ? 1 : 0); Num("peds", ViceArgs.Peds); Num("traffic", ViceArgs.Traffic);
        Num("width", Screen.width); Num("height", Screen.height); Num("secs", BenchTime); Num("frames", m_Frame.Count);
        Num("fps", m_Frame.Count / math.max(0.001f, BenchTime)); Num("teleports", m_Teleports);
        Stats("frame", m_Frame); Stats("main", m_Main); Stats("render", m_Render); Stats("gpu", m_Gpu); Stats("cpu", m_Cpu);
        int over16 = 0, over25 = 0; foreach (var f in m_Frame) { if (f > 16.7f) over16++; if (f > 25f) over25++; }
        Num("over16pct", 100.0 * over16 / math.max(1, m_Frame.Count)); Num("over25pct", 100.0 * over25 / math.max(1, m_Frame.Count));
        Num("peds1", Mean(m_Peds1)); Num("cars1", Mean(m_Cars1)); Num("peds2", Mean(m_Peds2)); Num("cars2", Mean(m_Cars2));
        Num("occlusionMs", OcclusionCulling.CpuMs);
        if (m_RecN > 0) { Num("draws", (double)m_DrawSum / m_RecN); Num("brgDraws", (double)m_BrgSum / m_RecN); Num("setPass", (double)m_SetPassSum / m_RecN); Num("tris", (double)m_TriSum / m_RecN); }
        sb.Length--; sb.Append('}');
        var json = sb.ToString();
        Debug.Log("[Bench] RESULT " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out)) { try { File.WriteAllText(ViceArgs.Out, json + "\n"); } catch (System.Exception e) { Debug.LogError("[Bench] write: " + e.Message); } }
        m_QuitAt = Time.realtimeSinceStartup + 4f;   // MangoHud stops logging on RESULT and writes its CSV before the exit
    }
}
