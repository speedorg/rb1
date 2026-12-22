using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using Unity.Scripting.LifecycleManagement;

/// Software occlusion culling for Entities Graphics 7.0 (needs the 4-line hook in the embedded package, ViceOcclusion.cs).
///
/// Occluders are oriented boxes baked per SubScene section (OccluderSetAuthoring, written by CitySplitter from the
/// buildings' box colliders), so they load and unload with the geometry they stand for. Every frame:
///   1. OcclusionSystem (end of PresentationSystemGroup) copies the boxes of loaded sets near the camera.
///   2. Right before the target camera renders (RenderPipelineManager.beginCameraRendering, the camera's final matrices),
///      a Burst job picks the MaxOccluders boxes with the largest screen size, clips their front faces to the near plane
///      and rasterises them into a Width x Height view-depth buffer: a texel is written only when the face covers the
///      whole texel, with the face's farthest depth over that texel (conservative).
///   3. Entities Graphics' camera culling job rejects chunks and instances whose screen rectangle lies behind every
///      texel under it. Shadow and other views are never occlusion culled.
/// Same-frame depth from the exact culling camera and a conservative raster + test: nothing is hidden that any part of
/// an occluder does not cover in this very frame, so fast turns cannot pop (no reprojection, no previous-frame depth).
///
/// Console-style switches (static, set from code, `unity command script eval`, or -stream-Occlusion / -stream-OcclusionDebug):
///   OcclusionCulling.Enabled = true/false   runtime on/off
///   OcclusionCulling.Debug = true/false     overlay: the occlusion depth buffer and per-frame counters
public static partial class OcclusionCulling
{
    [AutoStaticsCleanup]
    public static bool Enabled;
    [AutoStaticsCleanup]
    public static bool Debug;
    [AutoStaticsCleanup]
    public static int Width = 128, Height = 72;     // depth buffer texels (NDC grid, any aspect)
    [AutoStaticsCleanup]
    public static int MaxOccluders = 128;           // boxes rasterised per frame (largest on screen first)
    [AutoStaticsCleanup]
    public static float MaxDistance = 600f;         // m, occluder sets farther than this are ignored
    [AutoStaticsCleanup]
    public static Camera Camera;                    // null = Camera.main
    [AutoStaticsCleanup]
    public static Camera ExtraCamera;               // split screen: a second view rasters its own depth before it culls
    [AutoStaticsCleanup]
    public static float DebugInflate;               // m, TEST ONLY: grows occluders when rasterising (breaks conservativeness on purpose)

    // per-frame stats (counters are from the previous frame's culling)
    [AutoStaticsCleanup]
    public static int Candidates, Occluders, Tested, Culled;
    [AutoStaticsCleanup]
    public static float CpuMs, GatherMs, RasterMs;

    [AutoStaticsCleanup]
    internal static NativeArray<float> DepthForDebug;
    [AutoStaticsCleanup]
    internal static OcclusionSystem Instance;

    /// Self-check of the last rendered frame (call at the end of a frame, after the camera rendered): for every 5th
    /// written texel, rays through 4 points inside the texel must hit an occluder box at a view depth <= the stored
    /// depth. Returns (texels written, rays tested, violations). A violation would hide something visible.
    public static int3 Validate() => Instance != null ? Instance.Validate() : default;

}

/// World-space oriented box: centre and three half-axis vectors.
public struct OccluderBox : IBufferElementData
{
    public float3 Center, AxisX, AxisY, AxisZ;
}

/// World bounds of one section's occluder set (for the coarse distance skip).
public struct OccluderSet : IComponentData
{
    public float3 Min, Max;
}

/// End of PresentationSystemGroup: gathers occluder candidates; the raster runs in beginCameraRendering.
[UpdateInGroup(typeof(PresentationSystemGroup), OrderLast = true)]
public unsafe partial class OcclusionSystem : SystemBase
{
    NativeList<OccluderBox> m_Candidates;
    NativeArray<float> m_Depth;
    NativeArray<int> m_Counters, m_Out;
    Camera m_Cam;
    float m_GatherMs;
    int m_W, m_H;
    float4x4 m_LastVP;
    float3 m_LastPos;
    bool m_LastValid;

    protected override void OnCreate()
    {
        m_Candidates = new NativeList<OccluderBox>(4096, Allocator.Persistent);
        m_Counters = new NativeArray<int>(2, Allocator.Persistent);
        m_Out = new NativeArray<int>(1, Allocator.Persistent);
        Resize();
        OcclusionCulling.Instance = this;
        RenderPipelineManager.beginCameraRendering += OnBeginCamera;
        RenderPipelineManager.endCameraRendering += OnEndCamera;
    }

    void Resize()
    {
        if (m_Depth.IsCreated) m_Depth.Dispose();
        m_W = math.max(8, OcclusionCulling.Width); m_H = math.max(8, OcclusionCulling.Height);
        m_Depth = new NativeArray<float>(m_W * m_H, Allocator.Persistent);
        OcclusionCulling.DepthForDebug = m_Depth;
    }

    protected override void OnDestroy()
    {
        RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
        RenderPipelineManager.endCameraRendering -= OnEndCamera;
        ViceOcclusion.Current.Data = default;
        OcclusionCulling.DepthForDebug = default;
        if (OcclusionCulling.Instance == this) OcclusionCulling.Instance = null;
        m_Candidates.Dispose(); m_Depth.Dispose(); m_Counters.Dispose(); m_Out.Dispose();
    }

    protected override void OnUpdate()
    {
        // culling counters of the previous frame
        OcclusionCulling.Tested = m_Counters[0]; OcclusionCulling.Culled = m_Counters[1];
        m_Counters[0] = m_Counters[1] = 0;
        ViceOcclusion.Current.Data.View.Enabled = 0;
        m_Candidates.Clear();
        m_LastValid = false;
        m_Cam = OcclusionCulling.Camera != null ? OcclusionCulling.Camera : Camera.main;
        if (!OcclusionCulling.Enabled || m_Cam == null || m_Cam.orthographic) { OcclusionCulling.Candidates = OcclusionCulling.Occluders = 0; OcclusionCulling.CpuMs = 0; return; }
        if (m_W != OcclusionCulling.Width || m_H != OcclusionCulling.Height) Resize();

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        float3 cam = m_Cam.transform.position;
        float maxD2 = OcclusionCulling.MaxDistance * OcclusionCulling.MaxDistance;
        foreach (var (set, boxes) in SystemAPI.Query<RefRO<OccluderSet>, DynamicBuffer<OccluderBox>>())
        {
            float3 q = math.clamp(cam, set.ValueRO.Min, set.ValueRO.Max);
            bool near = math.distancesq(q, cam) <= maxD2;
            if (!near && OcclusionCulling.ExtraCamera != null)
            {
                float3 c2 = OcclusionCulling.ExtraCamera.transform.position;
                near = math.distancesq(math.clamp(c2, set.ValueRO.Min, set.ValueRO.Max), c2) <= maxD2;
            }
            if (!near) continue;
            m_Candidates.AddRange(boxes.AsNativeArray());
        }
        OcclusionCulling.Candidates = m_Candidates.Length;
        m_GatherMs = Ms(t0);
        OcclusionCulling.GatherMs = m_GatherMs;
    }

    static float Ms(long t0) => (float)((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

    void OnBeginCamera(ScriptableRenderContext ctx, Camera camera)
    {
        if ((camera != m_Cam && camera != OcclusionCulling.ExtraCamera) || !OcclusionCulling.Enabled || !m_Depth.IsCreated) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        float4x4 vp = math.mul((float4x4)camera.projectionMatrix, (float4x4)camera.worldToCameraMatrix);
        float3 pos = camera.transform.position;
        new RasterJob
        {
            Boxes = m_Candidates.AsArray(), Depth = m_Depth, Out = m_Out, VP = vp, CamPos = pos,
            W = m_W, H = m_H, Max = math.max(1, OcclusionCulling.MaxOccluders), Near = math.max(camera.nearClipPlane, 0.05f),
            Inflate = OcclusionCulling.DebugInflate,
            // (radius / distance)^2 of a box one texel tall: texel angle = 2 tan(fov/2) / H
            MinScore = math.square(math.tan(math.radians(camera.fieldOfView) * 0.5f) * 2f / m_H),
        }.Run();
        m_LastVP = vp; m_LastPos = pos; m_LastValid = true;
        OcclusionCulling.Occluders = m_Out[0];
        OcclusionCulling.RasterMs = Ms(t0);
        OcclusionCulling.CpuMs = m_GatherMs + OcclusionCulling.RasterMs;
        ViceOcclusion.Current.Data = new ViceOcclusion.Published
        {
            CameraPos = pos,
            View = new ViceOcclusionView
            {
                Enabled = 1, Width = m_W, Height = m_H, ViewProj = vp,
                Depth = (float*)m_Depth.GetUnsafePtr(), Counters = (int*)m_Counters.GetUnsafePtr(),
            },
        };
    }

    void OnEndCamera(ScriptableRenderContext ctx, Camera camera)
    {
        if (camera == m_Cam || camera == OcclusionCulling.ExtraCamera) ViceOcclusion.Current.Data.View.Enabled = 0;
    }

    internal int3 Validate()
    {
        if (!m_LastValid) return default;
        var outv = new NativeArray<int>(3, Allocator.TempJob);
        var inv = math.inverse(m_LastVP);
        new ValidateJob
        {
            Boxes = m_Candidates.AsArray(), Depth = m_Depth, Out = outv, InvVP = inv, CamPos = m_LastPos,
            Fwd = Forward(inv, m_LastPos), W = m_W, H = m_H,
        }.Run();
        var r = new int3(outv[0], outv[1], outv[2]);
        outv.Dispose();
        return r;
    }

    /// Camera forward from the inverse view-projection: the far-plane centre minus the camera position.
    static float3 Forward(float4x4 inv, float3 pos)
    {
        var f = math.mul(inv, new float4(0, 0, 1, 1));
        return math.normalize(f.xyz / f.w - pos);
    }

    [BurstCompile]
    struct ValidateJob : IJob
    {
        [ReadOnly] public NativeArray<OccluderBox> Boxes;
        [ReadOnly] public NativeArray<float> Depth;
        public NativeArray<int> Out;
        public float4x4 InvVP;
        public float3 CamPos, Fwd;
        public int W, H;

        public void Execute()
        {
            int texels = 0, rays = 0, bad = 0;
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    float z = Depth[y * W + x];
                    if (z == float.MaxValue) continue;
                    texels++;
                    if ((x + y * 3) % 5 != 0) continue;
                    for (int s = 0; s < 4; s++)
                    {
                        float2 ndc = new float2((x + ((s & 1) != 0 ? 0.98f : 0.02f)) / W, (y + ((s & 2) != 0 ? 0.98f : 0.02f)) / H) * 2 - 1;
                        var a = math.mul(InvVP, new float4(ndc, -1, 1)); var b = math.mul(InvVP, new float4(ndc, 1, 1));
                        float3 o = a.xyz / a.w, dir = math.normalize(b.xyz / b.w - o);
                        float best = float.MaxValue;
                        for (int i = 0; i < Boxes.Length; i++) best = math.min(best, Hit(Boxes[i], o, dir));
                        rays++;
                        float hitDepth = best == float.MaxValue ? float.MaxValue : math.dot(o + dir * best - CamPos, Fwd);
                        if (hitDepth > z * 1.001f + 0.05f) bad++;
                    }
                }
            Out[0] = texels; Out[1] = rays; Out[2] = bad;
        }

        static float Hit(in OccluderBox bx, float3 o, float3 d)
        {
            float3 c = bx.Center - o;
            float t0 = 0, t1 = float.MaxValue;
            for (int k = 0; k < 3; k++)
            {
                float3 a = k == 0 ? bx.AxisX : k == 1 ? bx.AxisY : bx.AxisZ;
                float len = math.length(a);
                float3 n = a / len;
                float e = math.dot(n, c), f = math.dot(n, d);
                if (math.abs(f) > 1e-6f)
                {
                    float ta = (e + len) / f, tb = (e - len) / f;
                    if (ta > tb) { float t = ta; ta = tb; tb = t; }
                    t0 = math.max(t0, ta); t1 = math.min(t1, tb);
                    if (t0 > t1) return float.MaxValue;
                }
                else if (-e - len > 0 || -e + len < 0) return float.MaxValue;
            }
            return t0;
        }
    }

    [BurstCompile]
    struct RasterJob : IJob
    {
        [ReadOnly] public NativeArray<OccluderBox> Boxes;
        public NativeArray<float> Depth;
        public NativeArray<int> Out;
        public float4x4 VP;
        public float3 CamPos;
        public int W, H, Max;
        public float Near, Inflate, MinScore;

        public void Execute()
        {
            float* depth = (float*)Depth.GetUnsafePtr();
            for (int i = 0; i < W * H; i++) depth[i] = float.MaxValue;

            // side planes of the frustum from the matrix rows (clip-space w +- x, w +- y)
            var r0 = new float4(VP.c0.x, VP.c1.x, VP.c2.x, VP.c3.x);
            var r1 = new float4(VP.c0.y, VP.c1.y, VP.c2.y, VP.c3.y);
            var r3 = new float4(VP.c0.w, VP.c1.w, VP.c2.w, VP.c3.w);
            var planes = stackalloc float4[5];
            planes[0] = r3 + r0; planes[1] = r3 - r0; planes[2] = r3 + r1; planes[3] = r3 - r1; planes[4] = r3;
            for (int p = 0; p < 5; p++) planes[p] /= math.length(planes[p].xyz);

            // keep the Max boxes with the largest projected size (min-heap on score)
            int cap = math.min(Max, Boxes.Length);
            var heapScore = stackalloc float[math.max(cap, 1)];
            var heapIdx = stackalloc int[math.max(cap, 1)];
            int n = 0;
            for (int b = 0; b < Boxes.Length; b++)
            {
                var o = Boxes[b];
                float r2 = math.lengthsq(o.AxisX) + math.lengthsq(o.AxisY) + math.lengthsq(o.AxisZ);
                float r = math.sqrt(r2);
                bool outside = false;
                for (int p = 0; p < 5 && !outside; p++) outside = math.dot(planes[p].xyz, o.Center) + planes[p].w < -r;
                if (outside) continue;
                if (Inside(o, CamPos)) continue; // camera inside the box (inside a building): skip it
                float d2 = math.max(math.distancesq(o.Center, CamPos), 1f);
                float score = r2 / d2;
                if (score < MinScore) continue; // smaller than about one texel on screen: cannot cover a whole texel
                if (n < cap) { heapScore[n] = score; heapIdx[n] = b; SiftUp(heapScore, heapIdx, n); n++; }
                else if (score > heapScore[0]) { heapScore[0] = score; heapIdx[0] = b; SiftDown(heapScore, heapIdx, n, 0); }
            }
            // nearest first: later (farther) faces skip texels that are already nearer
            for (int i = 0; i < n; i++) heapScore[i] = math.distancesq(Boxes[heapIdx[i]].Center, CamPos);
            for (int i = 1; i < n; i++)
                for (int j = i; j > 0 && heapScore[j] < heapScore[j - 1]; j--)
                {
                    float ts = heapScore[j]; heapScore[j] = heapScore[j - 1]; heapScore[j - 1] = ts;
                    int ti = heapIdx[j]; heapIdx[j] = heapIdx[j - 1]; heapIdx[j - 1] = ti;
                }

            var lo = stackalloc float[H + 1];
            var hi = stackalloc float[H + 1];
            for (int i = 0; i < n; i++)
            {
                var o = Boxes[heapIdx[i]];
                if (Inflate > 0)
                {
                    o.AxisX += math.normalize(o.AxisX) * Inflate; o.AxisY += math.normalize(o.AxisY) * Inflate; o.AxisZ += math.normalize(o.AxisZ) * Inflate;
                }
                Face(o.Center, o.AxisX, o.AxisY, o.AxisZ, depth, lo, hi);
                Face(o.Center, -o.AxisX, o.AxisY, o.AxisZ, depth, lo, hi);
                Face(o.Center, o.AxisY, o.AxisZ, o.AxisX, depth, lo, hi);
                Face(o.Center, -o.AxisY, o.AxisZ, o.AxisX, depth, lo, hi);
                Face(o.Center, o.AxisZ, o.AxisX, o.AxisY, depth, lo, hi);
                Face(o.Center, -o.AxisZ, o.AxisX, o.AxisY, depth, lo, hi);
            }
            Out[0] = n;
        }

        static bool Inside(in OccluderBox o, float3 p)
        {
            float3 d = p - o.Center;
            return math.abs(math.dot(d, o.AxisX)) <= math.lengthsq(o.AxisX)
                && math.abs(math.dot(d, o.AxisY)) <= math.lengthsq(o.AxisY)
                && math.abs(math.dot(d, o.AxisZ)) <= math.lengthsq(o.AxisZ);
        }

        static void Swap(float* s, int* idx, int a, int b)
        {
            float ts = s[a]; s[a] = s[b]; s[b] = ts;
            int ti = idx[a]; idx[a] = idx[b]; idx[b] = ti;
        }

        static void SiftUp(float* s, int* idx, int i)
        {
            while (i > 0)
            {
                int p = (i - 1) / 2;
                if (s[p] <= s[i]) break;
                Swap(s, idx, p, i);
                i = p;
            }
        }

        static void SiftDown(float* s, int* idx, int n, int i)
        {
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < n && s[l] < s[m]) m = l;
                if (r < n && s[r] < s[m]) m = r;
                if (m == i) break;
                Swap(s, idx, m, i);
                i = m;
            }
        }

        /// One face of an oriented box: centre + n (the face normal half-axis), spanned by u and v.
        void Face(float3 c, float3 n, float3 u, float3 v, float* depth, float* lo, float* hi)
        {
            float3 fc = c + n;
            if (math.dot(CamPos - fc, n) <= 0) return; // back face
            var q = stackalloc float4[4];
            q[0] = math.mul(VP, new float4(fc - u - v, 1));
            q[1] = math.mul(VP, new float4(fc + u - v, 1));
            q[2] = math.mul(VP, new float4(fc + u + v, 1));
            q[3] = math.mul(VP, new float4(fc - u + v, 1));
            // clip against w >= Near (Sutherland-Hodgman), at most 5 vertices
            var cl = stackalloc float4[8];
            int m = 0;
            for (int i = 0; i < 4; i++)
            {
                float4 a = q[i], b = q[(i + 1) & 3];
                bool ina = a.w >= Near, inb = b.w >= Near;
                if (ina) cl[m++] = a;
                if (ina != inb) cl[m++] = math.lerp(a, b, (Near - a.w) / (b.w - a.w));
            }
            if (m < 3) return;
            // screen positions (texel units) and 1/w
            var sx = stackalloc float[8];
            var sy = stackalloc float[8];
            var iw = stackalloc float[8];
            float minY = float.MaxValue, maxY = float.MinValue, minX = float.MaxValue, maxX = float.MinValue;
            for (int i = 0; i < m; i++)
            {
                float w = cl[i].w;
                sx[i] = (cl[i].x / w * 0.5f + 0.5f) * W;
                sy[i] = (cl[i].y / w * 0.5f + 0.5f) * H;
                iw[i] = 1f / w;
                minX = math.min(minX, sx[i]); maxX = math.max(maxX, sx[i]);
                minY = math.min(minY, sy[i]); maxY = math.max(maxY, sy[i]);
            }
            if (maxX < 1 || minX > W - 1 || maxY < 1 || minY > H - 1) return;
            // 1/w is affine in screen space for a plane: fit it on the fan triangle with the largest area
            float area = 0, best = 0, A = 0, B = 0, C = 0;
            for (int i = 1; i + 1 < m; i++)
            {
                float den = (sx[i] - sx[0]) * (sy[i + 1] - sy[0]) - (sx[i + 1] - sx[0]) * (sy[i] - sy[0]);
                area += den;
                if (math.abs(den) > best)
                {
                    best = math.abs(den);
                    float di1 = iw[i] - iw[0], di2 = iw[i + 1] - iw[0];
                    A = (di1 * (sy[i + 1] - sy[0]) - di2 * (sy[i] - sy[0])) / den;
                    B = ((sx[i] - sx[0]) * di2 - (sx[i + 1] - sx[0]) * di1) / den;
                }
            }
            if (best < 1e-3f) return; // edge-on
            C = iw[0] - A * sx[0] - B * sy[0];
            float sgn = area >= 0 ? 1 : -1;

            int y0 = math.max(0, (int)math.floor(minY)), y1 = math.min(H, (int)math.ceil(maxY));
            for (int y = y0; y <= y1; y++)
            {
                float l = float.MinValue, h = float.MaxValue;
                for (int i = 0; i < m; i++)
                {
                    int j = i + 1 == m ? 0 : i + 1;
                    float ex = sx[j] - sx[i], ey = sy[j] - sy[i];
                    // inside when sgn * (ex * (y - ay) - ey * (x - ax)) >= 0
                    float k = ex * (y - sy[i]);
                    if (math.abs(ey) < 1e-6f) { if (sgn * k < 0) { l = 1; h = 0; } continue; }
                    float t = sx[i] + k / ey;               // the boundary x on this row
                    if (sgn * ey > 0) h = math.min(h, t); else l = math.max(l, t);
                }
                lo[y] = l; hi[y] = h;
            }
            float minA = math.min(A, 0), minB = math.min(B, 0);
            for (int y = y0; y < y1; y++)
            {
                int x0 = math.max(0, (int)math.ceil(math.max(lo[y], lo[y + 1])));
                int x1 = math.min(W, (int)math.floor(math.min(hi[y], hi[y + 1]))); // texel x is covered when x + 1 <= x1
                float* row = depth + y * W;
                for (int x = x0; x < x1; x++)
                {
                    float inv = A * x + B * y + C + minA + minB; // smallest 1/w over the texel = farthest depth
                    if (inv <= 1e-6f) continue;
                    float d = 1f / inv;
                    if (d < row[x]) row[x] = d;
                }
            }
        }
    }
}

/// Debug overlay (OcclusionCulling.Debug): the occlusion depth buffer top right (white = near, empty = clear) and counters.
public partial class OcclusionDebugOverlay : MonoBehaviour
{
    [AutoStaticsCleanup]
    static OcclusionDebugOverlay s_Instance;
    Texture2D m_Tex;
    Color32[] m_Px;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        if (s_Instance != null) return;
        var go = new GameObject("OcclusionDebugOverlay") { hideFlags = HideFlags.HideAndDontSave };
        DontDestroyOnLoad(go);
        s_Instance = go.AddComponent<OcclusionDebugOverlay>();
    }

    void OnGUI()
    {
        if (!OcclusionCulling.Debug) return;
        var d = OcclusionCulling.DepthForDebug;
        if (OcclusionCulling.Enabled && d.IsCreated && d.Length == OcclusionCulling.Width * OcclusionCulling.Height)
        {
            int w = OcclusionCulling.Width, h = OcclusionCulling.Height;
            if (m_Tex == null || m_Tex.width != w || m_Tex.height != h)
            {
                m_Tex = new Texture2D(w, h, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
                m_Px = new Color32[w * h];
            }
            for (int i = 0; i < m_Px.Length; i++)
            {
                float z = d[i];
                byte v = z == float.MaxValue ? (byte)0 : (byte)(255 * math.saturate(1f - z / OcclusionCulling.MaxDistance));
                m_Px[i] = z == float.MaxValue ? new Color32(0, 0, 0, 60) : new Color32(v, v, (byte)math.min(255, v + 40), 200);
            }
            m_Tex.SetPixels32(m_Px);
            m_Tex.Apply(false);
            float sw = Screen.width * 0.35f, sh = sw * h / w;
            // texture rows are bottom-up like NDC: draw flipped so the overlay matches the screen
            GUI.DrawTextureWithTexCoords(new Rect(Screen.width - sw - 10, 10, sw, sh), m_Tex, new Rect(0, 1, 1, -1));
        }
        GUI.Label(new Rect(10, 10, 700, 22),
            $"occlusion {(OcclusionCulling.Enabled ? "ON" : "off")}  occluders {OcclusionCulling.Occluders}/{OcclusionCulling.Candidates}  " +
            $"culled {OcclusionCulling.Culled}/{OcclusionCulling.Tested}  cpu {OcclusionCulling.CpuMs:0.000} ms");
    }
}
