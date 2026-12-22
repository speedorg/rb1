using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Scenes;
using UnityEngine;
using Unity.Netcode;
using Unity.Scripting.LifecycleManagement;

/// The one "load around players" system. Every cell SubScene has sections 1 collision, 2 near detail, 3 far LOD
/// (section 0 is empty and loads first). Each section gets one score per frame:
///   wanted:   score = bucket(kind) + importance * (1 - d / radius)      bucket: collision 3, detail 2, far 1
///   unwanted: score = -d / radius
/// d = distance from the cell rectangle to the viewer's look-ahead segment (position -> position + v * T).
/// Loads go in score order (collision first by bucket), MaxInFlight at a time. Loaded sections beyond
/// radius * Hysteresis unload. Above the memory budget, the loaded section with the lowest score is evicted
/// (only if it scores below the candidate). Far is wanted only where the cell's detail is not loaded yet.
[UpdateInGroup(typeof(InitializationSystemGroup))]
[UpdateBefore(typeof(SceneSystemGroup))]
public partial class CityStreamingSystem : SystemBase
{
    public enum S : byte { None, Requested, Loaded }

    struct Rec
    {
        public Entity Section;
        public S State;
        public float Score;
        public float CostMB;
        public double RequestedAt;
        public double LoadedAt;
    }

    // Read by the freeze system, the test driver and metrics.
    public byte[] CollisionReady = new byte[CityLayout.Cells * CityLayout.Cells]; // per world (server and clients share a process in tests)
    public bool CollisionOnly, CollisionAll;
    [AutoStaticsCleanup]
    public static int LoadsCompletedTotal, UnloadsTotal, EvictionsTotal, InFlight, LoadedCount, BudgetDenied;
    [AutoStaticsCleanup]
    public static float EstimatedMB, EstimatedMBHigh;
    [AutoStaticsCleanup]
    public static float LastLoadLatency, MaxLoadLatency;
    [AutoStaticsCleanup]
    public static int[] LoadedByKind = new int[CityLayout.KindCount];
    [AutoStaticsCleanup]
    public static bool Ready;            // all cell headers resolved
    [AutoStaticsCleanup]
    public static bool Settled;         // nothing wanted is missing and nothing in flight

    Entity[] m_Scene;
    Rec[,] m_Rec;
    CellSceneEntry[] m_Entries;
    int m_Resolved;
    readonly System.Collections.Generic.List<(float score, int cell, int kind)> m_Want = new();

    protected override void OnCreate()
    {
        StreamConfig.Parse();
        // a pure server needs every collision section and nothing else; a host or client streams around its viewers
        bool server = World.IsServer(), client = World.IsClient() || (World.Flags & WorldFlags.GameClient) != 0;
        CollisionOnly = StreamConfig.CollisionOnly || (server && !client);
        CollisionAll = StreamConfig.CollisionAll || server;
        RequireForUpdate<CellSceneEntry>();
    }

    static int SectionIndexOf(int kind) => kind + 1;

    protected override void OnUpdate()
    {
        if (!StreamConfig.Enabled) return;
        var world = World.Unmanaged;
        var em = EntityManager;
        double now = SystemAPI.Time.ElapsedTime;

        if (m_Scene == null)
        {
            var entries = SystemAPI.GetSingletonBuffer<CellSceneEntry>(true);
            m_Entries = entries.AsNativeArray().ToArray();
            int n = m_Entries.Length;
            m_Scene = new Entity[n];
            m_Rec = new Rec[n, CityLayout.KindCount];
            for (int i = 0; i < n; i++)
            {
                m_Scene[i] = SceneSystem.LoadSceneAsync(world, m_Entries[i].Scene,
                    new SceneSystem.LoadParameters { Flags = SceneLoadFlags.DisableAutoLoad });
                m_Rec[i, 0].CostMB = m_Entries[i].CostCollisionKB / 1024f;
                m_Rec[i, 1].CostMB = m_Entries[i].CostDetailKB / 1024f;
                m_Rec[i, 2].CostMB = m_Entries[i].CostFarKB / 1024f;
            }
            return;
        }

        int cells = m_Scene.Length;
        // Resolve section meta entities; section 0 (empty) is requested at once and stays loaded.
        if (m_Resolved < cells)
        {
            for (int i = 0; i < cells; i++)
            {
                if (m_Rec[i, 0].Section != Entity.Null) continue;
                if (!em.HasBuffer<ResolvedSectionEntity>(m_Scene[i])) continue;
                var secs = em.GetBuffer<ResolvedSectionEntity>(m_Scene[i]).AsNativeArray().ToArray();
                if (secs.Length == 0) continue;
                foreach (var s in secs)
                {
                    int idx = em.GetComponentData<SceneSectionData>(s.SectionEntity).SubSectionIndex;
                    if (idx == 0) { if (!em.HasComponent<RequestSceneLoaded>(s.SectionEntity)) em.AddComponentData(s.SectionEntity, new RequestSceneLoaded()); }
                    else if (idx >= 1 && idx <= CityLayout.KindCount) m_Rec[i, idx - 1].Section = s.SectionEntity;
                }
                m_Resolved++;
            }
            if (m_Resolved < cells) return;
            Ready = true;
        }

        // Viewers.
        if (!SystemAPI.TryGetSingletonBuffer<StreamViewer>(out var viewerBuf, true)) return;
        var viewers = viewerBuf.AsNativeArray().ToArray();

        // Update states of in-flight sections.
        InFlight = 0;
        for (int i = 0; i < cells; i++)
            for (int k = 0; k < CityLayout.KindCount; k++)
            {
                ref var r = ref m_Rec[i, k];
                if (r.State != S.Requested || r.Section == Entity.Null) continue;
                var st = SceneSystem.GetSectionStreamingState(world, r.Section);
                if (st == SceneSystem.SectionStreamingState.Loaded)
                {
                    r.State = S.Loaded;
                    r.LoadedAt = now;
                    LoadsCompletedTotal++;
                    LastLoadLatency = (float)(now - r.RequestedAt);
                    MaxLoadLatency = math.max(MaxLoadLatency, LastLoadLatency);
                }
                else if (st == SceneSystem.SectionStreamingState.FailedToLoad)
                {
                    Debug.LogError($"[Stream] section failed to load cell {i} kind {k}");
                    em.RemoveComponent<RequestSceneLoaded>(r.Section);
                    r.State = S.None;
                }
                else InFlight++;
            }

        // Score every section.
        m_Want.Clear();
        float[] radius = { StreamConfig.RadiusCollision, StreamConfig.RadiusDetail, StreamConfig.RadiusFar };
        float[] bucket = { 3f, 2f, 1f };
        for (int i = 0; i < cells; i++)
        {
            float2 mn = CityLayout.CellMin(m_Entries[i].Cell);
            float2 mx = mn + CityLayout.CellSize;
            float d = float.MaxValue, imp = 0;
            for (int v = 0; v < viewers.Length; v++)
            {
                float2 p = viewers[v].Pos.xz;
                float2 ahead = viewers[v].Vel.xz * StreamConfig.LookaheadSeconds;
                float len = math.length(ahead);
                if (len > StreamConfig.LookaheadMax) ahead *= StreamConfig.LookaheadMax / len;
                float dv = SegmentRectDistance(p, p + ahead, mn, mx);
                if (dv < d) { d = dv; imp = viewers[v].Importance; }
            }
            for (int k = 0; k < CityLayout.KindCount; k++)
            {
                ref var r = ref m_Rec[i, k];
                if (r.Section == Entity.Null) continue;
                float rad = radius[k];
                float dk = d;
                if (k == CityLayout.KindCollision && CollisionAll) dk = math.min(dk, rad * 0.5f);
                bool wanted = dk < rad;
                if (k != CityLayout.KindFar && !CityLayout.InLab(m_Entries[i].Cell)) { dk = float.MaxValue; wanted = false; }   // lab: far LOD only outside
                if (k != CityLayout.KindCollision && CollisionOnly) wanted = false;
                if (k == CityLayout.KindFar && m_Rec[i, CityLayout.KindDetail].State == S.Loaded) wanted = false;
                r.Score = wanted ? bucket[k] + imp * StreamConfig.ImportanceScale * math.saturate(1f - dk / rad) : -dk / math.max(rad, 1f);
                bool keep = wanted || dk < rad * StreamConfig.Hysteresis;
                if (k == CityLayout.KindFar && m_Rec[i, CityLayout.KindDetail].State == S.Loaded) keep = false;
                if (k != CityLayout.KindCollision && CollisionOnly) keep = false;
                if (r.State != S.None && !keep) Unload(ref r);
                else if (r.State == S.None && wanted) m_Want.Add((r.Score, i, k));
            }
        }

        // Requests in score order, within the in-flight limit and the memory budget.
        m_Want.Sort((a, b) => b.score.CompareTo(a.score));
        Recount();
        foreach (var w in m_Want)
        {
            if (InFlight >= StreamConfig.MaxInFlight) break;
            ref var r = ref m_Rec[w.cell, w.kind];
            while (EstimatedMB + r.CostMB > StreamConfig.BudgetMB)
            {
                if (!EvictLowest(w.score - StreamConfig.EvictMargin, now)) break;
            }
            if (EstimatedMB + r.CostMB > StreamConfig.BudgetMB) { BudgetDenied++; continue; }
            em.AddComponentData(r.Section, new RequestSceneLoaded());
            r.State = S.Requested;
            r.RequestedAt = now;
            InFlight++;
            Recount();
        }

        Settled = InFlight == 0 && m_Want.Count == 0;
        for (int i = 0; i < cells; i++)
        {
            int ci = CityLayout.CellIndex(m_Entries[i].Cell);
            CollisionReady[ci] = (byte)(m_Rec[i, CityLayout.KindCollision].State == S.Loaded ? 1 : 0);
        }
    }

    void Recount()
    {
        float mb = 0;
        int loaded = 0;
        for (int k = 0; k < CityLayout.KindCount; k++) LoadedByKind[k] = 0;
        for (int i = 0; i < m_Scene.Length; i++)
            for (int k = 0; k < CityLayout.KindCount; k++)
                if (m_Rec[i, k].State != S.None)
                {
                    mb += m_Rec[i, k].CostMB;
                    if (m_Rec[i, k].State == S.Loaded) { loaded++; LoadedByKind[k]++; }
                }
        EstimatedMB = mb;
        EstimatedMBHigh = math.max(EstimatedMBHigh, mb);
        LoadedCount = loaded;
    }

    bool EvictLowest(float belowScore, double now)
    {
        int bi = -1, bk = -1;
        float best = belowScore;
        for (int i = 0; i < m_Scene.Length; i++)
            for (int k = 0; k < CityLayout.KindCount; k++)
                if (m_Rec[i, k].State == S.Loaded && m_Rec[i, k].Score < best
                    && (m_Rec[i, k].Score < 0 || now - m_Rec[i, k].LoadedAt > StreamConfig.MinResidencySeconds))
                { best = m_Rec[i, k].Score; bi = i; bk = k; }
        if (bi < 0) return false;
        Unload(ref m_Rec[bi, bk]);
        EvictionsTotal++;
        Recount();
        return true;
    }

    void Unload(ref Rec r)
    {
        if (EntityManager.HasComponent<RequestSceneLoaded>(r.Section))
            EntityManager.RemoveComponent<RequestSceneLoaded>(r.Section);
        if (r.State == S.Requested) InFlight--;
        r.State = S.None;
        UnloadsTotal++;
        Recount();
    }

    static float SegmentRectDistance(float2 a, float2 b, float2 mn, float2 mx)
    {
        float best = float.MaxValue;
        for (int s = 0; s <= 4; s++)
        {
            float2 p = math.lerp(a, b, s / 4f);
            float2 q = math.clamp(p, mn, mx);
            best = math.min(best, math.distance(p, q));
        }
        return best;
    }

    /// Distance-independent query for the driver: is the collision under this point loaded?
    public bool IsCollisionReady(float3 p) => CollisionReady[CityLayout.CellIndex(CityLayout.CellOf(p))] != 0;

    /// True when the collision section under p is loaded in this world (false before the streamer exists).
    public static bool IsCollisionReady(World w, float3 p)
    {
        var s = w.GetExistingSystemManaged<CityStreamingSystem>();
        return s != null && s.IsCollisionReady(p);
    }

    /// Every collision section loaded (server start gate).
    public bool AllCollisionLoaded { get { if (m_Rec == null || m_Resolved < m_Scene.Length) return false; for (int i = 0; i < m_Scene.Length; i++) if (m_Rec[i, 0].State != S.Loaded && CityLayout.InLab(m_Entries[i].Cell)) return false; return true; } }
}
