using System;
using System.Collections.Generic;
using System.IO;
using BSBrain;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using Unity.Scripting.LifecycleManagement;

namespace ViceLife
{
    /// The ECS host of the unchanged BS Brain core. Server only. Promoted NPCs get a managed Agent in a slot; each brain tick
    /// posts facts read from unmanaged components (blackboard inbox), steps the agent, and turns leaf starts into unmanaged
    /// commands (IHost). Nothing here runs in Burst; everything it reads or writes is a component or a singleton buffer.
    public static partial class BrainHost
    {
        // ---------------------------------------------------------------- facts a brain may declare (bb key names)
        enum F { Hp, Seen, NoiseAt, CarNear, Report, ReportWho, Backup, LastSeenAt, Areas, Target, TargetDist, Slot, SlotDist, MyTurn,
                 InCar, Car, Siren, Blocked, Dest, DestDist, ChaseT, Wanted, Count }
        enum SF { dist, los, crime, known, wanted, cop, hostile, kind, speed, siren, p }   // Seen / Areas list fields

        public sealed class Info
        {
            public BrainType Type; public string Name, File; public BrainDef Def; public byte[] Bytes; public string Sha, CatSha;
            public int[] Key = new int[(int)F.Count]; public int[] SeenField, AreaField;
            public Dictionary<string, byte> Tags = new Dictionary<string, byte>(StringComparer.Ordinal);
            public string[] TagNames;
        }

        [AutoStaticsCleanup]
        public static Info[] Brains = new Info[8];
        [AutoStaticsCleanup]
        public static byte[] Leaves;
        [AutoStaticsCleanup]
        public static string LeavesSha, Dir;
        [NoAutoStaticsCleanup]
        static readonly string[] Lines = { "", "scream", "its_you", "freeze", "on_my_way", "lost_him", "gotcha", "yikes", "move", "backup", "hey" };
        public static ushort LineId(string s) { for (int i = 1; i < Lines.Length; i++) if (Lines[i] == s) return (ushort)i; return 0; }
        public static string LineName(int id) => id > 0 && id < Lines.Length ? Lines[id] : "";

        // ---------------------------------------------------------------- slots
        public const int MaxSlots = 512;
        [AutoStaticsCleanup]
        public static Agent[] Agents = new Agent[MaxSlots];
        [AutoStaticsCleanup]
        public static Info[] SlotInfo = new Info[MaxSlots];
        [AutoStaticsCleanup]
        public static Entity[] SlotEntity = new Entity[MaxSlots];
        [AutoStaticsCleanup]
        public static int[] SlotPid = new int[MaxSlots], SlotGen = new int[MaxSlots];
        [AutoStaticsCleanup]
        public static float[] LastTickT = new float[MaxSlots];
        // Agent reuse: demoted agents wait here per brain and come back through Agent.Reset (no allocation per promotion)
        [AutoStaticsCleanup]
        static Stack<Agent>[] pool = new Stack<Agent>[8];
        [AutoStaticsCleanup]
        public static bool Pool = true;
        [AutoStaticsCleanup]
        static float[] lastNoise = new float[MaxSlots], lastCar = new float[MaxSlots], lastReport = new float[MaxSlots],
            lastBackup = new float[MaxSlots], lastSeenAt = new float[MaxSlots];
        [AutoStaticsCleanup]
        static int[][] listIds = new int[MaxSlots][], listIncs = new int[MaxSlots][], areaIds = new int[MaxSlots][], areaIncs = new int[MaxSlots][];
        [AutoStaticsCleanup]
        static double[][][] listF = new double[MaxSlots][][], areaF = new double[MaxSlots][][];
        [AutoStaticsCleanup]
        static readonly Stack<int> free = new Stack<int>();
        [AutoStaticsCleanup]
        public static int Live;

        // capture
        [AutoStaticsCleanup]
        public static bool Record;
        [AutoStaticsCleanup]
        public static Cat TraceMask = Cat.None;
        [AutoStaticsCleanup]
        public static string RunDir;
        [AutoStaticsCleanup]
        static readonly Dictionary<int, int> promoCount = new Dictionary<int, int>();
        [AutoStaticsCleanup]
        public static readonly List<string> Written = new List<string>();

        static readonly HostImpl host = new HostImpl();

        public static void Load(string dir)
        {
            Dir = dir;
            Leaves = System.IO.File.ReadAllBytes(Path.Combine(dir, "leaves.json"));
            LeavesSha = SnapshotHash.Bytes(Leaves);
            foreach (var (t, name) in new[] { (BrainType.Ped, "Ped"), (BrainType.Cop, "Cop"), (BrainType.Detective, "Detective"), (BrainType.Gang, "Gang"), (BrainType.Driver, "Driver") })
            {
                var path = Path.Combine(dir, name + ".brain.json");
                var bytes = System.IO.File.ReadAllBytes(path);
                var def = BrainDef.LoadBytes(bytes, Leaves, path);
                var info = new Info { Type = t, Name = name, File = path, Def = def, Bytes = bytes, Sha = SnapshotHash.Bytes(bytes), CatSha = LeavesSha };
                for (int k = 0; k < (int)F.Count; k++) info.Key[k] = def.Keys == null ? -1 : IndexOf(def, ((F)k).ToString());
                info.SeenField = Fields(def, info.Key[(int)F.Seen]);
                info.AreaField = Fields(def, info.Key[(int)F.Areas]);
                var names = new List<string>();
                Collect(def.Root, names);
                info.TagNames = names.ToArray();
                for (int i = 0; i < names.Count; i++) info.Tags[names[i]] = IsIdle(names[i]) ? (byte)0 : (byte)(i + 1);
                Brains[(int)t] = info;
            }
            free.Clear();
            for (int i = MaxSlots - 1; i >= 0; i--) free.Push(i);
            for (int i = 0; i < MaxSlots; i++)
            {
                listIds[i] = new int[ItemList.Max]; listIncs[i] = new int[ItemList.Max]; areaIds[i] = new int[ItemList.Max]; areaIncs[i] = new int[ItemList.Max];
                listF[i] = new double[ItemList.Max][]; areaF[i] = new double[ItemList.Max][];
                for (int j = 0; j < ItemList.Max; j++) { listF[i][j] = new double[16]; areaF[i][j] = new double[16]; }
                Agents[i] = null;
            }
            Live = 0; promoCount.Clear(); Written.Clear();
            for (int i = 0; i < pool.Length; i++) pool[i] = new Stack<Agent>(64);
        }

        static bool IsIdle(string path) { var s = path.Substring(path.LastIndexOf('/') + 1); return s == "Walk" || s == "Patrol" || s == "Idle" || s == "Cruise" || s == "Loiter"; }
        static void Collect(StateDef s, List<string> names) { if (s.States == null) { names.Add(s.Path); return; } foreach (var k in s.States) Collect(k, names); }
        static int IndexOf(BrainDef d, string name) { for (int i = 0; i < d.Keys.Length; i++) if (d.Keys[i].Name == name) return i; return -1; }
        static int[] Fields(BrainDef d, int key)
        {
            if (key < 0) return null;
            var f = d.Keys[key].Fields; var r = new int[f.Length];
            for (int i = 0; i < f.Length; i++) r[i] = Enum.TryParse<SF>(f[i], out var sf) ? (int)sf : throw new FormatException($"{d.Name}: list field '{f[i]}' has no ECS feed");
            return r;
        }

        // ---------------------------------------------------------------- per-frame context (set by BrainTickSystem / PromotionSystem)
        public struct Ctx
        {
            public ComponentLookup<MoveCmd> Move; public ComponentLookup<AttackCmd> Attack; public ComponentLookup<Speech> Speech;
            public ComponentLookup<LocalTransform> Tr; public ComponentLookup<Health> Hp; public ComponentLookup<InCar> InCar;
            public ComponentLookup<Heard> Heard; public ComponentLookup<DriveFacts> Drive; public ComponentLookup<SlotFact> SlotF;
            public ComponentLookup<Autopilot> Auto; public ComponentLookup<Actor> Actor; public ComponentLookup<Pid> Pid;
            public ComponentLookup<GroupMember> Member; public ComponentLookup<LaneWalk> Lane; public ComponentLookup<Route> Route;
            public BufferLookup<Perceived> Seen; public BufferLookup<ActResult> Results; public BufferLookup<MemoryRec> Mem;
            public DynamicBuffer<Gossip> Gossip; public DynamicBuffer<DispatchCall> Dispatch; public DynamicBuffer<HeatRec> Heat;
            public DynamicBuffer<Evidence> Evidence; public DynamicBuffer<AreaCell> Areas; public DynamicBuffer<GroupRec> Groups;
            public DynamicBuffer<NoiseEvent> Noise; public NativeParallelHashMap<int, Entity> Ids; public NativeParallelHashMap<Entity, float3> PosOf;
            public float T; public float MemTau;
        }
        [AutoStaticsCleanup]
        public static Ctx C;
        [AutoStaticsCleanup]
        static int cur;
        [AutoStaticsCleanup]
        static Entity curE;

        // ---------------------------------------------------------------- promotion
        public static bool Promote(Entity e, int pid, BrainType type, ref BrainSlot slot)
        {
            var info = Brains[(int)type];
            if (info == null || free.Count == 0) return false;
            int s = free.Pop();
            var stack = pool[(int)type]; Agent a;
            if (Pool && stack.Count > 0) { a = stack.Pop(); a.Reset(pid); a.Host = host; }
            else a = new Agent(info.Def, pid) { Host = host };
            a.Trace.Mask = TraceMask;
            if (Record) a.Rec = new Recorder(a, info.Sha, info.CatSha, info.Name + ".brain.json");
            Agents[s] = a; SlotInfo[s] = info; SlotEntity[s] = e; SlotPid[s] = pid;
            promoCount.TryGetValue(pid, out int g); promoCount[pid] = g + 1; SlotGen[s] = g + 1;
            lastNoise[s] = lastCar[s] = lastReport[s] = lastBackup[s] = lastSeenAt[s] = -1e9f;
            // a fresh brain does not learn of events that happened before it existed
            if (C.Heard.HasComponent(e)) { var h = C.Heard[e]; lastNoise[s] = h.T; lastCar[s] = h.CarT; }
            for (int i = 0; i < C.Gossip.Length; i++) lastReport[s] = math.max(lastReport[s], C.Gossip[i].When);
            for (int i = 0; i < C.Dispatch.Length; i++) lastBackup[s] = math.max(lastBackup[s], C.Dispatch[i].T);
            if (C.Move.HasComponent(e)) C.Move[e] = new MoveCmd { Mode = MoveMode.Stop };
            LastTickT[s] = C.T - 1e3f;    // the first tick comes at once and counts as one bucket step
            slot.Slot = s; Live++;
            return true;
        }

        public static void Demote(int s)
        {
            var a = Agents[s]; if (a == null) return;
            cur = s; curE = SlotEntity[s];
            a.Shutdown();
            Flush(s);
            if (Pool) pool[(int)SlotInfo[s].Type].Push(a);
            Agents[s] = null; SlotInfo[s] = null; free.Push(s); Live--;
            var e = SlotEntity[s];
            if (C.Move.HasComponent(e)) C.Move[e] = new MoveCmd { Mode = MoveMode.Lane };
            if (C.Attack.HasComponent(e)) C.Attack[e] = default;
            if (C.Lane.HasComponent(e)) { var l = C.Lane[e]; l.Dir = 0; C.Lane[e] = l; }
        }

        public static void Flush(int s)
        {
            var a = Agents[s];
            if (a == null || RunDir == null) return;
            var stem = Path.Combine(RunDir, $"{SlotPid[s]}-{SlotInfo[s].Name}-{SlotGen[s]}");
            if (a.Rec != null) { System.IO.File.WriteAllText(stem + ".rec.json", a.Rec.Json()); Written.Add(stem + ".rec.json"); }
            if (a.Trace.Mask != Cat.None) System.IO.File.WriteAllText(stem + ".trace", a.Trace.Text.ToString());
        }

        public static void FlushAll() { for (int s = 0; s < MaxSlots; s++) if (Agents[s] != null) Flush(s); }

        public static void WriteFiles(string runDir)
        {
            var files = Path.Combine(runDir, "files"); Directory.CreateDirectory(files);
            System.IO.File.WriteAllBytes(Path.Combine(files, "leaves.json"), Leaves);
            foreach (var b in Brains) if (b != null) System.IO.File.WriteAllBytes(Path.Combine(files, b.Name + ".brain.json"), b.Bytes);
        }

        // ---------------------------------------------------------------- one brain tick
        public static byte Tick(int s, double dt)
        {
            var a = Agents[s]; var info = SlotInfo[s]; var e = SlotEntity[s];
            cur = s; curE = e;
            var K = info.Key;
            // acks first (actions finished since the last tick)
            var res = C.Results[e];
            for (int i = 0; i < res.Length; i++) a.PostAck(res[i].Inv, res[i].Ok != 0);
            res.Clear();
            var me = C.Tr[e].Position;
            if (K[(int)F.Hp] >= 0) a.Post(K[(int)F.Hp], Value.Num(C.Hp[e].Hp));
            var heard = C.Heard[e];
            if (heard.T > lastNoise[s])
            {
                lastNoise[s] = heard.T;
                if (K[(int)F.NoiseAt] >= 0) a.Post(K[(int)F.NoiseAt], Value.Pos(heard.Pos.x, heard.Pos.y, heard.Pos.z));
                a.PostEvent(heard.Kind == (byte)NoiseKind.Gunshot ? "gunshot" : heard.Kind == (byte)NoiseKind.Fight ? "fight" : heard.Kind == (byte)NoiseKind.Scream ? "scream" : "noise");
            }
            if (heard.CarT > lastCar[s]) { lastCar[s] = heard.CarT; if (K[(int)F.CarNear] >= 0) a.Post(K[(int)F.CarNear], Value.Pos(heard.CarPos.x, 0, heard.CarPos.z)); }
            if (K[(int)F.Seen] >= 0) PostSeen(a, s, info, e);
            var actor = C.Actor[e];
            if (K[(int)F.Report] >= 0)
            {
                int best = -1; float bt = lastReport[s];
                for (int i = 0; i < C.Gossip.Length; i++)
                {
                    var g = C.Gossip[i];
                    if (g.When > bt && g.District == actor.District && g.Teller != SlotPid[s] && (g.What == MemWhat.Crime || g.What == MemWhat.Sighting)) { best = i; bt = g.When; }
                }
                if (best >= 0)
                {
                    var g = C.Gossip[best]; lastReport[s] = g.When;
                    a.Post(K[(int)F.Report], Value.Pos(g.Where.x, 0, g.Where.z));
                    if (K[(int)F.ReportWho] >= 0) a.Post(K[(int)F.ReportWho], Value.Ref(g.Who));
                }
            }
            if (K[(int)F.Backup] >= 0)
            {
                int best = -1; float bt = lastBackup[s];
                for (int i = 0; i < C.Dispatch.Length; i++) if (C.Dispatch[i].T > bt && C.Dispatch[i].Caller != SlotPid[s]) { best = i; bt = C.Dispatch[i].T; }
                if (best >= 0) { lastBackup[s] = bt; var d = C.Dispatch[best].Pos; a.Post(K[(int)F.Backup], Value.Pos(d.x, 0, d.z)); }
            }
            if (K[(int)F.LastSeenAt] >= 0 && C.Mem.HasBuffer(e))
            {
                var mem = C.Mem[e]; int best = -1; float bt = lastSeenAt[s];
                for (int i = 0; i < mem.Length; i++)
                    if (mem[i].When > bt && (mem[i].What == MemWhat.Sighting || mem[i].What == MemWhat.Crime) && Stars(mem[i].Who) > 0) { best = i; bt = mem[i].When; }
                if (best >= 0) { lastSeenAt[s] = bt; var p = mem[best].Where; a.Post(K[(int)F.LastSeenAt], Value.Pos(p.x, 0, p.z)); }
            }
            if (K[(int)F.Areas] >= 0) PostAreas(a, s, info, me);
            if (C.SlotF.HasComponent(e))
            {
                var sf = C.SlotF[e];
                bool has = sf.Target != Entity.Null && C.PosOf.TryGetValue(sf.Target, out var tp);
                tp = has ? C.PosOf[sf.Target] : default;
                if (K[(int)F.Target] >= 0) a.Post(K[(int)F.Target], has ? Value.Ref(sf.TargetPid) : Value.None);
                if (K[(int)F.TargetDist] >= 0) a.Post(K[(int)F.TargetDist], Value.Num(has ? math.distance(tp, me) : 1e6));
                if (K[(int)F.Slot] >= 0) a.Post(K[(int)F.Slot], has ? Value.Pos(sf.Slot.x, 0, sf.Slot.z) : Value.None);
                if (K[(int)F.SlotDist] >= 0) a.Post(K[(int)F.SlotDist], Value.Num(has ? math.distance(sf.Slot, me) : 1e6));
                if (K[(int)F.MyTurn] >= 0) a.Post(K[(int)F.MyTurn], Value.Bool(has && sf.MyTurn != 0));
            }
            var ic = C.InCar[e];
            if (K[(int)F.InCar] >= 0) a.Post(K[(int)F.InCar], Value.Bool(ic.Car != Entity.Null));
            if (K[(int)F.Car] >= 0)
            {
                var car = ic.Car != Entity.Null ? ic.Car : ic.Owned;
                a.Post(K[(int)F.Car], car != Entity.Null && C.Pid.HasComponent(car) ? Value.Ref(C.Pid[car].Value) : Value.None);
            }
            if (C.Drive.HasComponent(e))
            {
                var df = C.Drive[e];
                if (K[(int)F.Siren] >= 0) a.Post(K[(int)F.Siren], Value.Bool(df.Siren != 0 && ic.Car != Entity.Null && actor.Faction != 1));
                if (K[(int)F.Blocked] >= 0) a.Post(K[(int)F.Blocked], Value.Bool(df.Blocked != 0));
            }
            if (C.Auto.HasComponent(e))
            {
                var ap = C.Auto[e];
                if (K[(int)F.Dest] >= 0) a.Post(K[(int)F.Dest], ap.On != 0 ? Value.Pos(ap.Dest.x, 0, ap.Dest.z) : Value.None);
                if (K[(int)F.DestDist] >= 0) a.Post(K[(int)F.DestDist], Value.Num(ap.On != 0 ? math.distance(ap.Dest, me) : 1e6));
            }
            else
            {
                if (K[(int)F.Dest] >= 0) a.Post(K[(int)F.Dest], Value.None);
                if (K[(int)F.DestDist] >= 0) a.Post(K[(int)F.DestDist], Value.Num(1e6));
            }
            if (K[(int)F.ChaseT] >= 0)
            {
                int who = 0; float bestS = 0;
                if (actor.Faction == 1)
                    for (int i = 0; i < C.Heat.Length; i++)
                    {
                        var h = C.Heat[i];
                        if (h.Stars > bestS && C.T - h.CopSeenT < 15 && math.distance(h.LastKnown, me) < 200) { bestS = h.Stars; who = h.Offender; }
                    }
                a.Post(K[(int)F.ChaseT], who != 0 ? Value.Ref(who) : Value.None);
            }
            if (K[(int)F.Wanted] >= 0) { float w = 0; for (int i = 0; i < C.Heat.Length; i++) w = math.max(w, C.Heat[i].Stars); a.Post(K[(int)F.Wanted], Value.Num(w)); }

            a.Step(dt);
            return info.Tags.TryGetValue(a.ActivePath, out var tag) ? tag : (byte)0;
        }

        static float Stars(int pid) { for (int i = 0; i < C.Heat.Length; i++) if (C.Heat[i].Offender == pid) return C.Heat[i].Stars; return 0; }

        static void PostSeen(Agent a, int s, Info info, Entity e)
        {
            var seen = C.Seen[e]; var ids = listIds[s]; var incs = listIncs[s]; var f = listF[s];
            int n = 0;
            for (int i = 0; i < seen.Length && n < ItemList.Max; i++)
            {
                var pe = seen[i];
                // insertion by pid (the core wants ascending ids)
                int at = n; while (at > 0 && ids[at - 1] > pe.Pid) { ids[at] = ids[at - 1]; var tmp = f[at]; f[at] = f[at - 1]; f[at - 1] = tmp; at--; }
                ids[at] = pe.Pid; incs[at] = 0;
                var row = f[at];
                for (int k = 0; k < info.SeenField.Length; k++)
                    row[k] = (SF)info.SeenField[k] switch
                    {
                        SF.dist => pe.Dist, SF.los => pe.Los, SF.crime => pe.Crime, SF.known => pe.Known, SF.wanted => pe.Wanted,
                        SF.cop => pe.Cop, SF.hostile => pe.Hostile, SF.kind => (double)pe.Kind, SF.speed => pe.Speed, SF.siren => pe.Siren, _ => 0,
                    };
                n++;
            }
            a.PostList(info.Key[(int)F.Seen], n, ids, incs, f);
        }

        static void PostAreas(Agent a, int s, Info info, float3 me)
        {
            var ids = areaIds[s]; var incs = areaIncs[s]; var f = areaF[s]; int n = 0;
            for (int i = 0; i < C.Areas.Length && n < ItemList.Max; i++)
            {
                var ar = C.Areas[i];
                ids[n] = ar.Id; incs[n] = 0;
                for (int k = 0; k < info.AreaField.Length; k++)
                    f[n][k] = (SF)info.AreaField[k] == SF.p ? ar.P : (SF)info.AreaField[k] == SF.dist ? math.distance(ar.Center, me) : 0;
                n++;
            }
            a.PostList(info.Key[(int)F.Areas], n, ids, incs, f);
        }

        // ---------------------------------------------------------------- targets
        static bool Resolve(in Value v, out Entity e, out float3 p)
        {
            e = Entity.Null; p = default;
            if (v.Kind == Kind.Pos) { p = new float3((float)v.N, 0, (float)v.Z); return true; }
            if (v.Kind != Kind.Ref) return false;
            int id = (int)v.N;
            if (id >= 900000)
            {
                for (int i = 0; i < C.Areas.Length; i++) if (C.Areas[i].Id == id) { p = C.Areas[i].Center; return true; }
                return false;
            }
            if (!C.Ids.TryGetValue(id, out e)) return false;
            return C.PosOf.TryGetValue(e, out p);
        }

        static Value Arg(Agent a, NodeDef n, string name, out bool has)
        {
            for (int i = 0; i < n.Args.Length; i++) if (n.Args[i].Name == name) { has = true; return a.Args[n.ArgBase + i]; }
            has = false; return Value.None;
        }
        static int ArgIndex(NodeDef n, string name) { for (int i = 0; i < n.Args.Length; i++) if (n.Args[i].Name == name) return i; return -1; }

        sealed class HostImpl : IHost
        {
            public Status Start(Agent a, NodeDef n, int inv)
            {
                var e = curE; float3 me = C.Tr[e].Position; int myPid = SlotPid[cur];
                switch (n.Use)
                {
                    case "Mark": a.Out(n, ArgIndex(n, "out"), Value.Bool(true)); return Status.Success;
                    case "MoveLane":
                    {
                        bool run = Arg(a, n, "speed", out _).S == "run";
                        C.Move[e] = new MoveCmd { Mode = MoveMode.Lane, Inv = inv, Run = (byte)(run ? 1 : 0) };
                        var l = C.Lane[e]; l.Dir = 0; C.Lane[e] = l;
                        return Status.Running;
                    }
                    case "MoveTo":
                    {
                        if (!Resolve(Arg(a, n, "target", out _), out var te, out var tp)) return Status.Failure;
                        var stop = Arg(a, n, "stop", out bool hs);
                        C.Move[e] = new MoveCmd { Mode = MoveMode.Point, Inv = inv, Target = te, Point = tp, Stop = hs ? (float)stop.N : 1f,
                            Run = (byte)(Arg(a, n, "speed", out _).S == "run" ? 1 : 0) };
                        var r = C.Route[e]; r.Valid = 0; C.Route[e] = r;
                        return Status.Running;
                    }
                    case "Flee":
                    {
                        if (!Resolve(Arg(a, n, "from", out _), out var te, out var tp)) return Status.Failure;
                        C.Move[e] = new MoveCmd { Mode = MoveMode.Flee, Inv = inv, Target = te, Point = tp, Dist = (float)Arg(a, n, "dist", out _).N, Run = 1 };
                        var r = C.Route[e]; r.Valid = 0; C.Route[e] = r;
                        return Status.Running;
                    }
                    case "Attack":
                    {
                        if (!Resolve(Arg(a, n, "target", out _), out var te, out _) || te == Entity.Null) return Status.Failure;
                        C.Attack[e] = new AttackCmd { Inv = inv, Target = te, Windup = 0.4f };
                        return Status.Running;
                    }
                    case "EnterVehicle":
                    {
                        if (!Resolve(Arg(a, n, "vehicle", out _), out var te, out var tp) || te == Entity.Null) return Status.Failure;
                        C.Move[e] = new MoveCmd { Mode = MoveMode.Enter, Inv = inv, Target = te, Point = tp };
                        var r = C.Route[e]; r.Valid = 0; C.Route[e] = r;
                        return Status.Running;
                    }
                    case "Drive":
                    {
                        if (C.InCar[e].Car == Entity.Null) return Status.Failure;
                        var mode = Arg(a, n, "mode", out _).S;
                        var dm = mode == "to" ? DriveMode.To : mode == "flee" ? DriveMode.Flee : mode == "chase" ? DriveMode.Chase
                               : mode == "pullover" ? DriveMode.PullOver : mode == "stop" ? DriveMode.Stop : DriveMode.Lanes;
                        Entity te = Entity.Null; float3 tp = default;
                        var tv = Arg(a, n, "target", out bool ht);
                        if (ht && !Resolve(tv, out te, out tp)) return Status.Failure;
                        C.Move[e] = new MoveCmd { Mode = MoveMode.Drive, Drive = dm, Inv = inv, Target = te, Point = tp, Dist = 60,
                            Run = (byte)(Arg(a, n, "speed", out _).S == "fast" ? 1 : 0) };
                        return Status.Running;
                    }
                    case "CallHelp":
                    {
                        Resolve(Arg(a, n, "about", out _), out var te, out var tp);
                        int sus = te != Entity.Null && C.Pid.HasComponent(te) ? C.Pid[te].Value : 0;
                        C.Dispatch.Add(new DispatchCall { Pos = te != Entity.Null || tp.x != 0 ? tp : me, T = C.T, Suspect = sus, Caller = myPid, Kind = 1 });
                        while (C.Dispatch.Length > 64) C.Dispatch.RemoveAt(0);
                        return Status.Success;
                    }
                    case "Speak":
                    {
                        var line = LineId(Arg(a, n, "line", out _).S);
                        var sp = C.Speech[e]; sp.Line = line; sp.Until = C.T + 2.5f; sp.Count++; C.Speech[e] = sp;
                        if (line == 1) C.Noise.Add(new NoiseEvent { Pos = me, Radius = 20, T = C.T, Kind = NoiseKind.Scream, SourcePid = myPid });
                        return Status.Success;
                    }
                    case "Report":
                    {
                        if (!Resolve(Arg(a, n, "about", out _), out var te, out var tp) || te == Entity.Null) return Status.Failure;
                        int who = C.Pid[te].Value;
                        // where the teller saw it: its own memory record if any, else where it is now
                        var mem = C.Mem[e]; float3 where = tp;
                        for (int i = 0; i < mem.Length; i++) if (mem[i].Who == who) where = mem[i].Where;
                        var what = Arg(a, n, "what", out _).S == "crime" ? MemWhat.Crime : MemWhat.Sighting;
                        C.Gossip.Add(new Gossip { District = C.Actor[e].District, Who = who, What = what, Where = where, When = C.T, Strength = 1, Teller = myPid });
                        while (C.Gossip.Length > 64) C.Gossip.RemoveAt(0);
                        C.Evidence.Add(new Evidence { Suspect = who, Pos = where, T = C.T, W = what == MemWhat.Crime ? 0.8f : 0.5f, Wid = what == MemWhat.Crime ? 0.8f : 0.5f, Kind = 2 });
                        return Status.Success;
                    }
                    case "Engage":
                    {
                        if (!Resolve(Arg(a, n, "target", out _), out var te, out _) || te == Entity.Null || !C.Member.HasComponent(e)) return Status.Failure;
                        var m = C.Member[e];
                        for (int i = 0; i < C.Groups.Length; i++)
                            if (C.Groups[i].Group == m.Group) { var g = C.Groups[i]; if (g.Target == Entity.Null) { g.Target = te; g.TargetPid = C.Pid[te].Value; g.TurnT = C.T; } C.Groups[i] = g; }
                        return Status.Success;
                    }
                    case "Clear":
                    {
                        if (!Resolve(Arg(a, n, "area", out _), out _, out var tp)) return Status.Failure;
                        for (int i = 0; i < C.Evidence.Length; i++)
                            if (math.distance(C.Evidence[i].Pos, tp) < 25) { var ev = C.Evidence[i]; ev.W *= 0.2f; C.Evidence[i] = ev; }
                        return Status.Success;
                    }
                }
                return Status.Failure;
            }

            public void Stop(Agent a, NodeDef n, int inv, string why)
            {
                var e = curE;
                if (C.Move.HasComponent(e) && C.Move[e].Inv == inv) { var m = C.Move[e]; m.Inv = 0; m.Mode = MoveMode.Stop; if (m.Drive != DriveMode.Lanes) m.Drive = DriveMode.Stop; C.Move[e] = m; }
                if (C.Attack.HasComponent(e) && C.Attack[e].Inv == inv) C.Attack[e] = default;
            }
        }
    }
}
