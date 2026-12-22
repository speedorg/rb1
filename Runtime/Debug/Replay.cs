using System;
using System.Collections.Generic;
using System.IO;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Server replay buffer: the last 5 minutes of the simulation as frames (per tick: dynamic entity poses, player inputs,
/// events; the traffic/pedestrian row changes of that tick and the server's live row count). The saved file starts with the
/// full row table as it was at its first frame (the recorder keeps that base table as frames leave the ring). Saved to a binary file (console "replay save",
/// automatically on an invariant failure, and at the end of a headless run with -vice-replayout). The same build plays a
/// file back in viewer mode: -vice-role viewer -vice-replay file [-vice-replaycheck 1].
public static class ReplayFormat
{
    public const uint Magic = 0x33504552; // "REP3" (traffic rows on the lane graph: Block = lane, Next)
    public const int RingTicks = 5 * 60 * 60;

    public struct Dyn { public uint Id; public byte Kind, Color; public float3 Pos; public quaternion Rot; }
    public struct Row { public uint Id; public byte Kind, Color; public ushort Block; public short Next; public float S0, Speed; public uint Tick0; }
    public struct Input { public uint Player; public float2 Move; public byte Sprint; public uint Jump, Interact; public float Throttle, Steer, Brake; public byte Handbrake; }

    public sealed class Frame
    {
        public uint Tick;
        public List<Dyn> Dyns = new();
        public List<Input> Inputs = new();
        public List<string> Events = new();
        public List<Row> Rows;              // full table: only in a file's first frame
        public List<Row> RowSet = new();     // rows added or changed this tick
        public List<uint> RowGone = new();   // rows removed this tick
        public int RowCount;                 // live rows on the server after this tick (independent check)

        public Frame CloneShallow() => new() { Tick = Tick, Dyns = Dyns, Inputs = Inputs, Events = Events, Rows = Rows, RowSet = RowSet, RowGone = RowGone, RowCount = RowCount };
    }

    static void WRow(BinaryWriter bw, in Row r) { bw.Write(r.Id); bw.Write(r.Kind); bw.Write(r.Color); bw.Write(r.Block); bw.Write(r.Next); bw.Write(r.S0); bw.Write(r.Speed); bw.Write(r.Tick0); }
    static Row RRow(BinaryReader br) => new Row { Id = br.ReadUInt32(), Kind = br.ReadByte(), Color = br.ReadByte(), Block = br.ReadUInt16(), Next = br.ReadInt16(), S0 = br.ReadSingle(), Speed = br.ReadSingle(), Tick0 = br.ReadUInt32() };

    public static float3 RowPos(in Row r, uint tick, out quaternion rot)
    {
        float s = Lanes.S(r.S0, r.Tick0, r.Speed, tick);
        if (r.Kind == ViceKinds.Traffic) { TrafficGraph.CarPose(new TrafficRow { Lane = r.Block, Next = r.Next, S0 = r.S0, Tick0 = r.Tick0, Speed = r.Speed }, tick, out var p, out rot, out _); return p; }
        Lanes.PedPose(r.Block, s, out var pp, out var f);
        rot = quaternion.LookRotationSafe(r.Speed < 0 ? -f : f, math.up());
        return pp;
    }

    public static void Write(string path, IReadOnlyList<Frame> frames)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        using var bw = new BinaryWriter(File.Create(path));
        bw.Write(Magic); bw.Write(frames.Count);
        foreach (var f in frames)
        {
            bw.Write(f.Tick);
            bw.Write((ushort)f.Dyns.Count);
            foreach (var d in f.Dyns) { bw.Write(d.Id); bw.Write(d.Kind); bw.Write(d.Color); W(bw, d.Pos); W(bw, d.Rot.value); }
            bw.Write((ushort)f.Inputs.Count);
            foreach (var i in f.Inputs)
            {
                bw.Write(i.Player); bw.Write(i.Move.x); bw.Write(i.Move.y); bw.Write(i.Sprint); bw.Write(i.Jump); bw.Write(i.Interact);
                bw.Write(i.Throttle); bw.Write(i.Steer); bw.Write(i.Brake); bw.Write(i.Handbrake);
            }
            bw.Write((ushort)f.Events.Count);
            foreach (var e in f.Events) bw.Write(e);
            bw.Write(f.Rows != null ? f.Rows.Count : -1);
            if (f.Rows != null) foreach (var r in f.Rows) WRow(bw, r);
            bw.Write(f.RowSet.Count); foreach (var r in f.RowSet) WRow(bw, r);
            bw.Write(f.RowGone.Count); foreach (var id in f.RowGone) bw.Write(id);
            bw.Write(f.RowCount);
        }
    }

    public static List<Frame> Read(string path)
    {
        using var br = new BinaryReader(File.OpenRead(path));
        if (br.ReadUInt32() != Magic) throw new InvalidDataException("not a Vice replay: " + path);
        int n = br.ReadInt32();
        var list = new List<Frame>(n);
        for (int k = 0; k < n; k++)
        {
            var f = new Frame { Tick = br.ReadUInt32() };
            int nd = br.ReadUInt16();
            for (int i = 0; i < nd; i++)
                f.Dyns.Add(new Dyn { Id = br.ReadUInt32(), Kind = br.ReadByte(), Color = br.ReadByte(), Pos = R3(br), Rot = new quaternion(R4(br)) });
            int ni = br.ReadUInt16();
            for (int i = 0; i < ni; i++)
                f.Inputs.Add(new Input
                {
                    Player = br.ReadUInt32(), Move = new float2(br.ReadSingle(), br.ReadSingle()), Sprint = br.ReadByte(), Jump = br.ReadUInt32(), Interact = br.ReadUInt32(),
                    Throttle = br.ReadSingle(), Steer = br.ReadSingle(), Brake = br.ReadSingle(), Handbrake = br.ReadByte(),
                });
            int ne = br.ReadUInt16();
            for (int i = 0; i < ne; i++) f.Events.Add(br.ReadString());
            int nr = br.ReadInt32();
            if (nr >= 0) { f.Rows = new List<Row>(nr); for (int i = 0; i < nr; i++) f.Rows.Add(RRow(br)); }
            int ns = br.ReadInt32(); for (int i = 0; i < ns; i++) f.RowSet.Add(RRow(br));
            int ng = br.ReadInt32(); for (int i = 0; i < ng; i++) f.RowGone.Add(br.ReadUInt32());
            f.RowCount = br.ReadInt32();
            list.Add(f);
        }
        return list;
    }

    static void W(BinaryWriter b, float3 v) { b.Write(v.x); b.Write(v.y); b.Write(v.z); }
    static void W(BinaryWriter b, float4 v) { b.Write(v.x); b.Write(v.y); b.Write(v.z); b.Write(v.w); }
    static float3 R3(BinaryReader b) => new(b.ReadSingle(), b.ReadSingle(), b.ReadSingle());
    static float4 R4(BinaryReader b) => new(b.ReadSingle(), b.ReadSingle(), b.ReadSingle(), b.ReadSingle());
}

/// Server (or host): records one frame per simulated tick into the 5-minute ring.
/// The capture runs in Burst chunk jobs (the NetCode GhostSendSystem pattern: chunk jobs read the ghost/row chunks
/// and write native streams, the main thread only turns finished results into the managed frame): tick N schedules
/// the jobs after this tick's writers, tick N+1 (or Save) collects their output into frame N, so the host main
/// thread never walks the rows or waits on the jobs (they run while the rest of the frame renders).
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup), OrderLast = true)]
public partial class ReplayRecorderSystem : SystemBase
{
    [AutoStaticsCleanup]
    public static ReplayRecorderSystem Instance;
    readonly Queue<ReplayFormat.Frame> m_Ring = new();
    readonly List<string> m_PendingEvents = new();
    readonly Dictionary<uint, ReplayFormat.Row> m_Base = new(); // row table before the ring's oldest frame
    uint m_LastTick;
    public int Frames => m_Ring.Count + (m_Pending != null ? 1 : 0);

    // job side: last tick's row table and this tick's (swapped after each collect), outputs of the frame in flight
    EntityQuery m_DynQuery, m_PlayerQuery, m_RowQuery;
    NativeParallelHashMap<uint, ReplayFormat.Row> m_Last, m_Now;
    NativeQueue<ReplayFormat.Row> m_SetQueue;
    NativeList<ReplayFormat.Row> m_Set;
    NativeList<uint> m_Gone;
    NativeList<ReplayFormat.Dyn> m_Dyns;
    NativeList<ReplayFormat.Input> m_Inputs;
    NativeReference<int> m_RowCount;
    JobHandle m_Job;
    ReplayFormat.Frame m_Pending; // frame whose jobs are in flight

    protected override void OnCreate()
    {
        Instance = this;
        EventLog.Listener = (w, line) => { if (w == World) m_PendingEvents.Add(line); };
        RequireForUpdate<GameReady>();
        m_DynQuery = new EntityQueryBuilder(Allocator.Temp).WithAll<LocalTransform, GhostInstance>().WithAny<PlayerTag, ViceCar, PedWalker>().Build(this);
        m_PlayerQuery = new EntityQueryBuilder(Allocator.Temp).WithAll<CharInput, PlayerTag>().Build(this);
        m_RowQuery = new EntityQueryBuilder(Allocator.Temp).WithAny<TrafficRow, PedRow>().Build(this);
        m_Last = new NativeParallelHashMap<uint, ReplayFormat.Row>(4096, Allocator.Persistent);
        m_Now = new NativeParallelHashMap<uint, ReplayFormat.Row>(4096, Allocator.Persistent);
        m_SetQueue = new NativeQueue<ReplayFormat.Row>(Allocator.Persistent);
        m_Set = new NativeList<ReplayFormat.Row>(256, Allocator.Persistent);
        m_Gone = new NativeList<uint>(64, Allocator.Persistent);
        m_Dyns = new NativeList<ReplayFormat.Dyn>(256, Allocator.Persistent);
        m_Inputs = new NativeList<ReplayFormat.Input>(8, Allocator.Persistent);
        m_RowCount = new NativeReference<int>(Allocator.Persistent);
    }

    protected override void OnDestroy()
    {
        if (Instance == this) Instance = null;
        EventLog.Listener = null;
        m_Job.Complete();
        m_Last.Dispose(); m_Now.Dispose(); m_SetQueue.Dispose(); m_Set.Dispose(); m_Gone.Dispose();
        m_Dyns.Dispose(); m_Inputs.Dispose(); m_RowCount.Dispose();
    }

    protected override void OnUpdate()
    {
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        if (tick == m_LastTick) return;
        m_LastTick = tick;
        Collect(); // last tick's frame: its jobs finished long ago (they ran while the frame rendered)

        var f = new ReplayFormat.Frame { Tick = tick };
        f.Events.AddRange(m_PendingEvents);
        m_PendingEvents.Clear();
        m_Pending = f;

        int rows = m_RowQuery.CalculateEntityCountWithoutFiltering();
        if (m_Now.Capacity < rows) m_Now.Capacity = rows + rows / 2;
        var ent = SystemAPI.GetEntityTypeHandle();
        var dep = Dependency;
        var dyn = new CaptureDynsJob
        {
            Entities = ent, Transform = SystemAPI.GetComponentTypeHandle<LocalTransform>(true),
            Player = SystemAPI.GetComponentTypeHandle<PlayerTag>(true), Car = SystemAPI.GetComponentTypeHandle<ViceCar>(true), Out = m_Dyns,
        }.Schedule(m_DynQuery, dep);
        var inputs = new CaptureInputsJob
        {
            Entities = ent, Input = SystemAPI.GetComponentTypeHandle<CharInput>(true),
            Seat = SystemAPI.GetComponentLookup<PlayerSeat>(true), Vehicle = SystemAPI.GetComponentLookup<VehicleInput>(true), Out = m_Inputs,
        }.Schedule(m_PlayerQuery, dep);
        var diff = new DiffRowsJob
        {
            Entities = ent, Traffic = SystemAPI.GetComponentTypeHandle<TrafficRow>(true), Ped = SystemAPI.GetComponentTypeHandle<PedRow>(true),
            Last = m_Last, Now = m_Now.AsParallelWriter(), Set = m_SetQueue.AsParallelWriter(),
        }.ScheduleParallel(m_RowQuery, dep);
        diff = new FinishRowsJob { Last = m_Last, Now = m_Now, SetQueue = m_SetQueue, Set = m_Set, Gone = m_Gone, Count = m_RowCount }.Schedule(diff);
        m_Job = JobHandle.CombineDependencies(dyn, inputs, diff);
        Dependency = m_Job;
    }

    /// Completes the frame in flight and moves it into the ring.
    void Collect()
    {
        if (m_Pending == null) return;
        m_Job.Complete();
        var f = m_Pending;
        m_Pending = null;
        f.Dyns = ToList(m_Dyns); f.Inputs = ToList(m_Inputs); f.RowSet = ToList(m_Set); f.RowGone = ToList(m_Gone);
        f.RowCount = m_RowCount.Value;
        m_Dyns.Clear(); m_Inputs.Clear(); m_Set.Clear(); m_Gone.Clear();
        (m_Last, m_Now) = (m_Now, m_Last); // FinishRowsJob cleared the old table: it is next tick's Now
        m_Ring.Enqueue(f);
        while (m_Ring.Count > ReplayFormat.RingTicks) ApplyRows(m_Base, m_Ring.Dequeue());
    }

    static List<T> ToList<T>(NativeList<T> src) where T : unmanaged
    {
        if (src.Length == 0) return new List<T>();
        var a = new T[src.Length];
        src.AsArray().CopyTo(a);
        return new List<T>(a);
    }

    static ReplayFormat.Row Row(Entity e, in TrafficRow r) => new() { Id = Id(e), Kind = ViceKinds.Traffic, Color = r.Color, Block = r.Lane, Next = r.Next, S0 = r.S0, Speed = r.Speed, Tick0 = r.Tick0 };
    static ReplayFormat.Row Row(Entity e, in PedRow r) => new() { Id = Id(e), Kind = ViceKinds.PedRow, Color = r.Look, Block = r.Block, S0 = r.S0, Speed = r.Speed, Tick0 = r.Tick0 };
    static bool Same(in ReplayFormat.Row a, in ReplayFormat.Row b)
        => a.Id == b.Id && a.Kind == b.Kind && a.Color == b.Color && a.Block == b.Block && a.Next == b.Next && a.S0 == b.S0 && a.Speed == b.Speed && a.Tick0 == b.Tick0;

    [BurstCompile]
    struct CaptureDynsJob : IJobChunk
    {
        [ReadOnly] public EntityTypeHandle Entities;
        [ReadOnly] public ComponentTypeHandle<LocalTransform> Transform;
        [ReadOnly] public ComponentTypeHandle<PlayerTag> Player;
        [ReadOnly] public ComponentTypeHandle<ViceCar> Car;
        public NativeList<ReplayFormat.Dyn> Out;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            var ents = chunk.GetNativeArray(Entities);
            var xf = chunk.GetNativeArray(ref Transform);
            byte kind = chunk.Has(ref Player) ? ViceKinds.Player : chunk.Has(ref Car) ? ViceKinds.Car : ViceKinds.Ped;
            var cars = kind == ViceKinds.Car ? chunk.GetNativeArray(ref Car) : default;
            var it = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
            while (it.NextEntityIndex(out int i))
                Out.Add(new ReplayFormat.Dyn { Id = Id(ents[i]), Kind = kind, Color = kind == ViceKinds.Car ? cars[i].Color : (byte)0, Pos = xf[i].Position, Rot = xf[i].Rotation });
        }
    }

    [BurstCompile]
    struct CaptureInputsJob : IJobChunk
    {
        [ReadOnly] public EntityTypeHandle Entities;
        [ReadOnly] public ComponentTypeHandle<CharInput> Input;
        [ReadOnly] public ComponentLookup<PlayerSeat> Seat;
        [ReadOnly] public ComponentLookup<VehicleInput> Vehicle;
        public NativeList<ReplayFormat.Input> Out;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            var ents = chunk.GetNativeArray(Entities);
            var inputs = chunk.GetNativeArray(ref Input);
            var it = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
            while (it.NextEntityIndex(out int k))
            {
                var ci = inputs[k];
                var i = new ReplayFormat.Input { Player = Id(ents[k]), Move = ci.Move, Sprint = ci.Sprint, Jump = ci.Jump.Count, Interact = ci.Interact.Count };
                if (Seat.TryGetComponent(ents[k], out var seat) && seat.Car != Entity.Null && Vehicle.TryGetComponent(seat.Car, out var vi))
                {
                    i.Throttle = vi.Throttle; i.Steer = vi.Steer; i.Brake = vi.Brake; i.Handbrake = vi.Handbrake;
                }
                Out.Add(i);
            }
        }
    }

    /// Every row chunk in parallel: this tick's table, and the rows that differ from last tick's.
    [BurstCompile]
    struct DiffRowsJob : IJobChunk
    {
        [ReadOnly] public EntityTypeHandle Entities;
        [ReadOnly] public ComponentTypeHandle<TrafficRow> Traffic;
        [ReadOnly] public ComponentTypeHandle<PedRow> Ped;
        [ReadOnly] public NativeParallelHashMap<uint, ReplayFormat.Row> Last;
        public NativeParallelHashMap<uint, ReplayFormat.Row>.ParallelWriter Now;
        public NativeQueue<ReplayFormat.Row>.ParallelWriter Set;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            var ents = chunk.GetNativeArray(Entities);
            bool traffic = chunk.Has(ref Traffic);
            var tr = traffic ? chunk.GetNativeArray(ref Traffic) : default;
            var pr = chunk.Has(ref Ped) ? chunk.GetNativeArray(ref Ped) : default;
            var it = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
            while (it.NextEntityIndex(out int i))
            {
                var r = pr.IsCreated ? Row(ents[i], pr[i]) : Row(ents[i], tr[i]); // both: the ped row wins, as before
                Now.TryAdd(r.Id, r);
                if (!Last.TryGetValue(r.Id, out var old) || !Same(old, r)) Set.Enqueue(r);
            }
        }
    }

    /// After the diff: sorted RowSet, the rows gone since last tick, the live count; clears last tick's table.
    [BurstCompile]
    struct FinishRowsJob : IJob
    {
        public NativeParallelHashMap<uint, ReplayFormat.Row> Last;
        [ReadOnly] public NativeParallelHashMap<uint, ReplayFormat.Row> Now;
        public NativeQueue<ReplayFormat.Row> SetQueue;
        public NativeList<ReplayFormat.Row> Set;
        public NativeList<uint> Gone;
        public NativeReference<int> Count;

        public void Execute()
        {
            while (SetQueue.TryDequeue(out var r)) Set.Add(r);
            Set.Sort(new ById());
            foreach (var kv in Last) if (!Now.ContainsKey(kv.Key)) Gone.Add(kv.Key);
            Gone.Sort();
            Count.Value = Now.Count();
            Last.Clear();
        }
    }

    struct ById : IComparer<ReplayFormat.Row> { public int Compare(ReplayFormat.Row a, ReplayFormat.Row b) => a.Id.CompareTo(b.Id); }

    public static void ApplyRows(Dictionary<uint, ReplayFormat.Row> table, ReplayFormat.Frame f)
    {
        if (f.Rows != null) { table.Clear(); foreach (var r in f.Rows) table[r.Id] = r; }
        foreach (var r in f.RowSet) table[r.Id] = r;
        foreach (var id in f.RowGone) table.Remove(id);
    }

    static uint Id(Entity e) => (uint)e.Index;

    /// Writes the whole ring (oldest first); the first frame carries the full row table as of that frame.
    public string Save(string path = null)
    {
        path ??= Path.Combine(ViceArgs.LogDir, $"replay-{DateTime.Now:yyyyMMdd-HHmmss}.vrep");
        Collect();
        var frames = new List<ReplayFormat.Frame>(m_Ring);
        if (frames.Count == 0) return null;
        var table = new Dictionary<uint, ReplayFormat.Row>(m_Base);
        ApplyRows(table, frames[0]);
        var first = frames[0].CloneShallow();
        first.Rows = new List<ReplayFormat.Row>(table.Values);
        first.RowSet = new List<ReplayFormat.Row>(); first.RowGone = new List<uint>();
        frames[0] = first;
        ReplayFormat.Write(path, frames);
        Debug.Log($"[Vice] replay saved: {path} ({frames.Count} frames)");
        return path;
    }
}

public struct ReplayProxy : IComponentData { public uint Id; public byte Kind; }
public struct ReplayRowProxy : IComponentData { public ReplayFormat.Row Row; }

/// Viewer (local world): plays a replay file. Normal: real time (60 ticks/s), loops. Check mode
/// (-vice-replaycheck 1): one recorded tick per frame; after the transform systems it compares every shown entity with
/// the recorded pose (dynamic entities: recorded position; rows: lane position from the recorded row table), prints
/// REPLAY_CHECK pass/fail and quits with exit code 0/1.
[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
public partial class ReplayViewerSystem : SystemBase
{
    List<ReplayFormat.Frame> m_Frames;
    int m_Index;
    double m_Clock;
    readonly Dictionary<uint, Entity> m_Dyn = new(), m_Rows = new();
    readonly Dictionary<uint, ReplayFormat.Row> m_RowTable = new();
    [AutoStaticsCleanup]
    public static float3 Focus;
    [AutoStaticsCleanup]
    public static bool HasFocus;
    [AutoStaticsCleanup]
    public static int CheckedFrames, CheckedPoses, Mismatches, RowCountMismatches;
    [AutoStaticsCleanup]
    public static float MaxError;
    RenderMeshArray m_CapsuleArray;
    bool m_Done;

    protected override void OnCreate()
    {
        if (ViceBootstrap.ActiveRole != "viewer" || string.IsNullOrEmpty(ViceArgs.Replay)) { Enabled = false; return; }
        try { m_Frames = ReplayFormat.Read(ViceArgs.Replay); }
        catch (Exception ex) { Debug.LogError("[Vice] replay: " + ex.Message); Enabled = false; Finish(false); return; }
        Debug.Log($"[Vice] replay {ViceArgs.Replay}: {m_Frames.Count} frames, ticks {m_Frames[0].Tick}..{m_Frames[^1].Tick}");
        var sv = EntityManager.CreateEntity();
        EntityManager.AddBuffer<StreamViewer>(sv);
        CheckedFrames = CheckedPoses = Mismatches = RowCountMismatches = 0; MaxError = 0;
    }

    protected override void OnUpdate()
    {
        if (m_Done || m_Frames == null || m_Frames.Count == 0) return;
        if (ViceArgs.ReplayCheck)
        {
            if (m_Index > 0) Verify(m_Frames[m_Index - 1]); // last frame's poses went through the transform systems
            if (m_Index >= m_Frames.Count) { Finish(Mismatches == 0 && CheckedPoses > 0); return; }
            Apply(m_Frames[m_Index++]);
            return;
        }
        m_Clock += SystemAPI.Time.DeltaTime * 60.0;
        int target = (int)m_Clock;
        if (target >= m_Frames.Count) { m_Clock = 0; target = 0; m_Index = 0; }
        while (m_Index <= target && m_Index < m_Frames.Count) Apply(m_Frames[m_Index++]);
    }

    void Apply(ReplayFormat.Frame f)
    {
        var em = EntityManager;
        var seen = new HashSet<uint>();
        foreach (var d in f.Dyns)
        {
            seen.Add(d.Id);
            if (!m_Dyn.TryGetValue(d.Id, out var e)) { e = Spawn(d.Kind, d.Color, d.Pos, d.Rot); em.AddComponentData(e, new ReplayProxy { Id = d.Id, Kind = d.Kind }); m_Dyn[d.Id] = e; }
            em.SetComponentData(e, LocalTransform.FromPositionRotation(d.Pos, d.Rot));
            if (d.Kind == ViceKinds.Player) { Focus = d.Pos; HasFocus = true; }
        }
        foreach (var kv in new List<KeyValuePair<uint, Entity>>(m_Dyn))
            if (!seen.Contains(kv.Key)) { em.DestroyEntity(kv.Value); m_Dyn.Remove(kv.Key); }

        if (f.Rows != null || f.RowSet.Count > 0 || f.RowGone.Count > 0)
        {
            ReplayRecorderSystem.ApplyRows(m_RowTable, f);
            foreach (var kv in m_RowTable)
            {
                var r = kv.Value;
                if (!m_Rows.TryGetValue(r.Id, out var e))
                {
                    var p = ReplayFormat.RowPos(r, f.Tick, out var q);
                    e = Spawn(r.Kind == ViceKinds.Traffic ? ViceKinds.Car : ViceKinds.Ped, r.Color, p, q);
                    em.AddComponentData(e, new ReplayRowProxy { Row = r });
                    m_Rows[r.Id] = e;
                }
                else em.SetComponentData(e, new ReplayRowProxy { Row = r });
            }
            foreach (var kv in new List<KeyValuePair<uint, Entity>>(m_Rows))
                if (!m_RowTable.ContainsKey(kv.Key)) { em.DestroyEntity(kv.Value); m_Rows.Remove(kv.Key); }
        }
        foreach (var kv in m_Rows)
        {
            var r = em.GetComponentData<ReplayRowProxy>(kv.Value).Row;
            var p = ReplayFormat.RowPos(r, f.Tick, out var q);
            em.SetComponentData(kv.Value, LocalTransform.FromPositionRotation(p, q));
        }
        if (HasFocus && SystemAPI.TryGetSingletonBuffer<StreamViewer>(out var sv)) { sv.Clear(); sv.Add(new StreamViewer { Pos = Focus, Importance = 1 }); }
        foreach (var ev in f.Events) if (ViceArgs.ReplayCheck == false) Debug.Log("[Replay] " + ev);
    }

    void Verify(ReplayFormat.Frame f)
    {
        var em = EntityManager;
        CheckedFrames++;
        foreach (var d in f.Dyns)
        {
            if (!m_Dyn.TryGetValue(d.Id, out var e)) { Mismatches++; continue; }
            Check(em.GetComponentData<LocalToWorld>(e).Position, d.Pos);
        }
        foreach (var r in m_RowTable.Values)
        {
            if (!m_Rows.TryGetValue(r.Id, out var e)) { Mismatches++; continue; }
            Check(em.GetComponentData<LocalToWorld>(e).Position, ReplayFormat.RowPos(r, f.Tick, out _));
        }
        // independent of the row data: the server's own live row count for this tick
        if (m_Rows.Count != f.RowCount) { Mismatches++; if (RowCountMismatches++ < 3) Debug.LogError($"[Vice] REPLAY row count tick {f.Tick}: shown {m_Rows.Count}, server {f.RowCount}"); }
    }

    static void Check(float3 shown, float3 recorded)
    {
        CheckedPoses++;
        float err = math.distance(shown, recorded);
        MaxError = math.max(MaxError, err);
        if (!(err < 0.001f)) Mismatches++;
    }

    void Finish(bool pass)
    {
        m_Done = true;
        Debug.Log($"[Vice] REPLAY_CHECK {(pass ? "PASS" : "FAIL")} frames={CheckedFrames} poses={CheckedPoses} mismatches={Mismatches} maxErr={MaxError:0.000000}");
        if (ViceArgs.ReplayCheck)
        {
            if (!string.IsNullOrEmpty(ViceArgs.Out))
                File.WriteAllText(ViceArgs.Out, $"{{\"replayCheck\":\"{(pass ? "pass" : "fail")}\",\"frames\":{CheckedFrames},\"poses\":{CheckedPoses},\"mismatches\":{Mismatches},\"maxErr\":{MaxError.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}");
            ViceRun.Quit(pass ? 0 : 1);
        }
    }

    Entity Spawn(byte kind, byte color, float3 pos, quaternion rot)
    {
        var em = EntityManager;
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.FromPositionRotation(pos, rot));
        em.AddComponentData(e, new LocalToWorld { Value = float4x4.TRS(pos, rot, 1) });
        if (!VisualAssets.CanRender) return e;
        if (kind == ViceKinds.Car) VisualAssets.AddCarRender(em, e, color);
        else
        {
            if (m_CapsuleArray == null || m_CapsuleArray.MaterialReferences == null)
            {
                var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                var mesh = go.GetComponent<MeshFilter>().sharedMesh;
                UnityEngine.Object.Destroy(go);
                var shader = ViceMats.LitShader;
                m_CapsuleArray = new RenderMeshArray(new[] { new UnityEngine.Material(shader) { color = new Color(0.9f, 0.6f, 0.3f) }, new UnityEngine.Material(shader) { color = new Color(0.5f, 0.55f, 0.6f) } }, new[] { mesh });
                m_CapsuleArray.Retain();
            }
            var desc = new RenderMeshDescription(UnityEngine.Rendering.ShadowCastingMode.On, true);
            RenderMeshUtility.AddComponents(e, em, desc, m_CapsuleArray, MaterialMeshInfo.FromRenderMeshArrayIndices(kind == ViceKinds.Player ? 0 : 1, 0));
        }
        return e;
    }
}
