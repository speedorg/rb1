using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Headless melee scenario (-vice-test melee: in-process server + 2 clients). The server-side director drives both clients'
/// inputs through beats (jab, combo knockdown + get-up, block, dodge, kick stagger -> knockdown, stomp, sprint attack) and
/// checks each against the server's melee events. Every beat gets a hash of its events (move, result, tier, ticks after the
/// beat's first event);
/// the run hash chains them, so two runs can be compared tick for tick. Inputs go through the real input path (client
/// CharInput -> server), so prediction, lag compensation and hit-stop are exercised.
public static partial class MeleeScenario
{
    public struct Want { public float2 Move; public byte Sprint, Block; public int Attack, Kick, Dodge; }
    public struct Ev { public byte Move, Result, Tier; public uint Tick; public bool VictimIsB; public float Health; }

    public static bool Active => ViceArgs.Test == "melee";
    [AutoStaticsCleanup]
    public static readonly Dictionary<int, Want> Wants = new();   // by NetworkId
    [AutoStaticsCleanup]
    public static readonly List<Ev> Events = new();
    [AutoStaticsCleanup]
    public static Entity A, B;

    public static void OnServerEvent(Entity attacker, Entity victim, byte move, byte result, byte tier, uint tick, float health)
    {
        if (!Active || victim == Entity.Null) return;
        Events.Add(new Ev { Move = move, Result = result, Tier = tier, Tick = tick, VictimIsB = victim == B, Health = health });
    }
}

/// Server -> one client: the director's wanted input (counts of presses so far; held values).
public struct MeleeWantRpc : IRpcCommand
{
    public float2 Move; public byte Sprint, Block; public int Attack, Kick, Dodge;
}

/// Client: applies the director's wanted input to the local player (after the device/bot input).
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(GhostInputSystemGroup))]
[UpdateAfter(typeof(ClientInputSystem))]
public partial class MeleeScenarioInputSystem : SystemBase
{
    MeleeScenario.Want m_Done, m_Want;
    bool m_Have;

    protected override void OnCreate() { if (!(MeleeScenario.Active || LifeScenarioSystem.Active) || World.IsServer()) Enabled = false; }   // the Life scenario's player fists use it too

    protected override void OnUpdate()
    {
        var em = EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<MeleeWantRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>()))
        {
            using var rpcs = q.ToEntityArray(Allocator.Temp);
            foreach (var r in rpcs)
            {
                var m = em.GetComponentData<MeleeWantRpc>(r);
                m_Want = new MeleeScenario.Want { Move = m.Move, Sprint = m.Sprint, Block = m.Block, Attack = m.Attack, Kick = m.Kick, Dodge = m.Dodge };
                m_Have = true;
            }
            em.DestroyEntity(rpcs);
        }
        if (!m_Have) return;
        var w = m_Want;
        foreach (var ci in SystemAPI.Query<RefRW<CharInput>>().WithAll<PlayerTag, GhostOwnerIsLocal>())
        {
            var c = new CharInput { Move = w.Move, Sprint = w.Sprint, Block = w.Block };
            if (w.Attack > m_Done.Attack) { c.Attack.Set(); m_Done.Attack++; }
            if (w.Kick > m_Done.Kick) { c.Kick.Set(); m_Done.Kick++; }
            if (w.Dodge > m_Done.Dodge) { c.Dodge.Set(); m_Done.Dodge++; }
            ci.ValueRW = c;
        }
    }
}

/// Server: the director.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(MeleeHitSystem))]
public partial class MeleeScenarioSystem : SystemBase
{
    class Beat { public string Name; public string Result = "pending"; public string Note = ""; public uint Hash; public int Events; }

    readonly List<Beat> m_Beats = new();
    int m_Beat = -1, m_Step;
    uint m_BeatStart, m_StepTick;
    int m_EvFrom;
    int m_NidA, m_NidB;
    float m_Start = -1;
    float3 m_Base, m_Fwd;
    bool m_Done;
    byte m_SeenMove;

    [NoAutoStaticsCleanup]
    static readonly string[] k_Beats = { "jab", "combo_knockdown_getup", "block", "dodge", "kick_stagger_knockdown", "stomp", "sprint_attack" };

    protected override void OnCreate()
    {
        if (!MeleeScenario.Active) { Enabled = false; return; }
        RequireForUpdate<GameReady>();
        RequireForUpdate<MeleeConfig>();
    }

    readonly Dictionary<int, MeleeScenario.Want> m_Sent = new();

    protected override void OnUpdate()
    {
        if (m_Done) return;
        Direct();
        if (!m_Done) SendWants();
    }

    /// Wanted inputs travel to each client as a reliable RPC when they change (works in-process and across processes).
    void SendWants()
    {
        var em = EntityManager;
        var conns = new List<(int, Entity)>();
        foreach (var (nid, conn) in SystemAPI.Query<RefRO<NetworkId>>().WithAll<NetworkStreamInGame>().WithEntityAccess()) conns.Add((nid.ValueRO.Value, conn));
        foreach (var (id, conn) in conns)
        {
            if (!MeleeScenario.Wants.TryGetValue(id, out var w)) continue;
            if (m_Sent.TryGetValue(id, out var last) && last.Equals(w)) continue;
            m_Sent[id] = w;
            var r = em.CreateEntity();
            em.AddComponentData(r, new MeleeWantRpc { Move = w.Move, Sprint = w.Sprint, Block = w.Block, Attack = w.Attack, Kick = w.Kick, Dodge = w.Dodge });
            em.AddComponentData(r, new SendRpcCommandRequest { TargetConnection = conn });
        }
    }

    void Direct()
    {
        var em = EntityManager;
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        uint tick = nt.ServerTick.TickIndexForValidTick;
        if (m_Start < 0) m_Start = UnityEngine.Time.realtimeSinceStartup;
        float elapsed = UnityEngine.Time.realtimeSinceStartup - m_Start;
        if (elapsed > ViceArgs.Warmup + 240f) { Finish(tick, "timeout"); return; }

        if (m_Beat < 0)
        {
            if (elapsed < ViceArgs.Warmup) return;
            // two players on foot
            var players = new List<(int nid, Entity e)>();
            foreach (var (o, e) in SystemAPI.Query<RefRO<GhostOwner>>().WithAll<PlayerTag>().WithEntityAccess()) players.Add((o.ValueRO.NetworkId, e));
            if (players.Count < 2) return;
            players.Sort((x, y) => x.nid.CompareTo(y.nid));
            (m_NidA, MeleeScenario.A) = players[0];
            (m_NidB, MeleeScenario.B) = players[1];
            // quiet street: no traffic or pedestrians to wander into the fight
            var gt = SystemAPI.GetSingletonRW<GameTuning>();
            gt.ValueRW.TrafficDensity = 0; gt.ValueRW.PedDensity = 0;
            m_Base = em.GetComponentData<LocalTransform>(MeleeScenario.A).Position;
            m_Fwd = math.forward(em.GetComponentData<LocalTransform>(MeleeScenario.A).Rotation); m_Fwd.y = 0; m_Fwd = math.normalizesafe(m_Fwd, new float3(0, 0, 1));
            foreach (var n in k_Beats) m_Beats.Add(new Beat { Name = n });
            NextBeat(tick);
            return;
        }

        var bt = m_Beats[m_Beat];
        uint t = tick - m_StepTick;
        var ev = NewEvents();
        var bodyB = em.GetComponentData<MeleeBody>(MeleeScenario.B);
        bool bKnocked = em.GetComponentData<ThirdPersonCharacterControl>(MeleeScenario.B).Knocked != 0;
        var actA = em.GetComponentData<MeleeActor>(MeleeScenario.A);

        switch (bt.Name)
        {
            case "jab":
                if (m_Step == 0) { Place(1.5f); Step(tick); }
                else if (m_Step == 1 && t > 45) { Press(m_NidA, attack: 1); Step(tick); }
                else if (m_Step == 2)
                {
                    if (Has(ev, MeleeMove.Jab, MeleeResult.Hit, HitTier.Flinch) && t > 40) Pass(tick, $"health {bodyB.Health:0}");
                    else if (t > 120) Fail(tick, "no jab hit");
                }
                break;
            case "combo_knockdown_getup":
                if (m_Step == 0) { Place(1.5f); Step(tick); }
                else if (m_Step == 1 && t > 45) { Press(m_NidA, attack: 1); Step(tick); }
                else if (m_Step == 2 && t == 10) Press(m_NidA, attack: 1);
                else if (m_Step == 2 && t == 22) Press(m_NidA, attack: 1);
                else if (m_Step == 2 && t > 22)
                {
                    bool ok = Has(ev, MeleeMove.Jab, MeleeResult.Hit, 255) && Has(ev, MeleeMove.Cross, MeleeResult.Hit, 255) && Has(ev, MeleeMove.Hook, MeleeResult.Hit, HitTier.Knockdown);
                    if (ok && bKnocked) Step(tick);
                    else if (t > 150) Fail(tick, $"combo: {Describe(ev)} knocked={bKnocked}");
                }
                else if (m_Step == 3)
                {
                    if (!bKnocked && t > 10) Pass(tick, $"got up after {t / 60f:0.0} s");
                    else if (t > 600) Fail(tick, "no get-up in 10 s");
                }
                break;
            case "block":
                if (m_Step == 0) { Place(1.5f); Want(m_NidB, block: 1); Step(tick); }
                else if (m_Step == 1 && t > 45) { Press(m_NidA, attack: 1); Step(tick); }
                else if (m_Step == 2)
                {
                    if (Has(ev, MeleeMove.Jab, MeleeResult.Blocked, 255) && t > 30) { Want(m_NidB, block: 0); Pass(tick, $"health {bodyB.Health:0.0}"); }
                    else if (t > 120) { Want(m_NidB, block: 0); Fail(tick, $"block: {Describe(ev)}"); }
                }
                break;
            case "dodge":
                if (m_Step == 0) { Place(1.6f); Step(tick); }
                else if (m_Step == 1 && t > 45) { Press(m_NidA, kick: 1); Step(tick); }
                else if (m_Step == 2 && t >= 2) { Press(m_NidB, dodge: 1); Step(tick); } // both inputs travel the same lag
                else if (m_Step == 2 && t > 60) Fail(tick, "kick never started");
                else if (m_Step == 3 && t > 60)
                {
                    bool hit = false; foreach (var e in ev) if (e.VictimIsB && e.Result == MeleeResult.Hit) hit = true;
                    if (!hit && Has(ev, MeleeMove.Kick, MeleeResult.Dodged, 255)) Pass(tick, "i-frames");
                    else Fail(tick, $"dodge: {Describe(ev)}");
                }
                break;
            case "kick_stagger_knockdown":
                if (m_Step == 0) { Place(1.6f); Step(tick); }
                else if (m_Step == 1 && t > 45) { Press(m_NidA, kick: 1); Step(tick); }
                else if (m_Step == 2 && Has(ev, MeleeMove.Kick, MeleeResult.Hit, HitTier.Stagger)) Step(tick);
                else if (m_Step == 3) { Press(m_NidA, kick: 1); Step(tick); } // buffered into the cancel window at any lead up to ~18 ticks
                else if (m_Step == 2 && t > 120) Fail(tick, $"first kick: {Describe(ev)}");
                else if (m_Step == 4)
                {
                    if (Has(ev, MeleeMove.Kick, MeleeResult.Hit, HitTier.Knockdown) && bKnocked) Pass(tick, "");
                    else if (t > 150) Fail(tick, $"second kick: {Describe(ev)} knocked={bKnocked}");
                }
                break;
            case "stomp":
                // B is still down from the kick: put A next to it and stomp
                if (m_Step == 0)
                {
                    if (!bKnocked) { Fail(tick, "B not down"); break; }
                    float bSpeed = math.length(em.GetComponentData<KinematicCharacterBody>(MeleeScenario.B).RelativeVelocity);
                    if ((actA.Move != 0 || bSpeed > 0.3f) && t < 60) break; // A idle, B slid to a stop
                    var pb = em.GetComponentData<LocalTransform>(MeleeScenario.B).Position;
                    var pa = em.GetComponentData<LocalTransform>(MeleeScenario.A).Position;
                    float3 d = pb - pa; d.y = 0; d = math.normalizesafe(d, m_Fwd);
                    Teleport(MeleeScenario.A, new float3(pb.x, pa.y, pb.z) - d * 1.1f, d);
                    Step(tick);
                }
                else if (m_Step == 1 && t > 4) { Press(m_NidA, attack: 1); Step(tick); }
                else if (m_Step == 2)
                {
                    if (actA.Move != 0) m_SeenMove = actA.Move;
                    if (Has(ev, MeleeMove.Stomp, MeleeResult.Hit, 255)) Pass(tick, $"health {bodyB.Health:0}");
                    else if (t > 90) Fail(tick, $"stomp: {Describe(ev)} knocked={bKnocked} moveA={MeleeMove.Names[m_SeenMove]} dist={math.distance(em.GetComponentData<LocalTransform>(MeleeScenario.A).Position, em.GetComponentData<LocalTransform>(MeleeScenario.B).Position):0.00}");
                }
                break;
            case "sprint_attack":
                if (m_Step == 0) { if (!bKnocked) { Place(9f); Step(tick); } else if (t > 900) Fail(tick, "B never got up"); }
                else if (m_Step == 1 && t > 50) { Want(m_NidA, move: m_Fwd.xz, sprint: 1); Step(tick); }
                else if (m_Step == 2)
                {
                    float dist = math.distance(em.GetComponentData<LocalTransform>(MeleeScenario.A).Position, em.GetComponentData<LocalTransform>(MeleeScenario.B).Position);
                    if (dist < 5f) { Press(m_NidA, attack: 1); Step(tick); }
                    else if (t > 180) Fail(tick, $"never closed in (dist {dist:0.0})");
                }
                else if (m_Step == 3)
                {
                    if (t == 3) Want(m_NidA, move: 0, sprint: 0);
                    if (Has(ev, MeleeMove.SprintAttack, MeleeResult.Hit, HitTier.Knockdown) && bKnocked) Pass(tick, "");
                    else if (t > 120) Fail(tick, $"sprint attack: {Describe(ev)} knocked={bKnocked}");
                }
                break;
        }
    }

    // ---- helpers

    List<MeleeScenario.Ev> NewEvents() => MeleeScenario.Events.GetRange(m_EvFrom, MeleeScenario.Events.Count - m_EvFrom);

    static bool Has(List<MeleeScenario.Ev> ev, byte move, byte result, byte tier)
    {
        foreach (var e in ev) if (e.VictimIsB && e.Move == move && e.Result == result && (tier == 255 || e.Tier == tier)) return true;
        return false;
    }

    static string Describe(List<MeleeScenario.Ev> ev)
    {
        if (ev.Count == 0) return "no events";
        var sb = new StringBuilder();
        foreach (var e in ev) sb.Append(MeleeMove.Names[e.Move]).Append('/').Append(MeleeResult.Names[e.Result]).Append('/').Append(HitTier.Names[e.Tier]).Append(' ');
        return sb.ToString().TrimEnd();
    }

    void Step(uint tick) { m_Step++; m_StepTick = tick; }

    void NextBeat(uint tick)
    {
        m_Beat++;
        m_Step = 0; m_StepTick = tick; m_BeatStart = tick; m_EvFrom = MeleeScenario.Events.Count;
        MeleeScenario.Wants[m_NidA] = Keep(m_NidA);
        MeleeScenario.Wants[m_NidB] = Keep(m_NidB);
        if (m_Beat >= m_Beats.Count) Finish(tick, null);
    }

    static MeleeScenario.Want Keep(int nid)
    {
        MeleeScenario.Wants.TryGetValue(nid, out var w);
        return new MeleeScenario.Want { Attack = w.Attack, Kick = w.Kick, Dodge = w.Dodge };
    }

    void Close(uint tick, string result, string note)
    {
        var bt = m_Beats[m_Beat];
        bt.Result = result; bt.Note = note;
        var ev = NewEvents();
        uint h = math.hash(new uint2((uint)m_Beat, (uint)ev.Count));
        // tick offsets from the beat's first event: input arrival jitter (in-process clients) shifts a whole beat, not its rhythm
        uint t0 = ev.Count > 0 ? ev[0].Tick : 0;
        foreach (var e in ev) h = math.hash(new uint4(h, (uint)(e.Move | e.Result << 8 | e.Tier << 16 | (e.VictimIsB ? 1u << 24 : 0)), e.Tick - t0, 0));
        bt.Hash = h; bt.Events = ev.Count;
        Debug.Log($"[Vice] MELEE beat {bt.Name}: {result} {note} events={ev.Count} hash={h:x8} ({Describe(ev)})");
        NextBeat(tick);
    }

    void Pass(uint tick, string note) => Close(tick, "pass", note);
    void Fail(uint tick, string note) => Close(tick, "fail", note);

    void Want(int nid, float2? move = null, byte? sprint = null, byte? block = null)
    {
        MeleeScenario.Wants.TryGetValue(nid, out var w);
        if (move.HasValue) w.Move = move.Value;
        if (sprint.HasValue) w.Sprint = sprint.Value;
        if (block.HasValue) w.Block = block.Value;
        MeleeScenario.Wants[nid] = w;
    }

    void Press(int nid, int attack = 0, int kick = 0, int dodge = 0)
    {
        MeleeScenario.Wants.TryGetValue(nid, out var w);
        w.Attack += attack; w.Kick += kick; w.Dodge += dodge;
        MeleeScenario.Wants[nid] = w;
    }

    /// A at the base facing forward, B `dist` ahead facing A; both rested (health, poise, stun).
    void Place(float dist)
    {
        Teleport(MeleeScenario.A, m_Base, m_Fwd);
        Teleport(MeleeScenario.B, m_Base + m_Fwd * dist, -m_Fwd);
        var fresh = MeleeTable.FreshBody(SystemAPI.GetSingleton<MeleeConfig>().Blob);
        EntityManager.SetComponentData(MeleeScenario.A, fresh);
        EntityManager.SetComponentData(MeleeScenario.B, fresh);
    }

    void Teleport(Entity e, float3 p, float3 fwd)
    {
        var em = EntityManager;
        em.SetComponentData(e, LocalTransform.FromPositionRotation(p, quaternion.LookRotationSafe(fwd, math.up())));
        var kb = em.GetComponentData<KinematicCharacterBody>(e);
        kb.RelativeVelocity = 0;
        em.SetComponentData(e, kb);
    }

    void Finish(uint tick, string why)
    {
        m_Done = true;
        foreach (var bt in m_Beats) if (bt.Result == "pending") bt.Result = why ?? "skipped";
        int pass = 0; uint run = 0;
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("{\"test\":\"melee\",\"beats\":[");
        for (int i = 0; i < m_Beats.Count; i++)
        {
            var bt = m_Beats[i];
            if (bt.Result == "pass") pass++;
            run = math.hash(new uint2(run, bt.Hash));
            sb.Append(i > 0 ? "," : "").Append($"{{\"name\":\"{bt.Name}\",\"result\":\"{bt.Result}\",\"events\":{bt.Events},\"hash\":\"{bt.Hash:x8}\",\"note\":\"{bt.Note.Replace("\"", "'")}\"}}");
        }
        bool ok = pass == m_Beats.Count && m_Beats.Count > 0 && ViceRun.InvariantFailures == 0;
        sb.Append($"],\"passed\":{pass},\"total\":{m_Beats.Count},\"runHash\":\"{run:x8}\",\"hits\":{MeleeHitSystem.Hits},\"blocks\":{MeleeHitSystem.Blocks},\"dodges\":{MeleeHitSystem.Dodges},\"lagComp\":{(ViceArgs.LagComp ? 1 : 0)},\"rewindQueries\":{MeleeHitSystem.RewindQueries},\"rewindUsPerQuery\":{(MeleeHitSystem.RewindQueries > 0 ? MeleeHitSystem.RewindMs * 1000.0 / MeleeHitSystem.RewindQueries : 0).ToString("0.0", ci)},\"queryUsPerCheck\":{(MeleeHitSystem.RewindQueries > 0 ? MeleeHitSystem.QueryMs * 1000.0 / MeleeHitSystem.RewindQueries : 0).ToString("0.0", ci)},\"invariantFailures\":{ViceRun.InvariantFailures},\"result\":\"{(ok ? "pass" : "fail")}\"}}");
        var json = sb.ToString();
        Debug.Log("[Vice] MELEE " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ViceArgs.Out))); File.WriteAllText(ViceArgs.Out, json); }
        MeleeScenario.Wants.Clear();
        ViceRun.Quit(ok ? 0 : 1);
    }
}
