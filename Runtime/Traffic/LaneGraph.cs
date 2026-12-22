using System;
using System.Collections.Generic;
using System.IO;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

// =====================================================================================
// OUR lane graph (engine-free data, Burst-readable blob). Source-agnostic: DOTS City paths, EasyRoads centrelines
// or a hand-drawn polyline all end up here (the "Path Adapter" idea from AstarIT/Gley).
//   lane      = one directed polyline with length, speed limit, successors (with turn type), left/right neighbours
//               for lane change; road lanes end at a stop line; junction connector lanes (AstarIT's connector
//               lanes) live inside the junction box and carry the signal group, priority and conflicts.
//   junction  = id, signal groups with phase steps (DOTS City light handlers), give-way via priority + conflicts
//               (Gley's give-way list), crossings (zebra or ped-signal), parking spots.
// Stored as LaneGraphData (flat arrays, own binary file) and built into a BlobAssetReference<LaneGraph> at load
// or by LaneGraphBaker in a subscene.
// =====================================================================================

public enum TurnType : byte { Straight = 0, Left = 1, Right = 2, UTurn = 3 }
public enum SignalLight : byte { Green = 0, Yellow = 1, Red = 2, RedYellow = 3 }

public struct LaneRec
{
    public int Pt0, PtN;          // polyline points [Pt0, Pt0+PtN)
    public float Length;          // m
    public float Speed;           // speed limit m/s
    public int Succ0, SuccN;      // successors
    public int Pred0, PredN;      // predecessors (for give-way look-back)
    public int Left, Right;       // neighbour lanes, same direction (lane change); -1 none
    public int Junction;          // -1 = road lane; else connector lane inside this junction
    public int Group;             // signal group gating entry (connector lanes only); -1 none
    public sbyte Priority;        // give-way rank (higher wins); DOTS City Path.Priority
    public TurnType Turn;         // connector lanes: turn made inside the junction
    public int Conf0, ConfN;      // conflicts with other connector lanes (same junction)
    public int Cross0, CrossN;    // crossings this lane passes (CrossingLane rows)
    public int Source;            // source path index (debug)
}

public struct Succ { public int Lane; public TurnType Turn; }

/// A pair of connector lanes whose polylines cross or merge. Other has right of way when OtherWins = 1.
public struct Conflict { public int Other; public float MyS, OtherS; public byte Merge; public byte OtherWins; }

public struct JunctionRec { public float3 Center; public int Group0, GroupN; public byte Signalled; public byte Roundabout; public float Offset; }

public struct SignalGroup { public int Step0, StepN; public float Cycle; public int Junction; }

public struct PhaseStep { public SignalLight State; public float Start, End; }

public struct CrossingRec { public float3 A, B; public int Junction; public int PedGroup; } // PedGroup: peds walk while that car group is Red; -1 = zebra

public struct CrossingLane { public int Crossing; public float S; }

public struct ParkingSpot { public float3 Pos; public float Yaw; public int Lane; public float S; }

public struct LaneGraph
{
    public BlobArray<LaneRec> Lanes;
    public BlobArray<float3> Pts;
    public BlobArray<float> PtS;       // cumulative arc length per point (lane-local, starts at 0)
    public BlobArray<Succ> Succs;
    public BlobArray<int> Preds;
    public BlobArray<Conflict> Conflicts;
    public BlobArray<JunctionRec> Junctions;
    public BlobArray<SignalGroup> Groups;
    public BlobArray<PhaseStep> Steps;
    public BlobArray<CrossingRec> Crossings;
    public BlobArray<CrossingLane> CrossingLanes;
    public BlobArray<ParkingSpot> Parking;
}

/// Singleton holding the graph.
public struct LaneGraphRef : IComponentData { public BlobAssetReference<LaneGraph> Value; }

public static class LaneMath
{
    /// Pose on a lane at arc length s (clamped). Binary search over the lane's cumulative arc lengths.
    public static void Pose(ref LaneGraph g, int lane, float s, out float3 pos, out float3 tangent)
    {
        ref var l = ref g.Lanes[lane];
        s = math.clamp(s, 0f, l.Length);
        int lo = l.Pt0, hi = l.Pt0 + l.PtN - 1;
        while (hi - lo > 1) { int mid = (lo + hi) >> 1; if (g.PtS[mid] <= s) lo = mid; else hi = mid; }
        float s0 = g.PtS[lo], s1 = g.PtS[hi];
        float t = s1 > s0 ? (s - s0) / (s1 - s0) : 0f;
        float3 a = g.Pts[lo], b = g.Pts[hi];
        pos = math.lerp(a, b, t);
        tangent = math.normalizesafe(b - a, new float3(0, 0, 1));
    }

    /// Nearest arc length on a lane to p, searched in a window around a guess (cheap per tick for a tracked car).
    public static float Project(ref LaneGraph g, int lane, float3 p, out float lateral)
    {
        ref var l = ref g.Lanes[lane];
        float best = float.MaxValue, bestS = 0, bestLat = 0;
        for (int i = l.Pt0; i < l.Pt0 + l.PtN - 1; i++)
        {
            float3 a = g.Pts[i], b = g.Pts[i + 1];
            float2 ab = (b - a).xz; float len2 = math.lengthsq(ab);
            float t = len2 > 1e-6f ? math.saturate(math.dot((p - a).xz, ab) / len2) : 0f;
            float2 q = a.xz + ab * t;
            float d = math.distancesq(q, p.xz);
            if (d < best)
            {
                best = d; bestS = math.lerp(g.PtS[i], g.PtS[i + 1], t);
                float2 dir = math.normalizesafe(ab); float2 rel = p.xz - q;
                bestLat = dir.x * rel.y - dir.y * rel.x; // + = left of travel direction
            }
        }
        lateral = bestLat;
        return bestS;
    }

    public static SignalLight LightAt(ref LaneGraph g, int group, float time)
    {
        if (group < 0) return SignalLight.Green;
        ref var sg = ref g.Groups[group];
        float t = time + g.Junctions[sg.Junction].Offset;
        t -= math.floor(t / sg.Cycle) * sg.Cycle;
        for (int i = sg.Step0; i < sg.Step0 + sg.StepN; i++)
            if (t >= g.Steps[i].Start && t < g.Steps[i].End) return g.Steps[i].State;
        return g.Steps[sg.Step0 + sg.StepN - 1].State;
    }

    /// SignalLight and seconds left in the current step.
    public static SignalLight LightAt(ref LaneGraph g, int group, float time, out float remaining) => LightAt(ref g, group, time, out remaining, out _);

    /// SignalLight, seconds left and seconds since this step began.
    public static SignalLight LightAt(ref LaneGraph g, int group, float time, out float remaining, out float elapsed)
    {
        remaining = 1e6f; elapsed = 1e6f;
        if (group < 0) return SignalLight.Green;
        ref var sg = ref g.Groups[group];
        float t = time + g.Junctions[sg.Junction].Offset;
        t -= math.floor(t / sg.Cycle) * sg.Cycle;
        for (int i = sg.Step0; i < sg.Step0 + sg.StepN; i++)
            if (t >= g.Steps[i].Start && t < g.Steps[i].End) { remaining = g.Steps[i].End - t; elapsed = t - g.Steps[i].Start; return g.Steps[i].State; }
        remaining = 0.01f; elapsed = 0f;
        return g.Steps[sg.Step0 + sg.StepN - 1].State;
    }

    /// Left/right turners already waiting at the line may clear in the first seconds of red (they would be waiting in
    /// the box in real traffic; the opposing flow has the same red). Not counted as a red run.
    public const float ClearanceS = 3f;

    /// Pedestrians on the crossing (no ped sim in this spike: synthetic demand pulses, phase by crossing id).
    /// Signal crossings: only while the cars facing it are red, 8 s of every 30 s. Zebra: 6 s of every pedPulse s.
    public static bool CrossingOpenForPeds(ref LaneGraph g, int crossing, float time, float pedPulse)
    {
        if (pedPulse <= 0) return false;
        ref var c = ref g.Crossings[crossing];
        float t = time + crossing * 7.31f;
        if (c.PedGroup >= 0)
        {
            if (LightAt(ref g, c.PedGroup, time) != SignalLight.Red) return false;
            t -= math.floor(t / 30f) * 30f;
            return t < 8f;
        }
        t -= math.floor(t / pedPulse) * pedPulse;
        return t < 6f;
    }
}

/// Managed flat form: what converters write and the runtime loads (binary, versioned). Also builds the blob.
[Serializable]
public class LaneGraphData
{
    public const int Version = 3;
    public List<LaneRec> Lanes = new();
    public List<float3> Pts = new();
    public List<float> PtS = new();
    public List<Succ> Succs = new();
    public List<int> Preds = new();
    public List<Conflict> Conflicts = new();
    public List<JunctionRec> Junctions = new();
    public List<SignalGroup> Groups = new();
    public List<PhaseStep> Steps = new();
    public List<CrossingRec> Crossings = new();
    public List<CrossingLane> CrossingLanes = new();
    public List<ParkingSpot> Parking = new();

    public BlobAssetReference<LaneGraph> ToBlob(Allocator alloc = Allocator.Persistent)
    {
        var b = new BlobBuilder(Allocator.Temp);
        ref var root = ref b.ConstructRoot<LaneGraph>();
        Fill(b, ref root.Lanes, Lanes); Fill(b, ref root.Pts, Pts); Fill(b, ref root.PtS, PtS); Fill(b, ref root.Succs, Succs);
        Fill(b, ref root.Preds, Preds); Fill(b, ref root.Conflicts, Conflicts); Fill(b, ref root.Junctions, Junctions);
        Fill(b, ref root.Groups, Groups); Fill(b, ref root.Steps, Steps); Fill(b, ref root.Crossings, Crossings);
        Fill(b, ref root.CrossingLanes, CrossingLanes); Fill(b, ref root.Parking, Parking);
        var r = b.CreateBlobAssetReference<LaneGraph>(alloc);
        b.Dispose();
        return r;
    }

    static void Fill<T>(BlobBuilder b, ref BlobArray<T> arr, List<T> src) where T : unmanaged
    {
        var a = b.Allocate(ref arr, src.Count);
        for (int i = 0; i < src.Count; i++) a[i] = src[i];
    }

    // ---------------------------------------------------------------- binary file (blittable structs written raw)
    public byte[] ToBytes()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(0x4C414E45); w.Write(Version);
        W(w, Lanes); W(w, Pts); W(w, PtS); W(w, Succs); W(w, Preds); W(w, Conflicts); W(w, Junctions); W(w, Groups); W(w, Steps);
        W(w, Crossings); W(w, CrossingLanes); W(w, Parking);
        return ms.ToArray();
    }

    public static LaneGraphData FromBytes(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var r = new BinaryReader(ms);
        if (r.ReadInt32() != 0x4C414E45) throw new InvalidDataException("not a lane graph");
        int v = r.ReadInt32(); if (v != Version) throw new InvalidDataException($"lane graph version {v}, need {Version}");
        var d = new LaneGraphData();
        R(r, d.Lanes); R(r, d.Pts); R(r, d.PtS); R(r, d.Succs); R(r, d.Preds); R(r, d.Conflicts); R(r, d.Junctions); R(r, d.Groups);
        R(r, d.Steps); R(r, d.Crossings); R(r, d.CrossingLanes); R(r, d.Parking);
        return d;
    }

    static unsafe void W<T>(BinaryWriter w, List<T> l) where T : unmanaged
    {
        w.Write(l.Count); w.Write(sizeof(T));
        var tmp = new byte[sizeof(T)];
        foreach (var x in l) { var v = x; fixed (byte* p = tmp) *(T*)p = v; w.Write(tmp); }
    }

    static unsafe void R<T>(BinaryReader r, List<T> l) where T : unmanaged
    {
        int n = r.ReadInt32(), sz = r.ReadInt32();
        if (sz != sizeof(T)) throw new InvalidDataException($"{typeof(T).Name} size {sz} != {sizeof(T)}");
        for (int i = 0; i < n; i++) { var b = r.ReadBytes(sz); fixed (byte* p = b) l.Add(*(T*)p); }
    }

    /// Moves every position by off (Vice: the converted town has line 0 at the origin; TownLayout centres it).
    public void Translate(float3 off)
    {
        for (int i = 0; i < Pts.Count; i++) Pts[i] += off;
        for (int i = 0; i < Junctions.Count; i++) { var j = Junctions[i]; j.Center += off; Junctions[i] = j; }
        for (int i = 0; i < Crossings.Count; i++) { var c = Crossings[i]; c.A += off; c.B += off; Crossings[i] = c; }
        for (int i = 0; i < Parking.Count; i++) { var c = Parking[i]; c.Pos += off; Parking[i] = c; }
    }

    // ---------------------------------------------------------------- tiling (scale tests: copies side by side)
    public LaneGraphData Tile(int nx, int nz, float3 step)
    {
        var o = new LaneGraphData();
        for (int tz = 0; tz < nz; tz++)
            for (int tx = 0; tx < nx; tx++)
            {
                float3 off = new float3(step.x * tx, 0, step.z * tz);
                int lo = o.Lanes.Count, po = o.Pts.Count, so = o.Succs.Count, pr = o.Preds.Count, co = o.Conflicts.Count, jo = o.Junctions.Count,
                    go = o.Groups.Count, sto = o.Steps.Count, cro = o.Crossings.Count, clo = o.CrossingLanes.Count;
                foreach (var l0 in Lanes)
                {
                    var l = l0;
                    l.Pt0 += po; l.Succ0 += so; l.Pred0 += pr; l.Conf0 += co; l.Cross0 += clo;
                    if (l.Left >= 0) l.Left += lo; if (l.Right >= 0) l.Right += lo;
                    if (l.Junction >= 0) l.Junction += jo; if (l.Group >= 0) l.Group += go;
                    o.Lanes.Add(l);
                }
                foreach (var p in Pts) o.Pts.Add(p + off);
                o.PtS.AddRange(PtS);
                foreach (var s in Succs) o.Succs.Add(new Succ { Lane = s.Lane + lo, Turn = s.Turn });
                foreach (var p in Preds) o.Preds.Add(p + lo);
                foreach (var c in Conflicts) { var x = c; x.Other += lo; o.Conflicts.Add(x); }
                foreach (var j in Junctions) { var x = j; x.Center += off; x.Group0 += go; x.Offset += 3.7f * (tx + 5 * tz); o.Junctions.Add(x); }
                foreach (var g in Groups) { var x = g; x.Step0 += sto; x.Junction += jo; o.Groups.Add(x); }
                o.Steps.AddRange(Steps);
                foreach (var c in Crossings) { var x = c; x.A += off; x.B += off; if (x.Junction >= 0) x.Junction += jo; if (x.PedGroup >= 0) x.PedGroup += go; o.Crossings.Add(x); }
                foreach (var c in CrossingLanes) { var x = c; x.Crossing += cro; o.CrossingLanes.Add(x); }
                foreach (var p in Parking) { var x = p; x.Pos += off; x.Lane += lo; o.Parking.Add(x); }
            }
        return o;
    }

    public string Summary()
    {
        int road = 0, conn = 0, sig = 0, lc = 0; float roadLen = 0;
        foreach (var l in Lanes) { if (l.Junction < 0) { road++; roadLen += l.Length; } else conn++; if (l.Group >= 0) sig++; if (l.Left >= 0 || l.Right >= 0) lc++; }
        int sj = 0, rj = 0; foreach (var j in Junctions) { if (j.Signalled != 0) sj++; if (j.Roundabout != 0) rj++; }
        return $"lanes {Lanes.Count} (road {road}, {roadLen / 1000f:F1} km; connector {conn}, signal-gated {sig}; with lane-change neighbour {lc}), " +
               $"succ {Succs.Count}, conflicts {Conflicts.Count}, junctions {Junctions.Count} (signalled {sj}, roundabout {rj}, give-way {Junctions.Count - sj - rj}), " +
               $"signal groups {Groups.Count}, crossings {Crossings.Count} ({CrossingLanes.Count} lane crossings), parking {Parking.Count}";
    }
}
