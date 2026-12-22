using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using SuperConsole;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Dev console commands on the SuperConsole core (ConsoleService: parsing, registry, help/find/echo).
/// Local commands (net switches, bot) change this process. Authority commands (spawn, density, teleport, ragdoll,
/// carhit, replay save) run on the server world: directly when this process has one (host, in-process), else the line
/// goes to the server as an RPC and the server's reply comes back. "tune" applies here and on the server.
public static partial class ViceConsole
{
    [AutoStaticsCleanup]
    static ConsoleService s_Service;
    [AutoStaticsCleanup]
    public static readonly List<string> Log = new();
    [AutoStaticsCleanup]
    public static event Action Changed;
    /// Server-side: the player the current command acts on (the caller's).
    [AutoStaticsCleanup]
    static Entity s_Caller;
    [AutoStaticsCleanup]
    static World s_CallerWorld;

    [NoAutoStaticsCleanup]
    static readonly HashSet<string> s_Authority = new(StringComparer.OrdinalIgnoreCase)
        { "spawn.car", "spawn.ped", "traffic", "peds", "tp", "ragdoll", "carhit", "replay.save", "density", "money", "wanted", "save", "load", "mission" };

    public static ConsoleService Service
    {
        get
        {
            if (s_Service != null) return s_Service;
            s_Service = new ConsoleService();
            Register(s_Service);
            return s_Service;
        }
    }

    public static void Print(string s)
    {
        foreach (var line in s.Split('\n')) Log.Add(line);
        while (Log.Count > 300) Log.RemoveAt(0);
        Changed?.Invoke();
    }

    /// Entry point for the UI and for Pipeline evals (ViceConsole.Run("status")).
    public static string Run(string line)
    {
        line = (line ?? "").Trim();
        if (line.Length == 0) return "";
        Print("> " + line);
        string verb = line.Split(' ')[0];
        var server = ServerWorld();
        if (s_Authority.Contains(verb) && server == null)
        {
            var client = ClientWorld();
            if (client == null) { Print("no server or client world"); return "no world"; }
            var em = client.EntityManager;
            using var q = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkId>());
            if (q.IsEmpty) { Print("not connected"); return "not connected"; }
            var req = em.CreateEntity();
            em.AddComponentData(req, new ConsoleRequestRpc { Line = Trunc512(line) });
            em.AddComponentData(req, new SendRpcCommandRequest());
            Print("(sent to server)");
            return "sent";
        }
        if (verb.Equals("tune", StringComparison.OrdinalIgnoreCase) && server == null && ClientWorld() != null)
        {
            var em = ClientWorld().EntityManager;
            var req = em.CreateEntity();
            em.AddComponentData(req, new ConsoleRequestRpc { Line = Trunc512(line) });
            em.AddComponentData(req, new SendRpcCommandRequest());
        }
        return Execute(line, server, LocalPlayer(server));
    }

    /// Server side of a forwarded line.
    public static string Execute(string line, World server, Entity caller)
    {
        s_Caller = caller; s_CallerWorld = server;
        var ctx = new ConsoleExecutionContext(ConsoleOrigin.InGame, true, true, true);
        ConsoleExecutionResult r;
        try { r = Service.Execute(line, ctx); }
        finally { s_Caller = Entity.Null; s_CallerWorld = null; }   // borrowed: never keep a world past the call (the generated cleanup would Dispose it)
        var sb = new StringBuilder();
        foreach (var c in r.Results) if (!string.IsNullOrEmpty(c.Message)) sb.AppendLine(c.Message);
        if (!r.Success) sb.AppendLine("error: " + r.Message);
        var text = sb.ToString().TrimEnd();
        if (text.Length > 0) Print(text);
        return text;
    }

    static FixedString512Bytes Trunc512(string s) { var f = new FixedString512Bytes(); f.CopyFromTruncated(s); return f; }

    public static World ServerWorld() { foreach (var w in World.All) if (w.IsServer()) return w; return null; }
    public static World ClientWorld() { foreach (var w in World.All) if (w.IsClient()) return w; return null; }

    static Entity LocalPlayer(World server)
    {
        var w = server ?? ClientWorld();
        if (w == null) return Entity.Null;
        var em = w.EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<GhostOwner>());
        using var ents = q.ToEntityArray(Allocator.Temp);
        if (ents.Length == 0) return Entity.Null;
        if (w.IsHost())
        {
            using var idq = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkId>(), ComponentType.ReadOnly<NetworkStreamConnection>());
            // the host's own player is owned by the host's local id
            foreach (var e in ents) if (em.HasComponent<GhostOwnerIsLocal>(e) && em.IsComponentEnabled<GhostOwnerIsLocal>(e)) return e;
        }
        return ents[0];
    }

    // ---------------- commands ----------------

    static ConsoleCommandResult Ok(string s) => ConsoleCommandResult.Ok(s);
    static ConsoleCommandResult Err(string s) => ConsoleCommandResult.Error("vice", s);
    static string RagdollMetricsLine(bool reset)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var w in World.All)
        {
            if (!w.IsClient()) continue;
            var em = w.EntityManager;
            using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<GhostOwnerIsLocal>(), ComponentType.ReadWrite<RagdollMetrics>());
            using var es = q.ToEntityArray(Unity.Collections.Allocator.Temp);
            foreach (var e in es)
            {
                var m = em.GetComponentData<RagdollMetrics>(e);
                if (reset) { em.SetComponentData(e, new RagdollMetrics()); continue; }
                sb.Append(FormattableString.Invariant($"frames={m.ActiveFrames} limitFrames={m.LimitViolationFrames} ({100f * m.LimitViolationFrames / System.Math.Max(1, m.ActiveFrames):0.0}%) maxOver={m.MaxLimitOvershootDeg:0}deg sep={m.MaxJointSeparation:0.00}m vmax={m.MaxBodySpeed:0.0} gotUp={m.GotUp} snap={m.SnapDistance:0.00}m nan={m.NaNFrames} fast@frame{m.FastFrame}/{m.FastState}/{m.FastAt:0.00}s/body{m.FastBody} viol R/G/O={m.ViolRagdoll}/{m.ViolGetUp}/{m.ViolOther} worst=body{m.WorstJoint} startErr={m.StartPoseErr:0.00}m"));
            }
        }
        return reset ? "ragdoll metrics reset" : sb.Length > 0 ? sb.ToString() : "no local player";
    }

    static float F(string s) => float.Parse(s, CultureInfo.InvariantCulture);
    static bool B(string s) => s == "1" || s.Equals("on", StringComparison.OrdinalIgnoreCase) || s.Equals("true", StringComparison.OrdinalIgnoreCase);

    static void Register(ConsoleService c)
    {
        var L = ConsoleScope.Local;
        c.Register("status", "Role, frame rate, entity counts, netcode switches, fork counters.", "status", 0, 0, L, ConsoleCommandFlags.None, (_, a) => Ok(Status()));
        c.Register("net.skipresim", "Fork switch 1: skip re-simulation when the snapshot matches (client).", "net.skipresim 0|1 [toleranceUnits]", 1, 2, L, ConsoleCommandFlags.None, (_, a) =>
        { ViceArgs.SkipResim = B(a[0]); if (a.Count > 1) ViceArgs.SkipResimTol = int.Parse(a[1]); return Ok($"skipresim={ViceArgs.SkipResim} tol={ViceArgs.SkipResimTol}"); });
        c.Register("net.input", "Fork switch 2: send input every N ticks; skip unchanged input (keepalive K ticks).", "net.input <interval> [skipUnchanged 0|1] [keepalive]", 1, 3, L, ConsoleCommandFlags.None, (_, a) =>
        {
            ViceArgs.InputSendInterval = math.max(1, int.Parse(a[0]));
            if (a.Count > 1) ViceArgs.InputSkipUnchanged = B(a[1]);
            if (a.Count > 2) ViceArgs.InputKeepalive = int.Parse(a[2]);
            return Ok($"input interval={ViceArgs.InputSendInterval} skipUnchanged={ViceArgs.InputSkipUnchanged} keepalive={ViceArgs.InputKeepalive}");
        });
        c.Register("net.smallphysics", "Switch 3: small predicted-physics world (client).", "net.smallphysics 0|1 [radius]", 1, 2, L, ConsoleCommandFlags.None, (_, a) =>
        { ViceArgs.SmallPhysics = B(a[0]); if (a.Count > 1) ViceArgs.SmallPhysicsRadius = F(a[1]); return Ok($"smallphysics={ViceArgs.SmallPhysics} radius={ViceArgs.SmallPhysicsRadius}"); });
        c.Register("bot", "Scripted input for the local player (walk to car, drive, crash, walk).", "bot 0|1", 1, 1, L, ConsoleCommandFlags.None, (_, a) => { ViceArgs.Bot = B(a[0]); return Ok("bot=" + ViceArgs.Bot); });
        c.Register("tune", "Set a tuning value and hot-apply it (tables: VehicleHandling, RagdollTuning, GameTuning).", "tune <Table.Field> <value>", 2, 2, L, ConsoleCommandFlags.None, (_, a) => Tune(a[0], F(a[1])));
        c.Register("tune.list", "List tuning fields and current values.", "tune.list [Table]", 0, 1, L, ConsoleCommandFlags.None, (_, a) => Ok(TuneList(a.Count > 0 ? a[0] : null)));
        c.Register("tune.save", "Save remembered tuning values to tuning.json.", "tune.save", 0, 0, L, ConsoleCommandFlags.None, (_, a) => { TuningStore.Save(); return Ok("saved " + TuningStore.Path); });

        var A = ConsoleScope.Authority;
        RegisterGameLoop(c);
        RegisterCar(c);
        c.Register("spawn.car", "Spawn cars in front of you.", "spawn.car [count]", 0, 1, A, ConsoleCommandFlags.Cheat, (_, a) => SpawnCars(a.Count > 0 ? int.Parse(a[0]) : 1));
        c.Register("spawn.bike", "Spawn a motorbike in front of you (first draft).", "spawn.bike", 0, 0, A, ConsoleCommandFlags.Cheat, (_, a) => SpawnType(VehicleType.Bike));
        c.Register("spawn.boat", "Spawn a boat in front of you (floats only in water volumes; first draft).", "spawn.boat", 0, 0, A, ConsoleCommandFlags.Cheat, (_, a) => SpawnType(VehicleType.Boat));
        c.Register("spawn.ped", "Spawn pedestrians on the nearest sidewalk.", "spawn.ped [count]", 0, 1, A, ConsoleCommandFlags.Cheat, (_, a) => SpawnPeds(a.Count > 0 ? int.Parse(a[0]) : 5));
        c.Register("traffic", "Traffic density 0..1 (of the server's car budget).", "traffic <0..1>", 1, 1, A, ConsoleCommandFlags.None, (_, a) => SetTuning("TrafficDensity", F(a[0])));
        c.Register("peds", "Pedestrian density 0..1 (of the server's ped budget).", "peds <0..1>", 1, 1, A, ConsoleCommandFlags.None, (_, a) => SetTuning("PedDensity", F(a[0])));
        c.Register("tp", "Teleport to x z (or to your car).", "tp <x> <z> | tp car", 1, 2, A, ConsoleCommandFlags.Cheat, (_, a) => Teleport(a));
        c.Register("ragdoll", "Knock your character down.", "ragdoll [speed]", 0, 1, A, ConsoleCommandFlags.Cheat, (_, a) => Ragdoll(a.Count > 0 ? F(a[0]) : 9f));
        c.Register("ragdoll.metrics", "Your rig's ragdoll metrics since the last reset (limit frames, overshoot, separation).", "ragdoll.metrics [reset]", 0, 1, L, ConsoleCommandFlags.None, (_, a) => Ok(RagdollMetricsLine(a.Count > 0 && a[0] == "reset")));
        c.Register("ability.trace", "Ability trace: every player's last n starts / exits / refusals (server and clients).", "ability.trace [n]", 0, 1, L, ConsoleCommandFlags.None, (_, a) => Ok(AbilityDebug.Dump(a.Count > 0 ? int.Parse(a[0]) : 20)));
        c.Register("ability.overlay", "Toggle the ability overlay (also F3).", "ability.overlay", 0, 0, L, ConsoleCommandFlags.None, (_, a) => Ok("overlay=" + (AbilityDebug.Overlay = !AbilityDebug.Overlay)));
        c.Register("carhit", "Launch a car at you.", "carhit [speed]", 0, 1, A, ConsoleCommandFlags.Cheat, (_, a) => CarHit(a.Count > 0 ? F(a[0]) : 12f));
        c.Register("voice.phone", "Join phone call <id> (0 = hang up); hold P to talk on it.", "voice.phone <id>", 1, 1, A, ConsoleCommandFlags.Cheat, (_, a) => Voice(a[0], 0));
        c.Register("voice.radio", "Tune radio channel <id> (0 = off); hold B to talk on it.", "voice.radio <id>", 1, 1, A, ConsoleCommandFlags.Cheat, (_, a) => Voice(a[0], 1));
        c.Register("voice.bucket", "Proximity voice bucket (only same-bucket players hear you nearby; interiors, missions).", "voice.bucket <n>", 1, 1, A, ConsoleCommandFlags.Cheat, (_, a) => Voice(a[0], 2));
        c.Register("voice.talk", "Open a voice channel without holding a key: none|prox|phone|radio.", "voice.talk <mode>", 1, 1, L, ConsoleCommandFlags.None, (_, a) => Ok("talk=" + (ViceVoice.Latched = ViceVoice.ParseTalk(a[0]))));
        c.Register("replay.save", "Save the server's last 5 minutes to a replay file.", "replay.save [path]", 0, 1, A, ConsoleCommandFlags.None, (_, a) =>
            ReplayRecorderSystem.Instance == null ? Err("no replay recorder in this process") : Ok("replay: " + ReplayRecorderSystem.Instance.Save(a.Count > 0 ? a[0] : null)));
    }

    static string Status()
    {
        var sb = new StringBuilder();
        sb.Append($"role={ViceBootstrap.ActiveRole} fps={1f / Mathf.Max(1e-4f, Time.smoothDeltaTime):0} bot={ViceArgs.Bot}\n");
        sb.Append($"skipresim={ViceArgs.SkipResim}(tol {ViceArgs.SkipResimTol}) input={ViceArgs.InputSendInterval}/{ViceArgs.InputSkipUnchanged} smallphysics={ViceArgs.SmallPhysics}({SmallPhysicsSystem.InWorld0} in world 0, {SmallPhysicsSystem.Parked} parked)\n");
        foreach (var w in World.All)
        {
            if (!w.IsClient() && !w.IsServer()) continue;
            var em = w.EntityManager;
            int Count<T>() { using var q = em.CreateEntityQuery(ComponentType.ReadOnly<T>()); return q.CalculateEntityCount(); }
            sb.Append($"{w.Name}: players={Count<PlayerTag>()} cars={Count<ViceCar>()} rows={Count<TrafficRow>()} peds={Count<PedRow>()} pedFull={Count<PedWalker>()} ghosts={Count<GhostInstance>()} predicted={Count<PredictedGhost>()}");
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<SkipResimulationStats>()))
                if (!q.IsEmpty) { var s = q.GetSingleton<SkipResimulationStats>(); sb.Append($" snapshots compared={s.Compared} skipped={s.Skipped} mismatched={s.Mismatched}"); }
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CommandSendGate>()))
                if (!q.IsEmpty) { var s = q.GetSingleton<CommandSendGate>(); sb.Append($" input sent={s.Sent} skipped={s.Skipped}"); }
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    // ---- tuning: this process's worlds; the line also goes to the server (Run)
    static ConsoleCommandResult Tune(string key, float v)
    {
        int dot = key.IndexOf('.');
        if (dot < 0) return Err("use Table.Field");
        var table = TuningStore.Table(key.Substring(0, dot));
        if (table == null) return Err("tables: VehicleHandling, RagdollTuning, GameTuning");
        var field = table.GetField(key.Substring(dot + 1), BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (field == null) return Err("no field " + key);
        int n = 0;
        foreach (var w in World.All)
        {
            if (!w.IsClient() && !w.IsServer()) continue;
            var em = w.EntityManager;
            using var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadWrite(table) }, Options = EntityQueryOptions.IncludePrefab });
            using var ents = q.ToEntityArray(Allocator.Temp);
            foreach (var e in ents)
            {
                if (table == typeof(VehicleHandling) && em.HasComponent<VehicleKind>(e) && em.GetComponentData<VehicleKind>(e).Type != VehicleType.Car) continue;   // the car's row only (bike / boat have their own)
                if (table == typeof(VehicleHandling)) { var c = em.GetComponentData<VehicleHandling>(e); object b = c; TuningStore.SetField(field, b, v); em.SetComponentData(e, (VehicleHandling)b); }
                else if (table == typeof(RagdollTuning)) { var c = em.GetComponentData<RagdollTuning>(e); object b = c; TuningStore.SetField(field, b, v); em.SetComponentData(e, (RagdollTuning)b); }
                else { var c = em.GetComponentData<GameTuning>(e); object b = c; TuningStore.SetField(field, b, v); em.SetComponentData(e, (GameTuning)b); }
                n++;
            }
        }
        TuningStore.Remember(table.Name, field.Name, v);
        return Ok($"{table.Name}.{field.Name} = {v.ToString(CultureInfo.InvariantCulture)} ({n} entities; tune.save to keep)");
    }

    static string TuneList(string only)
    {
        var sb = new StringBuilder();
        var w = ServerWorld() ?? ClientWorld();
        foreach (var t in TuningStore.Tables)
        {
            if (only != null && !t.Name.Equals(only, StringComparison.OrdinalIgnoreCase)) continue;
            object cur = null;
            if (w != null)
            {
                using var q = w.EntityManager.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly(t) }, Options = EntityQueryOptions.IncludePrefab });
                using var ents = q.ToEntityArray(Allocator.Temp);
                if (ents.Length > 0)
                {
                    if (t == typeof(VehicleHandling)) cur = w.EntityManager.GetComponentData<VehicleHandling>(ents[0]);
                    else if (t == typeof(RagdollTuning)) cur = w.EntityManager.GetComponentData<RagdollTuning>(ents[0]);
                    else cur = w.EntityManager.GetComponentData<GameTuning>(ents[0]);
                }
            }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
                if (f.FieldType == typeof(float) || f.FieldType == typeof(int) || f.FieldType == typeof(byte))
                    sb.Append(t.Name).Append('.').Append(f.Name).Append(" = ").Append(cur != null ? Convert.ToString(f.GetValue(cur), CultureInfo.InvariantCulture) : "?").Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    static ConsoleCommandResult SetTuning(string field, float v) => Tune("GameTuning." + field, math.saturate(v));

    // ---- server-side actions (s_CallerWorld is the server world, s_Caller the caller's player)
    static bool Caller(out EntityManager em, out float3 pos, out float3 fwd, out uint tick)
    {
        em = default; pos = fwd = 0; tick = 0;
        if (s_CallerWorld == null || !s_CallerWorld.IsCreated || s_Caller == Entity.Null) return false;
        em = s_CallerWorld.EntityManager;
        if (!em.Exists(s_Caller)) return false;
        var xf = em.GetComponentData<LocalTransform>(s_Caller);
        pos = xf.Position; fwd = math.forward(xf.Rotation);
        var seat = em.GetComponentData<PlayerSeat>(s_Caller);
        if (seat.Car != Entity.Null && em.Exists(seat.Car)) { var c = em.GetComponentData<LocalTransform>(seat.Car); pos = c.Position; fwd = math.forward(c.Rotation); }
        fwd.y = 0; fwd = math.normalizesafe(fwd, new float3(0, 0, 1));
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>());
        tick = q.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick;
        return true;
    }

    static Entity SpawnCar(EntityManager em, float3 p, quaternion q, float3 vel, uint tick, string reason)
    {
        using var pq = em.CreateEntityQuery(ComponentType.ReadOnly<GamePrefabs>());
        var prefabs = pq.GetSingleton<GamePrefabs>();
        var c = em.Instantiate(prefabs.Car);
        em.SetComponentData(c, LocalTransform.FromPositionRotation(p, q));
        em.SetComponentData(c, new PhysicsVelocity { Linear = vel });
        em.SetComponentData(c, new ViceCar { Kind = 1, Color = (byte)(tick % 6) });
        em.SetComponentData(c, new GhostOwner { NetworkId = -1 });
        em.AddComponentData(c, new CarCalm());
        EventLog.Write(s_CallerWorld, tick, c, "spawn_car", reason);
        return c;
    }

    static ConsoleCommandResult SpawnCars(int n)
    {
        if (!Caller(out var em, out var p, out var f, out var tick)) return Err("no caller player on the server");
        n = math.clamp(n, 1, 20);
        var right = math.cross(math.up(), f);
        for (int i = 0; i < n; i++)
            SpawnCar(em, p + f * (8 + 6 * (i / 3)) + right * (3 * (i % 3 - 1)) + new float3(0, 0.5f, 0), quaternion.LookRotationSafe(f, math.up()), 0, tick, "console");
        return Ok($"spawned {n} car(s)");
    }

    static ConsoleCommandResult SpawnType(byte type)
    {
        if (!Caller(out var em, out var p, out var f, out var tick)) return Err("no caller player on the server");
        var e = BikeBoat.Spawn(em, type, p + f * 5f + new float3(0, 1f, 0), quaternion.LookRotationSafe(f, math.up()));
        if (e == Entity.Null) return Err("no prefab");
        EventLog.Write(s_CallerWorld, tick, e, type == VehicleType.Boat ? "spawn_boat" : "spawn_bike", "console");
        return Ok(type == VehicleType.Boat ? "spawned a boat" : "spawned a bike");
    }

    static ConsoleCommandResult SpawnPeds(int n)
    {
        if (!Caller(out var em, out var p, out _, out var tick)) return Err("no caller player on the server");
        using var pq = em.CreateEntityQuery(ComponentType.ReadOnly<GamePrefabs>());
        var prefabs = pq.GetSingleton<GamePrefabs>();
        int block = Lanes.BlockOf(p);
        float s = Lanes.Project(block, p, Lanes.PedOffset, Lanes.PedCorner);
        n = math.clamp(n, 1, 50);
        var rng = new Unity.Mathematics.Random(tick | 1);
        for (int i = 0; i < n; i++)
        {
            var e = em.Instantiate(prefabs.PedRow);
            em.SetComponentData(e, new PedRow { Block = (ushort)block, S0 = s + rng.NextFloat(-15f, 15f), Tick0 = tick, Speed = rng.NextFloat(1.1f, 1.6f) * (rng.NextBool() ? 1 : -1), Look = (byte)rng.NextInt(0, 8) });
        }
        EventLog.Write(s_CallerWorld, tick, Entity.Null, "spawn_peds", "console", $"\"count\":{n},\"block\":{block}");
        return Ok($"spawned {n} pedestrian(s) on block {block}");
    }

    static ConsoleCommandResult Voice(string v, int what)
    {
        if (!Caller(out var em, out _, out _, out _)) return Err("no caller player on the server");
        if (!em.HasComponent<Dissonance.Integrations.NetcodeForEntities.VoiceRouting>(s_Caller)) return Err("player has no VoiceRouting");
        var r = em.GetComponentData<Dissonance.Integrations.NetcodeForEntities.VoiceRouting>(s_Caller);
        int n = int.Parse(v, CultureInfo.InvariantCulture);
        if (what == 0) r.PhoneCall = n; else if (what == 1) r.Radio = n; else r.Bucket = n;
        em.SetComponentData(s_Caller, r);
        return Ok($"voice bucket={r.Bucket} phone={r.PhoneCall} radio={r.Radio}");
    }

    static ConsoleCommandResult Teleport(IReadOnlyList<string> a)
    {
        if (!Caller(out var em, out _, out _, out var tick)) return Err("no caller player on the server");
        var seat = em.GetComponentData<PlayerSeat>(s_Caller);
        float3 target;
        if (a[0].Equals("car", StringComparison.OrdinalIgnoreCase))
        {
            using var lq = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerLink>());
            Entity car = Entity.Null;
            foreach (var l in lq.ToComponentDataArray<PlayerLink>(Allocator.Temp)) if (l.Player == s_Caller) car = l.Car;
            if (car == Entity.Null || !em.Exists(car)) return Err("no car");
            target = em.GetComponentData<LocalTransform>(car).Position + new float3(2.5f, 0, 0);
        }
        else
        {
            if (a.Count < 2) return Err("tp <x> <z>");
            target = new float3(F(a[0]), 0.3f, F(a[1]));
        }
        {   // spawn-height snap (GTA FindGroundZFor3DCoord): onto the loaded ground, not into a roof or under a raised slab
            using var pq = em.CreateEntityQuery(ComponentType.ReadOnly<PhysicsWorldSingleton>());
            if (pq.TryGetSingleton<PhysicsWorldSingleton>(out var pw) && CollisionGateSystem.GroundY(pw.CollisionWorld, new float3(target.x, 0, target.z), out var gy, 3f)) target.y = gy + 0.1f;
        }
        if (seat.Car != Entity.Null && em.Exists(seat.Car) && em.GetComponentData<ThirdPersonCharacterControl>(s_Caller).Seated != 0)
        {
            var c = em.GetComponentData<LocalTransform>(seat.Car); c.Position = target + new float3(0, Lanes.CarRide, 0); em.SetComponentData(seat.Car, c);
            em.SetComponentData(seat.Car, new PhysicsVelocity());
        }
        var xf = em.GetComponentData<LocalTransform>(s_Caller); xf.Position = target; em.SetComponentData(s_Caller, xf);
        EventLog.Write(s_CallerWorld, tick, s_Caller, "teleport", "console", $"\"to\":\"{target.x:0.0},{target.z:0.0}\"");
        return Ok($"teleported to {target.x:0.0} {target.z:0.0}");
    }

    static ConsoleCommandResult Ragdoll(float speed)
    {
        if (!Caller(out var em, out var p, out var f, out var tick)) return Err("no caller player on the server");
        if (em.GetComponentData<ThirdPersonCharacterControl>(s_Caller).Seated != 0) return Err("get out of the car first");
        var tr = em.GetComponentData<RagdollTrigger>(s_Caller);
        RagdollAuthoritySystem.Write(ref tr, TriggerKind.Car, 0, -f * speed, p + new float3(0, 0.9f, 0), tick);
        em.SetComponentData(s_Caller, tr);
        EventLog.Write(s_CallerWorld, tick, s_Caller, "ragdoll_trigger", "console", $"\"speed\":{speed:0.0}");
        return Ok("knocked down");
    }

    static ConsoleCommandResult CarHit(float speed)
    {
        if (!Caller(out var em, out var p, out var f, out var tick)) return Err("no caller player on the server");
        var start = p + f * 16f + new float3(0, Lanes.CarRide + 0.1f, 0);
        SpawnCar(em, start, quaternion.LookRotationSafe(-f, math.up()), -f * speed, tick, "carhit");
        return Ok($"car coming at {speed:0} m/s");
    }
}

public struct ConsoleRequestRpc : IRpcCommand { public FixedString512Bytes Line; }
public struct ConsoleReplyRpc : IRpcCommand { public FixedString512Bytes Text; }

/// Server: runs console lines sent by clients, acting on the sender's player; replies with the output.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
public partial class ConsoleServerSystem : SystemBase
{
    protected override void OnUpdate()
    {
        var em = EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<ConsoleRequestRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
        using var ents = q.ToEntityArray(Allocator.Temp);
        foreach (var e in ents)
        {
            var line = em.GetComponentData<ConsoleRequestRpc>(e).Line.ToString();
            var conn = em.GetComponentData<ReceiveRpcCommandRequest>(e).SourceConnection;
            em.DestroyEntity(e);
            Entity player = Entity.Null;
            if (em.HasComponent<PlayerLink>(conn)) player = em.GetComponentData<PlayerLink>(conn).Player;
            var text = ViceConsole.Execute(line, World, player);
            var reply = em.CreateEntity();
            var f = new FixedString512Bytes(); f.CopyFromTruncated(text);
            em.AddComponentData(reply, new ConsoleReplyRpc { Text = f });
            em.AddComponentData(reply, new SendRpcCommandRequest { TargetConnection = conn });
        }
    }
}

/// Client: prints server replies.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
public partial class ConsoleClientSystem : SystemBase
{
    protected override void OnUpdate()
    {
        var em = EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<ConsoleReplyRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
        using var ents = q.ToEntityArray(Allocator.Temp);
        foreach (var e in ents)
        {
            var text = em.GetComponentData<ConsoleReplyRpc>(e).Text.ToString();
            em.DestroyEntity(e);
            if (text.Length > 0) ViceConsole.Print("[server] " + text);
        }
    }
}
