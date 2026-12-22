using System.Collections.Generic;
using Unity.Mathematics;

/// GPS router on the traffic lane graph (TrafficGraph.Blob: already moved to world space by TownLayout.GraphOffset).
/// A* over directed lanes (one-way and lane direction honoured, successors only), cost = travel time (length / speed limit),
/// heuristic = straight distance / the fastest lane. Start and goal snap to every road lane within SnapBand of the nearest
/// one, in either direction, so a player on foot or parked on the wrong side still gets a route; in a car the lanes against
/// its heading cost WrongWay (600) s more: a car never starts against itself unless no other start exists. The A* layout (binary heap, g / from arrays reused per call) is the ViceMapLab
/// RoadNetwork router moved from junction nodes to lanes. One instance per HUD (its buffers are not shared).
public sealed class LaneRouter
{
    public const float SnapBand = 14f, SnapMax = 160f, WrongWay = 600f, OffRoadGoal = 4f;

    float[] m_G; int[] m_From; bool[] m_Closed;
    float4[] m_Box;                      // per lane xz bounds (min x, min z, max x, max z)
    float m_VMax = 1f;
    readonly List<(float f, int n)> m_Heap = new();
    readonly List<(int lane, float s, float cost)> m_Start = new(), m_Goal = new();
    readonly List<int> m_Lanes = new();
    readonly List<(int lane, float s, float d)> m_Snap = new();

    /// Lanes of the last route, start lane first (tests check each is a successor of the one before).
    public IReadOnlyList<int> Lanes => m_Lanes;
    public float LastLength { get; private set; }

    void Prepare(ref LaneGraph g)
    {
        int n = g.Lanes.Length;
        if (m_Box != null && m_Box.Length == n) return;
        m_Box = new float4[n]; m_G = new float[n + 1]; m_From = new int[n + 1]; m_Closed = new bool[n + 1];
        m_VMax = 1f;
        for (int i = 0; i < n; i++)
        {
            ref var l = ref g.Lanes[i];
            var b = new float4(float.MaxValue, float.MaxValue, float.MinValue, float.MinValue);
            for (int p = l.Pt0; p < l.Pt0 + l.PtN; p++) { var q = g.Pts[p].xz; b.xy = math.min(b.xy, q); b.zw = math.max(b.zw, q); }
            m_Box[i] = b;
            m_VMax = math.max(m_VMax, l.Speed);
        }
    }

    static float Speed(ref LaneGraph g, int lane) => math.max(1f, g.Lanes[lane].Speed);

    /// Road lanes (not junction connectors) within SnapBand of the nearest one: (lane, arc length, extra cost s).
    void Snap(ref LaneGraph g, float3 p, float2 heading, List<(int, float, float)> outList)
    {
        outList.Clear();
        int n = g.Lanes.Length;
        float best = float.MaxValue;
        var dist = m_Snap; dist.Clear();
        for (int i = 0; i < n; i++)
        {
            if (g.Lanes[i].Junction >= 0 || g.Lanes[i].PtN < 2) continue;
            var b = m_Box[i];
            float2 c = math.clamp(p.xz, b.xy, b.zw);
            float bd = math.distance(c, p.xz);
            if (bd > math.min(best + SnapBand, SnapMax)) continue;
            float s = LaneMath.Project(ref g, i, p, out _);
            LaneMath.Pose(ref g, i, s, out var at, out var t);
            float d = math.distance(at.xz, p.xz);
            if (d > SnapMax) continue;
            best = math.min(best, d);
            float extra = d / m_VMax;
            if (math.lengthsq(heading) > 0.01f && math.dot(math.normalizesafe(t.xz), math.normalizesafe(heading)) < -0.3f) extra += WrongWay;
            dist.Add((i, s, extra));
        }
        foreach (var (lane, s, extra) in dist)
        {
            LaneMath.Pose(ref g, lane, s, out var at, out _);
            if (math.distance(at.xz, p.xz) <= best + SnapBand) outList.Add((lane, s, extra));
        }
    }

    /// Road route from -> to as a world polyline (y = 0), starting at the snapped start point. heading: a car's forward (xz)
    /// or zero on foot. False when either end is more than SnapMax from a road lane or no lane path joins them.
    public bool Route(ref LaneGraph g, float3 from, float3 to, float2 heading, List<float3> outPts)
    {
        outPts.Clear(); m_Lanes.Clear(); LastLength = 0;
        if (g.Lanes.Length == 0) return false;
        Prepare(ref g);
        Snap(ref g, from, heading, m_Start);
        Snap(ref g, to, float2.zero, m_Goal);
        if (m_Start.Count == 0 || m_Goal.Count == 0) return false;
        int n = g.Lanes.Length, T = n;
        for (int i = 0; i <= n; i++) { m_G[i] = float.MaxValue; m_From[i] = -1; m_Closed[i] = false; }
        int tGoal = -1, tStart = -1; float tStartS = 0, tGoalS = 0;   // the goal lane reached and, for a same-lane route, its start
        m_Heap.Clear();
        // g[lane] = time to reach the END of that lane
        foreach (var (lane, s, extra) in m_Start)
        {
            float c = (g.Lanes[lane].Length - s) / Speed(ref g, lane) + extra;
            if (c < m_G[lane]) { m_G[lane] = c; m_From[lane] = -1; Push(c + H(ref g, lane, to), lane); }
            foreach (var (gl, gs, gx) in m_Goal)
                if (gl == lane && gs >= s)
                {
                    float ct = (gs - s) / Speed(ref g, lane) + extra + gx;
                    if (ct < m_G[T]) { m_G[T] = ct; tGoal = gl; tStart = lane; tStartS = s; tGoalS = gs; Push(ct, T); }
                }
        }
        while (m_Heap.Count > 0)
        {
            int a = Pop();
            if (m_Closed[a]) continue;
            m_Closed[a] = true;
            if (a == T) break;
            ref var la = ref g.Lanes[a];
            for (int k = la.Succ0; k < la.Succ0 + la.SuccN; k++)
            {
                int m = g.Succs[k].Lane;
                foreach (var (gl, gs, gx) in m_Goal)
                    if (gl == m)
                    {
                        float ct = m_G[a] + gs / Speed(ref g, m) + gx;
                        if (ct < m_G[T]) { m_G[T] = ct; m_From[T] = a; tGoal = m; tStart = -1; tGoalS = gs; Push(ct, T); }
                    }
                float c = m_G[a] + g.Lanes[m].Length / Speed(ref g, m);
                if (c < m_G[m]) { m_G[m] = c; m_From[m] = a; Push(c + H(ref g, m, to), m); }
            }
        }
        if (tGoal < 0) return false;

        // lanes start -> goal
        if (tStart >= 0) m_Lanes.Add(tStart);
        else
        {
            for (int l = m_From[T]; l >= 0; l = m_From[l]) m_Lanes.Add(l);
            m_Lanes.Reverse();
            m_Lanes.Add(tGoal);
        }
        float startS = tStart >= 0 ? tStartS : StartS(m_Lanes[0]);
        for (int i = 0; i < m_Lanes.Count; i++)
        {
            int lane = m_Lanes[i];
            float s0 = i == 0 ? startS : 0f, s1 = i == m_Lanes.Count - 1 ? tGoalS : g.Lanes[lane].Length;
            AddLane(ref g, lane, s0, s1, outPts);
        }
        if (math.distance(outPts[outPts.Count - 1].xz, to.xz) > OffRoadGoal) outPts.Add(new float3(to.x, 0, to.z));   // off-road goal: last leg straight
        for (int i = 1; i < outPts.Count; i++) LastLength += math.distance(outPts[i].xz, outPts[i - 1].xz);
        return true;
    }

    float H(ref LaneGraph g, int lane, float3 to) { ref var l = ref g.Lanes[lane]; return math.distance(g.Pts[l.Pt0 + l.PtN - 1].xz, to.xz) / m_VMax; }

    /// Nearest point on any road lane (the waypoint snap). False when the graph is empty.
    public bool NearestRoad(ref LaneGraph g, float3 p, out float3 at)
    {
        at = p;
        if (g.Lanes.Length == 0) return false;
        Prepare(ref g);
        float best = float.MaxValue;
        for (int i = 0; i < g.Lanes.Length; i++)
        {
            if (g.Lanes[i].Junction >= 0 || g.Lanes[i].PtN < 2) continue;
            var b = m_Box[i];
            if (math.distance(math.clamp(p.xz, b.xy, b.zw), p.xz) >= best) continue;
            float s = LaneMath.Project(ref g, i, p, out _);
            LaneMath.Pose(ref g, i, s, out var q, out _);
            float d = math.distance(q.xz, p.xz);
            if (d < best) { best = d; at = new float3(q.x, 0, q.z); }
        }
        return best < float.MaxValue;
    }

    float StartS(int lane) { foreach (var (l, s, _) in m_Start) if (l == lane) return s; return 0f; }

    /// Lane polyline between arc lengths s0 and s1 (y = 0), without repeating the previous lane's end point.
    static void AddLane(ref LaneGraph g, int lane, float s0, float s1, List<float3> outPts)
    {
        ref var l = ref g.Lanes[lane];
        void Add(float3 p) { p.y = 0; if (outPts.Count == 0 || math.distancesq(outPts[outPts.Count - 1], p) > 0.25f) outPts.Add(p); }
        LaneMath.Pose(ref g, lane, s0, out var a, out _); Add(a);
        for (int p = l.Pt0; p < l.Pt0 + l.PtN; p++) if (g.PtS[p] > s0 && g.PtS[p] < s1) Add(g.Pts[p]);
        LaneMath.Pose(ref g, lane, s1, out var b, out _); Add(b);
    }

    void Push(float f, int n)
    {
        m_Heap.Add((f, n)); int i = m_Heap.Count - 1;
        while (i > 0) { int p = (i - 1) / 2; if (m_Heap[p].f <= m_Heap[i].f) break; (m_Heap[p], m_Heap[i]) = (m_Heap[i], m_Heap[p]); i = p; }
    }

    int Pop()
    {
        var top = m_Heap[0].n; int last = m_Heap.Count - 1;
        m_Heap[0] = m_Heap[last]; m_Heap.RemoveAt(last);
        int i = 0;
        while (true)
        {
            int l = i * 2 + 1, r = l + 1, s = i;
            if (l < m_Heap.Count && m_Heap[l].f < m_Heap[s].f) s = l;
            if (r < m_Heap.Count && m_Heap[r].f < m_Heap[s].f) s = r;
            if (s == i) break;
            (m_Heap[s], m_Heap[i]) = (m_Heap[i], m_Heap[s]); i = s;
        }
        return top;
    }
}

/// One GPS line (the lab's MapGps slot rules, per HUD instance): recalc at most every RecalcGap s, when the player strays
/// more than OffRoute m from the line or the target moves more than TargetMoved m; the driven part is trimmed so the line
/// starts at the player. Lane graph first; Town.Plan (Life's street planner) when the lane router finds nothing.
public sealed class GpsSlot
{
    public const float RecalcGap = 3f, OffRoute = 30f, TargetMoved = 15f, Arrive = 30f;
    public readonly List<float3> Points = new();
    public bool Active, Failed, ViaTown;
    public float3 Target, CalcTarget;
    public float LastCalc = -99f, Length;
    public int Recalcs;

    public void Clear() { Active = false; Points.Clear(); Length = 0; Failed = false; ViaTown = false; }

    /// The target was moved on purpose (even a little): the next Update recalculates at once.
    public void Invalidate() => CalcTarget = new float3(1e9f, 0, 1e9f);

    public void Update(LaneRouter router, ref LaneGraph g, float3 player, float3 target, float2 heading, float now)
    {
        if (!Active) { Active = true; LastCalc = -99f; Points.Clear(); Failed = false; }
        Target = target;
        bool need = Points.Count == 0 && !Failed;
        bool moved = math.distance(Target.xz, CalcTarget.xz) > TargetMoved;   // a new waypoint: at once, not after RecalcGap
        if (moved) need = true;
        if (ViaTown && now - LastCalc >= RecalcGap) need = true;   // on the Town.Plan fallback: try the lanes again
        float off = DistToLine(Points, player, out int seg, out float3 proj);
        if (Points.Count > 0 && off > OffRoute) need = true;
        if (need && (moved || now - LastCalc >= RecalcGap))
        {
            LastCalc = now; CalcTarget = Target; Recalcs++;
            ViaTown = false;
            Failed = !router.Route(ref g, player, Target, heading, Points);
            if (Failed)
            {
                var route = new Unity.Collections.FixedList128Bytes<float3>();
                ViceLife.Town.Plan(player, Target, ViceLife.Town.N, ref route);
                Points.Clear();
                for (int i = 0; i < route.Length; i++) Points.Add(route[i]);
                ViaTown = Points.Count > 0;   // Failed stays set: the next try waits for RecalcGap like any recalc
            }
            if (Points.Count > 0) Points.Insert(0, new float3(player.x, 0, player.z));
            off = DistToLine(Points, player, out seg, out proj);
        }
        if (seg > 0) Points.RemoveRange(0, seg);
        if (Points.Count > 0 && off < OffRoute) Points[0] = proj;
        float len = 0; for (int i = 1; i < Points.Count; i++) len += math.distance(Points[i].xz, Points[i - 1].xz);
        Length = len;
    }

    public static float DistToLine(List<float3> pts, float3 p, out int seg, out float3 proj)
    {
        seg = 0; proj = p; float best = float.MaxValue;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            float2 a = pts[i].xz, ab = pts[i + 1].xz - a;
            float t = math.saturate(math.dot(p.xz - a, ab) / math.max(math.lengthsq(ab), 1e-4f));
            float2 c = a + ab * t; float d = math.distance(p.xz, c);
            if (d < best) { best = d; seg = i; proj = new float3(c.x, 0, c.y); }
        }
        return pts.Count < 2 ? float.MaxValue : best;
    }
}

/// The player's map waypoint (one per HUD; GTA rules): a click sets it on the nearest road lane, a click on it (within
/// clearRadius m) clears it, a click elsewhere moves it; reaching it within GpsSlot.Arrive clears it.
public sealed class MapWaypoint
{
    public bool Has;
    public float3 At;
    public int Version;   // bumped on every change: the GPS recalculates even for a small move

    public void Click(LaneRouter router, ref LaneGraph g, float3 world, float clearRadius)
    {
        if (Has && math.distance(world.xz, At.xz) <= clearRadius) { Clear(); return; }
        if (!router.NearestRoad(ref g, world, out var at)) return;
        At = at; Has = true; Version++;
    }

    public void Set(float3 p) { At = new float3(p.x, 0, p.z); Has = true; Version++; }
    public void Clear() { if (Has) Version++; Has = false; }
}
