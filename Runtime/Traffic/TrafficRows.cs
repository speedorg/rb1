using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

// =====================================================================================
// Super-dummy traffic: "lane rows" (lane, distance, speed) stepped by Burst jobs on OUR lane graph.
//   step:  counting sort by lane -> per-lane sort by S  -> junction gates (signals, give-way, don't block the box)
//          -> per-lane car following (IDM at 10 Hz, or Nagel-Schreckenberg cellular automaton at 1 Hz)
//          -> lane changes (sequential, claimed) -> parking in/out.
// Rows are plain arrays, not entities: 20,000 cars cost a few arrays, and the netcode sends rows, not ghosts.
// Promoted rows (near the player) mirror a physics car; their row only supplies the target acceleration.
// =====================================================================================

public enum RowModel : byte { Idm = 0, Ca = 1 }

public static class RowFlags { public const byte Promoted = 1, Parked = 2; }

/// Why a slow car is slow (for the gridlock report).
public static class Cause { public const byte None = 0, Leader = 1, Red = 2, GiveWay = 3, ExitFull = 4, Crossing = 5, Parking = 6; }

public struct Row
{
    public int Lane, Next, Id, Spot;   // Spot: reserved parking spot (-1 none)
    public float S, V, A;              // S = front bumper arc length on Lane
    public float Wait, LatOff, LcCool, ParkT, V0f;
    public uint Rng;
    public byte Flags, Cause;
}

public struct TrafficParams
{
    public RowModel Model;
    public float Dt;                       // row step (0.1 IDM, 1.0 CA)
    public float AMax, B, T, S0, Len;      // IDM
    public float CaCell, CaP;              // NaSch
    public float PedPulse;                 // zebra demand period, s (0 = no peds)
    public float ForceAfter;               // a minor-road car stops yielding to approaching (not committed) cars after this wait
    public float ParkChance;               // per lane entry
    public float AtLine;                   // a stopped car this close to the stop line is "at the line" (CA stops on cell borders)
    public static TrafficParams Default(RowModel m) => new TrafficParams
    {
        Model = m, Dt = m == RowModel.Idm ? 0.1f : 1f, AMax = 1.6f, B = 2.5f, T = 1.2f, S0 = 2f, Len = 4.5f, CaCell = 7.5f, CaP = 0.2f,
        PedPulse = 45f, ForceAfter = 12f, ParkChance = 0.2f, AtLine = m == RowModel.Idm ? 3f : 8f,
    };
}

public static class RowRng
{
    public static uint Next(ref uint s) { s ^= s << 13; s ^= s >> 17; s ^= s << 5; return s; }
    public static float F(ref uint s) => (Next(ref s) & 0xFFFFFF) / 16777216f;

    /// Random successor, straight twice as likely as a turn. Same rule for rows and promoted cars.
    public static int PickNext(ref LaneGraph g, int lane, ref uint rng)
    {
        ref var l = ref g.Lanes[lane];
        if (l.SuccN == 0) return -1;
        if (l.SuccN == 1) return g.Succs[l.Succ0].Lane;
        float tot = 0;
        for (int i = 0; i < l.SuccN; i++) tot += W(g.Succs[l.Succ0 + i].Turn);
        float r = F(ref rng) * tot;
        for (int i = 0; i < l.SuccN; i++) { r -= W(g.Succs[l.Succ0 + i].Turn); if (r <= 0) return g.Succs[l.Succ0 + i].Lane; }
        return g.Succs[l.Succ0 + l.SuccN - 1].Lane;
    }
    static float W(TurnType t) => t == TurnType.Straight ? 2f : t == TurnType.UTurn ? 0.1f : 1f;
}

/// Per-lane counters written only by that lane's job (no atomics): summed on demand.
public struct LaneStats { public int Clearance, RedRuns, GateOverruns, PedRuns, Entered, LaneChanges, Parked; public float VSum; public int VCount; public float HarshDv; }

public sealed class TrafficSim : IDisposable
{
    public BlobAssetReference<LaneGraph> Graph;
    public TrafficParams P;
    public NativeArray<Row> Rows;
    public NativeArray<int> Order, LaneStart, LaneCount, JLanes, JLane0, JLaneN;
    public NativeArray<float> SortedS, SortedV, TailS, LastEntry, ApproachDist, ApproachV, OpenSince;
    public NativeArray<byte> Gate, Claimed, Demand, SpotTaken, GateWhy; // GateWhy: 0 open/none, 1 light, 2 exit full, 3 claimed, 4 committed car, 5 approaching car
    public NativeArray<int> GateBy, OpenRow, PrevOpen;
    public NativeArray<int> LcWant, LaneSpot0, LaneSpotN, LaneSpots;
    public NativeArray<LaneStats> Stats;
    public NativeArray<float3> Pos;      // display position (row pose + lateral offset), refreshed by UpdatePositions
    public NativeArray<float3> Fwd;
    public float Time;
    public int Steps;
    public int NLanes, NJunctions;

    public TrafficSim(BlobAssetReference<LaneGraph> g, int cars, TrafficParams p, uint seed)
    {
        Graph = g; P = p;
        ref var G = ref g.Value;
        NLanes = G.Lanes.Length; NJunctions = G.Junctions.Length;
        var al = Allocator.Persistent;
        Rows = new NativeArray<Row>(cars, al); Order = new NativeArray<int>(cars, al);
        SortedS = new NativeArray<float>(cars, al); SortedV = new NativeArray<float>(cars, al);
        LcWant = new NativeArray<int>(cars, al); Pos = new NativeArray<float3>(cars, al); Fwd = new NativeArray<float3>(cars, al);
        LaneStart = new NativeArray<int>(NLanes, al); LaneCount = new NativeArray<int>(NLanes, al); TailS = new NativeArray<float>(NLanes, al); ApproachDist = new NativeArray<float>(NLanes, al); ApproachV = new NativeArray<float>(NLanes, al); OpenSince = new NativeArray<float>(NLanes, al);
        Gate = new NativeArray<byte>(NLanes, al); GateWhy = new NativeArray<byte>(NLanes, al); GateBy = new NativeArray<int>(NLanes, al); OpenRow = new NativeArray<int>(NLanes, al); PrevOpen = new NativeArray<int>(NLanes, al); for (int i = 0; i < NLanes; i++) OpenRow[i] = -1; Claimed = new NativeArray<byte>(NLanes, al); Stats = new NativeArray<LaneStats>(NLanes, al);
        Demand = new NativeArray<byte>(NJunctions, al); LastEntry = new NativeArray<float>(NJunctions, al);
        // junction -> connector lanes
        var cnt = new int[NJunctions];
        for (int i = 0; i < NLanes; i++) if (G.Lanes[i].Junction >= 0) cnt[G.Lanes[i].Junction]++;
        JLane0 = new NativeArray<int>(NJunctions, al); JLaneN = new NativeArray<int>(NJunctions, al);
        int acc = 0; for (int j = 0; j < NJunctions; j++) { JLane0[j] = acc; acc += cnt[j]; }
        JLanes = new NativeArray<int>(acc, al);
        var fill = new int[NJunctions];
        for (int i = 0; i < NLanes; i++) { int j = G.Lanes[i].Junction; if (j >= 0) { JLanes[JLane0[j] + fill[j]++] = i; } }
        for (int j = 0; j < NJunctions; j++) JLaneN[j] = cnt[j];
        // lane -> parking spots
        LaneSpot0 = new NativeArray<int>(NLanes, al); LaneSpotN = new NativeArray<int>(NLanes, al);
        LaneSpots = new NativeArray<int>(G.Parking.Length, al); SpotTaken = new NativeArray<byte>(G.Parking.Length, al);
        var sc = new int[NLanes]; for (int s = 0; s < G.Parking.Length; s++) sc[G.Parking[s].Lane]++;
        acc = 0; for (int i = 0; i < NLanes; i++) { LaneSpot0[i] = acc; acc += sc[i]; }
        var sf = new int[NLanes]; for (int s = 0; s < G.Parking.Length; s++) { int l = G.Parking[s].Lane; LaneSpots[LaneSpot0[l] + sf[l]++] = s; }
        for (int i = 0; i < NLanes; i++) LaneSpotN[i] = sc[i];
        Spawn(seed);
    }

    /// Uniform over road lanes, at least 9 m apart, random speed factor.
    void Spawn(uint seed)
    {
        ref var G = ref Graph.Value;
        var slots = new System.Collections.Generic.List<(int lane, float s)>();
        for (int i = 0; i < NLanes; i++)
        {
            if (G.Lanes[i].Junction >= 0) continue;
            if (!CityLayout.InLab(G.Pts[G.Lanes[i].Pt0]) || !CityLayout.InLab(G.Pts[G.Lanes[i].Pt0 + G.Lanes[i].PtN - 1])) continue;   // lab: start inside
            for (float s = 6f; s < G.Lanes[i].Length - 12f; s += 9f) slots.Add((i, s));
        }
        var rnd = new System.Random((int)seed);
        if (Rows.Length > slots.Count) throw new InvalidOperationException($"{Rows.Length} cars > {slots.Count} spawn slots");
        for (int i = slots.Count - 1; i > 0; i--) { int k = rnd.Next(i + 1); (slots[i], slots[k]) = (slots[k], slots[i]); }
        for (int c = 0; c < Rows.Length; c++)
        {
            uint rng = (uint)(seed * 747796405u + (uint)c * 2891336453u) | 1u;
            var (lane, s) = slots[c];
            var r = new Row { Lane = lane, S = s, V = G.Lanes[lane].Speed * 0.6f, Id = c, Spot = -1, Rng = rng, V0f = 0.85f + 0.25f * RowRng.F(ref rng) };
            r.Rng = rng; r.Next = RowRng.PickNext(ref G, lane, ref r.Rng);
            if (P.Model == RowModel.Ca) r.V = math.round(r.V / P.CaCell) * P.CaCell;
            Rows[c] = r;
        }
    }

    public JobHandle Step(JobHandle dep = default)
    {
        Time += P.Dt; Steps++;
        dep = new CountSortJob { Rows = Rows, Order = Order, LaneStart = LaneStart, LaneCount = LaneCount }.Schedule(dep);
        dep = new LaneSortJob { Rows = Rows, Order = Order, LaneStart = LaneStart, LaneCount = LaneCount, SortedS = SortedS, SortedV = SortedV, TailS = TailS }.Schedule(NLanes, 32, dep);
        dep = new GateJob { G = Graph, P = P, Time = Time, Rows = Rows, Order = Order, LaneStart = LaneStart, LaneCount = LaneCount, SortedS = SortedS, TailS = TailS,
            JLanes = JLanes, JLane0 = JLane0, JLaneN = JLaneN, Gate = Gate, Claimed = Claimed, Demand = Demand, GateWhy = GateWhy, GateBy = GateBy, ApproachDist = ApproachDist, ApproachV = ApproachV, SortedV = SortedV, OpenRow = OpenRow, PrevOpen = PrevOpen, OpenSince = OpenSince }.Schedule(NJunctions, 4, dep);
        dep = new FollowJob { G = Graph, P = P, Time = Time, Rows = Rows, Order = Order, LaneStart = LaneStart, LaneCount = LaneCount, SortedS = SortedS, SortedV = SortedV,
            TailS = TailS, ApproachDist = ApproachDist, ApproachV = ApproachV, Gate = Gate, LcWant = LcWant, Stats = Stats, LastEntry = LastEntry, LaneSpot0 = LaneSpot0, LaneSpotN = LaneSpotN, LaneSpots = LaneSpots, SpotTaken = SpotTaken }.Schedule(NLanes, 16, dep);
        dep = new LaneChangeParkJob { G = Graph, P = P, Rows = Rows, Order = Order, LaneStart = LaneStart, LaneCount = LaneCount, LcWant = LcWant, Claimed = Claimed, Stats = Stats, SpotTaken = SpotTaken }.Schedule(dep);
        return dep;
    }

    public JobHandle UpdatePositions(JobHandle dep = default) => new PoseJob { G = Graph, P = P, Rows = Rows, Pos = Pos, Fwd = Fwd }.Schedule(Rows.Length, 256, dep);

    public LaneStats SumStats()
    {
        var s = new LaneStats();
        foreach (var x in Stats) { s.RedRuns += x.RedRuns; s.Clearance += x.Clearance; s.GateOverruns += x.GateOverruns; s.PedRuns += x.PedRuns; s.Entered += x.Entered; s.LaneChanges += x.LaneChanges; s.Parked += x.Parked; s.VSum += x.VSum; s.VCount += x.VCount; s.HarshDv += x.HarshDv; }
        return s;
    }

    public void Dispose()
    {
        foreach (var a in new IDisposable[] { Rows, Order, LaneStart, LaneCount, JLanes, JLane0, JLaneN, SortedS, SortedV, TailS, LastEntry, ApproachDist, ApproachV, OpenSince, Gate, Claimed, Demand, SpotTaken, GateWhy, GateBy, OpenRow, PrevOpen, LcWant, LaneSpot0, LaneSpotN, LaneSpots, Stats, Pos, Fwd })
            a.Dispose();
    }

    // ================================================================= jobs

    [BurstCompile(CompileSynchronously = true)]
    struct CountSortJob : IJob
    {
        [ReadOnly] public NativeArray<Row> Rows;
        public NativeArray<int> Order, LaneStart, LaneCount;
        public void Execute()
        {
            for (int i = 0; i < LaneCount.Length; i++) LaneCount[i] = 0;
            for (int i = 0; i < Rows.Length; i++) { int l = Rows[i].Lane; if (l >= 0) LaneCount[l]++; }
            int acc = 0;
            for (int i = 0; i < LaneCount.Length; i++) { LaneStart[i] = acc; acc += LaneCount[i]; LaneCount[i] = 0; }
            for (int i = 0; i < Rows.Length; i++) { int l = Rows[i].Lane; if (l >= 0) Order[LaneStart[l] + LaneCount[l]++] = i; }
            for (int i = acc; i < Order.Length; i++) Order[i] = -1;
        }
    }

    /// Per lane: insertion sort by S descending (head first), snapshot S/V, tail S.
    [BurstCompile(CompileSynchronously = true)]
    struct LaneSortJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<Row> Rows;
        [NativeDisableParallelForRestriction] public NativeArray<int> Order;
        [NativeDisableParallelForRestriction] public NativeArray<float> SortedS, SortedV;
        [ReadOnly] public NativeArray<int> LaneStart, LaneCount;
        public NativeArray<float> TailS;
        public void Execute(int lane)
        {
            int a = LaneStart[lane], n = LaneCount[lane];
            for (int i = a + 1; i < a + n; i++)
            {
                int k = Order[i]; float s = Rows[k].S; int j = i - 1;
                while (j >= a && Rows[Order[j]].S < s) { Order[j + 1] = Order[j]; j--; }
                Order[j + 1] = k;
            }
            for (int i = a; i < a + n; i++) { SortedS[i] = Rows[Order[i]].S; SortedV[i] = Rows[Order[i]].V; }
            TailS[lane] = n > 0 ? SortedS[a + n - 1] : 1e9f;
        }
    }

    /// Per junction: which connector lanes may be entered this step. Signals, give-way conflicts (committed cars always
    /// block; approaching cars with right of way block within a time gap), exit space (don't block the box).
    [BurstCompile(CompileSynchronously = true)]
    struct GateJob : IJobParallelFor
    {
        public BlobAssetReference<LaneGraph> G;
        public TrafficParams P;
        public float Time;
        [ReadOnly] public NativeArray<Row> Rows;
        [ReadOnly] public NativeArray<int> Order, LaneStart, LaneCount, JLanes, JLane0, JLaneN;
        [ReadOnly] public NativeArray<float> SortedS, TailS;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Gate, Claimed, GateWhy;
        [NativeDisableParallelForRestriction] public NativeArray<int> GateBy, OpenRow, PrevOpen;
        public NativeArray<byte> Demand;

        [NativeDisableParallelForRestriction] public NativeArray<float> ApproachDist, ApproachV, OpenSince;
        [ReadOnly] public NativeArray<float> SortedV;

        /// A car on lane o is in (or cannot stop before) the conflict zone around otherS. When o must yield to me (iWin
        /// false means o wins), cars far enough before the zone are waiting for me and do not count.
        bool ZoneBusy(int o, float otherS, bool oWins)
        {
            int a = LaneStart[o], n = LaneCount[o];
            for (int i = a; i < a + n; i++)
            {
                float s = SortedS[i];
                if (s > otherS + P.Len + 2f) continue;           // past it
                if (oWins) return true;                            // it will not stop for me
                float vv = SortedV[i];
                if (s > otherS - 3.5f - vv * vv / 12f) return true; // too close to stop
            }
            return false;
        }

        /// The car at the head of a lane that feeds `c` and wants to enter it: row index, distance to the stop line.
        bool Candidate(ref LaneGraph g, int c, out int row, out float dist)
        {
            row = -1; dist = 1e9f;
            ref var l = ref g.Lanes[c];
            for (int i = 0; i < l.PredN; i++)
            {
                int p = g.Preds[l.Pred0 + i];
                if (LaneCount[p] == 0) continue;
                int h = Order[LaneStart[p]];
                if (Rows[h].Next != c) continue;
                float d = g.Lanes[p].Length - SortedS[LaneStart[p]];
                if (d < dist) { dist = d; row = h; }
            }
            return row >= 0;
        }


        void Eval(ref LaneGraph g, int c, int row, in Row r, float dist, bool starving, bool committed, ref byte demand)
        {
            ref var l = ref g.Lanes[c];
            float v = r.V;
            float window = 8f + v * v / (2f * P.B) + v * 1.5f;
            if (dist > window) return;
            bool open = true, lightOk = true; byte why = 0; int by = -1;
            if (l.Group >= 0)
            {
                var light = LaneMath.LightAt(ref g, l.Group, Time, out float rem, out float el);
                bool clearing = light == SignalLight.Red && el < LaneMath.ClearanceS - 0.5f && l.Turn != TurnType.Straight && dist < P.AtLine && v < 1f;
                if ((light == SignalLight.Red && !clearing) || light == SignalLight.RedYellow) open = false;
                else if (light == SignalLight.Yellow)
                {
                    bool cannotStop = dist < v * v / (2f * 4f);
                    bool makesIt = dist < v * rem;
                    bool waitingTurner = l.Turn != TurnType.Straight && dist < P.AtLine && rem > 1.5f; // turners waiting in the box clear on yellow
                    open = (cannotStop && makesIt) || waitingTurner;
                }
                if (!open) { why = 1; lightOk = false; }
            }
            bool claimBlocked = false;
            // exit space: the road lane after this connector must hold every car already on the connector plus this one
            if (open && l.SuccN > 0)
            {
                int e = g.Succs[l.Succ0].Lane;
                if (g.Lanes[e].Junction < 0)
                {
                    float space = LaneCount[e] > 0 ? TailS[e] : g.Lanes[e].Length + 20f;
                    if (space < (LaneCount[c] + 1) * (P.Len + P.S0) + 1f) { open = false; why = 2; by = e; }
                }
            }
            for (int k = l.Conf0; k < l.Conf0 + l.ConfN && lightOk; k++)
            {
                var cf = g.Conflicts[k];
                int o = cf.Other;
                // signalled turners may enter the box and wait before a conflict they must yield to (if there is room)
                bool boxable = cf.OtherWins != 0 && cf.Merge == 0 && l.Group >= 0 && l.Turn != TurnType.Straight
                               && cf.MyS - 3.5f > (LaneCount[c] + 1) * (P.Len + P.S0);
                byte w = 0;
                if (Claimed[o] != 0 && (r.Wait < P.ForceAfter || Claimed[o] == 2)) { w = 3; claimBlocked = true; }
                else if (ZoneBusy(o, cf.OtherS, cf.OtherWins != 0)) w = 4;
                else if (cf.OtherWins != 0 && r.Wait < P.ForceAfter && ApproachV[o] >= 2f)
                {
                    float etaO = (ApproachDist[o] + cf.OtherS) / ApproachV[o];
                    // gap acceptance: time for me to clear the conflict point (accelerating from v) plus 1.5 s
                    float dc = dist + cf.MyS + P.Len;
                    float tClear = (-v + math.sqrt(v * v + 2f * P.AMax * dc)) / P.AMax;
                    if (etaO < tClear + 1.5f) w = 5;
                }
                if (w == 0) continue;
                if (boxable && w != 3) continue; // enter and wait inside (FollowJob stops it before the conflict)
                if (open) { why = w; by = o; }
                open = false;
                if (claimBlocked) break;
            }
            if (committed && !open && lightOk) { open = true; why = 0; by = -1; } // started last step at the line: it goes (first in the order)
            GateWhy[c] = why; GateBy[c] = by;
            if (open && PrevOpen[c] != row) OpenSince[c] = Time;
            OpenRow[c] = open ? row : -1;
            // claim only when the car is about to cross the line (2 = stopped at the line and going now).
            // A starving car that is held only by space or traffic still reserves its lane so others stop feeding the jam.
            if (open) { Gate[c] = 1; if (dist < math.max(P.AtLine, v * 0.6f)) Claimed[c] = (byte)(v < 1f ? 2 : 1); }
            else
            {
                if (v < 0.5f) demand = 1;
                if (starving && lightOk && !claimBlocked) Claimed[c] = 2;
            }
        }

        public void Execute(int j)
        {
            ref var g = ref G.Value;
            int a = JLane0[j], n = JLaneN[j];
            for (int i = a; i < a + n; i++)
            {
                int c = JLanes[i];
                PrevOpen[c] = OpenRow[c]; OpenRow[c] = -1;
                Gate[c] = 0; Claimed[c] = 0; GateWhy[c] = 0; GateBy[c] = -1; ApproachDist[c] = 1e9f; ApproachV[c] = 0f;
                // who is coming into c (stopped or red-light cars are not coming)
                if (!Candidate(ref g, c, out int row, out float dist)) continue;
                float v = Rows[row].V;
                if (v < 2f) continue;
                ref var cl = ref g.Lanes[c];
                if (cl.Group >= 0) { var ll = LaneMath.LightAt(ref g, cl.Group, Time, out float rem); if (ll == SignalLight.Red || ll == SignalLight.RedYellow || (ll == SignalLight.Yellow && dist > v * rem)) continue; }
                if (dist > 8f + v * v / (2f * P.B) + v * 1.5f) continue;
                ApproachDist[c] = dist; ApproachV[c] = v;
            }
            byte demand = 0;
            ulong done = 0;
            // pass 0: cars already going (opened last step, moving) keep going; pass 1: cars that waited past ForceAfter at
            // the line go next and reserve their lane (zipper / courtesy, else a minor road merging into a queue starves);
            // pass 2: cars that started from the line last step; pass 3: everyone else by DOTS City priority, high first.
            for (int pass = 0; pass < 4; pass++)
                for (int prio = pass < 3 ? 0 : 5; prio >= (pass < 3 ? 0 : -5); prio--)
                    for (int i = a; i < a + n; i++)
                    {
                        int bit = i - a;
                        if (bit < 64 && (done & (1ul << bit)) != 0) continue;
                        int c = JLanes[i];
                        ref var l = ref g.Lanes[c];
                        if (pass == 3 && l.Priority != prio) continue;
                        if (!Candidate(ref g, c, out int row, out float dist)) continue;
                        var r = Rows[row];
                        bool committed = PrevOpen[c] == row && dist < math.max(P.AtLine, r.V * 0.6f) + 1f && Time - OpenSince[c] < 2f; // a crawling car does not hold the junction
                        if (pass < 3 && bit >= 64) continue;
                        if (pass == 0 && !(committed && r.V >= 1.5f)) continue;
                        if (pass == 1 && !(r.Wait > P.ForceAfter && dist < P.AtLine && r.V < 1f)) continue;
                        if (pass == 2 && !committed) continue;
                        if (bit < 64) done |= 1ul << bit;
                        Eval(ref g, c, row, r, dist, pass == 1, pass == 0 || pass == 2, ref demand);
                    }
            Demand[j] = demand;
        }
    }

    /// Per lane, head car first. IDM (or NaSch) against the leader, the stop line (closed gate), peds on crossings,
    /// a reserved parking spot. Moves cars across lane ends, picks the next lane, counts red runs.
    [BurstCompile(CompileSynchronously = true)]
    struct FollowJob : IJobParallelFor
    {
        public BlobAssetReference<LaneGraph> G;
        public TrafficParams P;
        public float Time;
        [NativeDisableParallelForRestriction] public NativeArray<Row> Rows;
        [ReadOnly] public NativeArray<int> Order, LaneStart, LaneCount, LaneSpot0, LaneSpotN, LaneSpots;
        [ReadOnly] public NativeArray<float> SortedS, SortedV, TailS, ApproachDist, ApproachV;
        [ReadOnly] public NativeArray<byte> Gate;
        [NativeDisableParallelForRestriction] public NativeArray<int> LcWant;
        [NativeDisableParallelForRestriction] public NativeArray<LaneStats> Stats;
        [NativeDisableParallelForRestriction] public NativeArray<float> LastEntry;
        [NativeDisableParallelForRestriction] public NativeArray<byte> SpotTaken;

        public void Execute(int lane)
        {
            ref var g = ref G.Value;
            int a = LaneStart[lane], n = LaneCount[lane];
            if (n == 0) return;
            var st = Stats[lane];
            ref var L = ref g.Lanes[lane];
            float dt = P.Dt;
            for (int idx = a; idx < a + n; idx++)
            {
                int ri = Order[idx];
                var r = Rows[ri];
                LcWant[ri] = -1;
                // ---- obstacles: leader in lane (pre-step snapshot), else stop line / next lane's tail
                float gap = 1e9f, lv = 0f; byte cause = Cause.None;
                if (idx > a) { gap = SortedS[idx - 1] - P.Len - r.S; lv = SortedV[idx - 1]; cause = Cause.Leader; }
                else if (r.Next >= 0)
                {
                    ref var N = ref g.Lanes[r.Next];
                    bool gated = N.Junction >= 0 && Gate[r.Next] == 0 && L.Junction != N.Junction; // gates only at the junction entry
                    if (gated)
                    {
                        gap = L.Length - r.S; lv = 0f;
                        cause = N.Group >= 0 && LaneMath.LightAt(ref g, N.Group, Time) != SignalLight.Green ? Cause.Red : Cause.GiveWay;
                    }
                    else
                    {
                        float rest = L.Length - r.S;
                        if (LaneCount[r.Next] > 0) { gap = rest + TailS[r.Next] - P.Len; lv = SortedV[LaneStart[r.Next] + LaneCount[r.Next] - 1]; cause = Cause.Leader; }
                        else if (N.SuccN == 1)
                        {
                            int nn = g.Succs[N.Succ0].Lane;
                            if (LaneCount[nn] > 0) { gap = rest + N.Length + TailS[nn] - P.Len; lv = SortedV[LaneStart[nn] + LaneCount[nn] - 1]; cause = Cause.Leader; }
                        }
                    }
                }
                else { gap = L.Length - r.S; lv = 0; } // dead end (none in the test town)
                // in-box yield (signalled turners): stop before a conflict point while the lane with right of way is busy
                if (L.Junction >= 0 && L.Group >= 0 && L.Turn != TurnType.Straight)
                    for (int k = L.Conf0; k < L.Conf0 + L.ConfN; k++)
                    {
                        var cf = g.Conflicts[k];
                        if (cf.OtherWins == 0 || cf.Merge != 0) continue;
                        float d = cf.MyS - 3.5f - r.S;
                        if (d < r.V * r.V / 12f) continue; // too close to stop: committed
                        if (d > gap) break;
                        int o = cf.Other; bool busy = false;
                        for (int i = LaneStart[o]; i < LaneStart[o] + LaneCount[o]; i++) if (SortedS[i] < cf.OtherS + P.Len + 2f) { busy = true; break; }
                        if (!busy && ApproachV[o] >= 2f)
                        {
                            float etaO = (ApproachDist[o] + cf.OtherS) / ApproachV[o];
                            float dc = cf.MyS - r.S + P.Len;
                            float tClear = (-r.V + math.sqrt(r.V * r.V + 2f * P.AMax * dc)) / P.AMax;
                            busy = etaO < tClear + 1.5f;
                        }
                        if (busy) { gap = math.max(0f, d); lv = 0; cause = Cause.GiveWay; break; }
                    }
                // pedestrians on crossings ahead (this lane, then the next one)
                float look = 45f;
                for (int k = L.Cross0; k < L.Cross0 + L.CrossN; k++)
                {
                    var cl = g.CrossingLanes[k];
                    float d = cl.S - r.S;
                    if (d < 1.5f || d > look) continue;
                    if (LaneMath.CrossingOpenForPeds(ref g, cl.Crossing, Time, P.PedPulse)) { if (d - 2.5f < gap) { gap = d - 2.5f; lv = 0; cause = Cause.Crossing; } break; }
                }
                if (idx == a && r.Next >= 0 && L.Length - r.S < look)
                {
                    ref var N = ref g.Lanes[r.Next];
                    for (int k = N.Cross0; k < N.Cross0 + N.CrossN; k++)
                    {
                        var cl = g.CrossingLanes[k];
                        float d = L.Length - r.S + cl.S;
                        if (d > look) break;
                        if (LaneMath.CrossingOpenForPeds(ref g, cl.Crossing, Time, P.PedPulse)) { if (d - 2.5f < gap) { gap = d - 2.5f; lv = 0; cause = Cause.Crossing; } break; }
                    }
                }
                // parking: reserved spot on this lane
                if (r.Spot >= 0)
                {
                    float d = g.Parking[r.Spot].S - r.S + P.S0; // stop with the front at the spot
                    if (d < gap) { gap = math.max(0f, d); lv = 0; cause = Cause.Parking; }
                }

                float v0 = L.Speed * r.V0f;
                if (r.Next >= 0) // slow down for the next lane's limit (turns)
                {
                    float vn = g.Lanes[r.Next].Speed * r.V0f;
                    v0 = math.min(v0, math.sqrt(vn * vn + 2f * P.B * math.max(0f, L.Length - r.S)));
                }
                float vOld = r.V;
                bool promoted = (r.Flags & RowFlags.Promoted) != 0;
                if (P.Model == RowModel.Idm || promoted)
                {
                    float v = r.V;
                    float sStar = P.S0 + math.max(0f, v * P.T + v * (v - lv) / (2f * math.sqrt(P.AMax * P.B)));
                    float gg = math.max(gap, 0.1f);
                    float acc = P.AMax * (1f - math.pow(v / math.max(v0, 0.1f), 4f) - (sStar / gg) * (sStar / gg));
                    acc = math.clamp(acc, -9f, P.AMax);
                    r.A = acc;
                    if (!promoted)
                    {
                        float v1 = math.max(0f, v + acc * dt);
                        float ds = (v + v1) * 0.5f * dt;
                        if (v + acc * dt < 0f) ds = v * v / (2f * -acc); // stops within the step
                        ds = math.min(ds, math.max(0f, gap - 0.2f)); // never through the obstacle
                        r.V = v1; r.S += ds;
                    }
                }
                else
                {
                    // Nagel-Schreckenberg: cells of CaCell metres, 1 step = 1 s
                    int vc = (int)math.round(r.V / P.CaCell);
                    int vmax = math.max(1, (int)math.round(v0 / P.CaCell));
                    int gapC = (int)math.floor(math.max(0f, gap - 0.2f) / P.CaCell); // conservative: never into the obstacle
                    vc = math.min(vc + 1, vmax);
                    vc = math.min(vc, gapC);
                    if (vc > 0 && RowRng.F(ref r.Rng) < P.CaP) vc--;
                    r.V = vc * P.CaCell; r.A = (r.V - vOld) / dt; r.S += vc * P.CaCell;
                }
                float dv = math.abs(r.V - vOld) / dt;
                if (dv > 3f) st.HarshDv += dt; // seconds spent at |accel| > 3 m/s² (looks: lurching)
                r.Wait = r.V < 0.3f ? r.Wait + dt : 0f;
                r.Cause = r.V < 0.3f ? (cause == Cause.None ? Cause.Leader : cause) : Cause.None;
                r.LatOff *= math.exp(-dt / 0.8f);
                if (math.abs(r.LatOff) < 0.01f) r.LatOff = 0;
                r.LcCool -= dt;
                st.VSum += r.V; st.VCount++;

                // ---- crossings run while peds walk (should not happen)
                for (int k = L.Cross0; k < L.Cross0 + L.CrossN; k++)
                {
                    var cl = g.CrossingLanes[k];
                    if (cl.S > r.S) break;
                    if (cl.S > r.S - (r.V * dt) && cl.S - (r.S - r.V * dt) > 1.5f && LaneMath.CrossingOpenForPeds(ref g, cl.Crossing, Time, P.PedPulse)) st.PedRuns++;
                }

                // ---- parking: arrive, or pick a free spot ahead on entry
                if (r.Spot >= 0 && !promoted && g.Parking[r.Spot].S - r.S < (P.Model == RowModel.Ca ? P.CaCell + P.S0 : 2.5f) && g.Parking[r.Spot].S - r.S > -2.5f && r.V < 0.8f)
                {
                    r.Lane = -1; r.Flags |= RowFlags.Parked; r.ParkT = 40f + 80f * RowRng.F(ref r.Rng); r.V = 0; st.Parked++;
                    Rows[ri] = r; continue;
                }

                // ---- cross lane ends (promoted rows are moved by the mirror, not here)
                while (!promoted && r.S >= g.Lanes[r.Lane].Length && r.Next >= 0)
                {
                    ref var cur = ref g.Lanes[r.Lane];
                    int nx = r.Next;
                    ref var N = ref g.Lanes[nx];
                    if (N.Junction >= 0 && cur.Junction != N.Junction)
                    {
                        if (Gate[nx] == 0) { st.GateOverruns++; r.S = cur.Length; r.V = 0; break; } // closed: clamp at the line
                        if (N.Group >= 0 && LaneMath.LightAt(ref g, N.Group, Time, out _, out float el) == SignalLight.Red)
                        {
                            if (el < LaneMath.ClearanceS && N.Turn != TurnType.Straight) st.Clearance++; else st.RedRuns++;
                        }
                        LastEntry[N.Junction] = Time;
                        st.Entered++;
                    }
                    r.S -= cur.Length; r.Lane = nx; r.Spot = -1;
                    r.Next = RowRng.PickNext(ref g, nx, ref r.Rng);
                    if (N.Junction < 0 && LaneSpotN[nx] > 0 && RowRng.F(ref r.Rng) < P.ParkChance) r.Spot = -2; // decide below
                }
                if (r.Spot == -2)
                {
                    r.Spot = -1;
                    for (int k = LaneSpot0[r.Lane]; k < LaneSpot0[r.Lane] + LaneSpotN[r.Lane]; k++)
                    {
                        int sp = LaneSpots[k];
                        if (SpotTaken[sp] == 0 && g.Parking[sp].S > r.S + 20f) { SpotTaken[sp] = 1; r.Spot = sp; break; } // only this lane's job touches its spots
                    }
                }
                if (r.S >= g.Lanes[r.Lane].Length && r.Next < 0) { r.S = g.Lanes[r.Lane].Length; r.V = 0; }

                // ---- lane change wish (IDM only): blocked by a slower leader, neighbour has a longer gap
                if (P.Model == RowModel.Idm && !promoted && r.Lane == lane && L.Junction < 0 && r.LcCool <= 0f && r.Spot < 0
                    && r.S > 8f && r.S < L.Length - 40f && cause == Cause.Leader && gap < 35f && lv < v0 - 2f)
                {
                    int best = -1; float bestGap = gap + 15f;
                    for (int side = 0; side < 2; side++)
                    {
                        int nb = side == 0 ? L.Left : L.Right;
                        if (nb < 0) continue;
                        float ng = GapAhead(nb, r.S);
                        if (ng > bestGap) { bestGap = ng; best = nb; }
                    }
                    if (best >= 0) LcWant[ri] = best;
                    r.LcCool = 2f;
                }
                Rows[ri] = r;
            }
            Stats[lane] = st;
        }

        float GapAhead(int lane, float s)
        {
            int a = LaneStart[lane], n = LaneCount[lane];
            float best = 1e9f;
            for (int i = a + n - 1; i >= a; i--) { if (SortedS[i] > s) { best = SortedS[i] - P.Len - s; break; } }
            return best;
        }
    }

    /// Sequential: apply lane changes (one per target lane per step, gap checks) and parking exits.
    [BurstCompile(CompileSynchronously = true)]
    struct LaneChangeParkJob : IJob
    {
        public BlobAssetReference<LaneGraph> G;
        public TrafficParams P;
        public NativeArray<Row> Rows;
        [ReadOnly] public NativeArray<int> Order, LaneStart, LaneCount;
        public NativeArray<int> LcWant;
        public NativeArray<byte> Claimed, SpotTaken;
        public NativeArray<LaneStats> Stats;

        bool Free(int lane, float s, float ahead, float behind)
        {
            int a = LaneStart[lane], n = LaneCount[lane];
            for (int i = a; i < a + n; i++)
            {
                var o = Rows[Order[i]];
                if (o.Lane != lane) continue;
                float d = o.S - s;
                if (d > 0 && d - P.Len < ahead) return false;
                if (d <= 0 && -d - P.Len < behind) return false;
            }
            return true;
        }

        public void Execute()
        {
            ref var g = ref G.Value;
            for (int i = 0; i < Claimed.Length; i++) Claimed[i] = 0;
            for (int i = 0; i < Rows.Length; i++)
            {
                var r = Rows[i];
                int t = LcWant[i];
                if (t >= 0 && r.Lane >= 0 && Claimed[t] == 0)
                {
                    float s = math.clamp(LaneMath.Project(ref g, t, PoseOf(ref g, r), out float lat), 0, g.Lanes[t].Length);
                    if (Free(t, s, math.max(8f, r.V * 0.9f), math.max(8f, r.V * 1.3f)))
                    {
                        Claimed[t] = 1;
                        var st = Stats[r.Lane]; st.LaneChanges++; Stats[r.Lane] = st;
                        r.LatOff = lat; // presentation starts where the car was and slides over
                        r.Lane = t; r.S = s; r.Next = RowRng.PickNext(ref g, t, ref r.Rng); r.LcCool = 6f;
                    }
                }
                if ((r.Flags & RowFlags.Parked) != 0)
                {
                    r.ParkT -= P.Dt;
                    if (r.ParkT <= 0)
                    {
                        var sp = g.Parking[r.Spot];
                        if (Free(sp.Lane, sp.S, 10f, 14f))
                        {
                            SpotTaken[r.Spot] = 0;
                            r.Flags &= unchecked((byte)~RowFlags.Parked);
                            r.Lane = sp.Lane; r.S = sp.S; r.V = 0; r.Spot = -1; r.LatOff = -3f; r.Wait = 0;
                            r.Next = RowRng.PickNext(ref g, sp.Lane, ref r.Rng);
                        }
                    }
                }
                Rows[i] = r;
            }
        }
    }

    public static float3 PoseOf(ref LaneGraph g, in Row r)
    {
        LaneMath.Pose(ref g, r.Lane, r.S, out var p, out _);
        return p;
    }

    [BurstCompile(CompileSynchronously = true)]
    struct PoseJob : IJobParallelFor
    {
        public BlobAssetReference<LaneGraph> G;
        public TrafficParams P;
        [ReadOnly] public NativeArray<Row> Rows;
        public NativeArray<float3> Pos, Fwd;
        public void Execute(int i)
        {
            ref var g = ref G.Value;
            var r = Rows[i];
            if (r.Lane < 0)
            {
                if (r.Spot >= 0) { Pos[i] = g.Parking[r.Spot].Pos; Fwd[i] = new float3(0, 0, 1); }
                return;
            }
            LaneMath.Pose(ref g, r.Lane, r.S, out var p, out var t);
            float3 left = new float3(-t.z, 0, t.x);
            Pos[i] = p + left * r.LatOff; Fwd[i] = t;
        }
    }
}
