using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Dissonance;
using Dissonance.Config;
using Dissonance.Integrations.NetcodeForEntities;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using Unity.Scripting.LifecycleManagement;

/// Game glue for the Dissonance integration (Assets/VoiceNet): voice settings, playback with distance rolloff,
/// push-to-talk keys. Routing (bucket, phone call, radio) lives on the player ghost (VoiceRouting) and is set by the
/// server (console voice.* commands, later missions and interiors).
public static partial class ViceVoice
{
    /// Channel opened without holding a key (console voice.talk).
    [AutoStaticsCleanup]
    public static VoiceTalk Latched;
    [AutoStaticsCleanup]
    static GameObject s_Playback;
    [AutoStaticsCleanup]
    static float[] s_TestClip;

    public static VoiceTalk ParseTalk(string s)
    {
        switch (s.ToLowerInvariant())
        {
            case "prox": case "proximity": case "1": return VoiceTalk.Proximity;
            case "phone": case "2": return VoiceTalk.Phone;
            case "radio": case "3": return VoiceTalk.Radio;
            default: return VoiceTalk.None;
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Init()
    {
        ViceArgs.Parse();
        Latched = VoiceTalk.None;
        VoiceSettings.Instance.FrameSize = FrameSize.Small;      // 20 ms frames: lowest latency
        NfeVoiceServerSystem.DefaultPolicy = new NfeVoiceRoutingPolicy { ProximityCutoff = 40f };
        NfeServer.Policy = null;                                  // Editor without domain reload: take the fresh policy
        NfeVoice.Destroy();                                       // ...and forget the last Play's comms
        NfeVoice.ConfigureComms = Configure;
        NfeVoice.CommsCreated -= OnComms;
        NfeVoice.CommsCreated += OnComms;
        VoiceTest.Reset();
    }

    static void Configure(GameObject go, bool isServer)
    {
        if (isServer) return;
        if (VoiceTest.Active)
        {
            s_TestClip ??= WavMicrophoneCapture.LoadWav(Path.Combine(Application.streamingAssetsPath, "voice", "talker1.wav"));
            go.AddComponent<WavMicrophoneCapture>().Clip = s_TestClip;   // headless: a recorded clip is the microphone
        }
        else if (ViceArgs.Bot) go.AddComponent<WavMicrophoneCapture>();   // bots: silence, never the machine's real microphone
        if (s_Playback == null)
        {
            var src = Resources.Load<GameObject>("PlaybackPrefab");
            if (src != null)
            {
                s_Playback = Object.Instantiate(src);
                s_Playback.SetActive(false);
                Object.DontDestroyOnLoad(s_Playback);
                var a = s_Playback.GetComponent<AudioSource>();
                a.spatialBlend = 1; a.rolloffMode = AudioRolloffMode.Logarithmic; a.minDistance = 1; a.maxDistance = 60;
                a.dopplerLevel = 0; a.spread = 0;
                a.outputAudioMixerGroup = ViceSound.Group("Voice");   // the mixer's voice group (ticket #14)
            }
        }
        if (s_Playback != null) go.GetComponent<DissonanceComms>().PlaybackPrefab = s_Playback;
        go.GetComponent<DissonanceComms>().RemoteVoiceVolume = ViceSettings.Current.VoiceVolume;
    }

    /// Voice volume (pause menu settings) on every live comms.
    public static void ApplyVolume()
    {
        foreach (var c in Object.FindObjectsByType<DissonanceComms>(FindObjectsInactive.Include))
            c.RemoteVoiceVolume = ViceSettings.Current.VoiceVolume;
    }

    static void OnComms(DissonanceComms c) => c.GetComponent<NfeCommsNetwork>().VoicePacketReceived += p => VoiceTest.OnPacket(p.SenderPlayerId);
}

/// Push to talk: hold V (proximity), B (radio channel), P (phone call). Off while the console is open or a test drives voice.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
[UpdateBefore(typeof(NfeVoicePresentationSystem))]
public partial class VicePushToTalkSystem : SystemBase
{
    protected override void OnUpdate()
    {
        if (VoiceTest.Active) return;
        var t = ViceVoice.Latched;
        var k = Keyboard.current;
        if (k != null && !ViceUI.ConsoleOpen && !ViceUI.PauseOpen)
        {
            if (k.vKey.isPressed) t = VoiceTalk.Proximity;
            else if (k.bKey.isPressed) t = VoiceTalk.Radio;
            else if (k.pKey.isPressed) t = VoiceTalk.Phone;
        }
        NfeVoicePresentationSystem.Talk = t;
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// Voice scenario (-vice-test voice): a single-world host plus two client processes. The host's server world moves the
// three players and sets their routing per phase, tells every process who talks on which channel, and judges the
// voice packets each process received from the talker (Dissonance VoicePacketReceived, after the relay filter).
// The host's own player runs through the loopback peer, so phases 0 and 1 prove host -> client and client -> host.
// ---------------------------------------------------------------------------------------------------------------------

public struct VoicePhaseRpc : IRpcCommand { public int Phase; public int Talker; public byte Mode; public byte Done; }
public struct VoiceCountRpc : IRpcCommand { public int Phase; public int Sender; public int Count; public int Raw; }

public static partial class VoiceTest
{
    public const float PhaseSeconds = 8f, SettleFrom = 1.5f, SettleTo = 7f;
    public static bool Active => ViceArgs.Test == "voice";
    [AutoStaticsCleanup]
    public static int Phase = -1, Talker;
    [AutoStaticsCleanup]
    public static VoiceTalk Mode;
    [AutoStaticsCleanup]
    public static bool Done;
    [AutoStaticsCleanup]
    public static float PhaseStart;
    /// (phase, sender NetworkId) -> packets inside the settled window / all packets of the phase.
    [AutoStaticsCleanup]
    public static readonly Dictionary<(int, int), int> Settled = new Dictionary<(int, int), int>(), Raw = new Dictionary<(int, int), int>();

    public static void Reset() { Phase = -1; Talker = 0; Mode = VoiceTalk.None; Done = false; Settled.Clear(); Raw.Clear(); }

    public static int MyId => NfeVoice.CommsName != null && NfeVoice.CommsName.StartsWith("p") && int.TryParse(NfeVoice.CommsName.Substring(1), out var n) ? n : 0;

    public static void SetPhase(int phase, int talker, VoiceTalk mode, bool done)
    {
        if (phase == Phase && done == Done) return;
        Phase = phase; Talker = talker; Mode = mode; Done = done; PhaseStart = Time.realtimeSinceStartup;
        bool me = !done && talker != 0 && talker == MyId;
        NfeVoicePresentationSystem.Talk = me ? mode : VoiceTalk.None;
        var mic = NfeVoice.Comms != null ? NfeVoice.Comms.GetComponent<WavMicrophoneCapture>() : null;
        if (mic != null) { if (me) mic.Play(); else mic.Stop(); }
        Debug.Log($"[Voice] phase {phase} talker p{talker} {mode} me={me} done={done}");
    }

    public static void OnPacket(string sender)
    {
        if (!Active || Phase < 0 || Done) return;
        if (sender == null || sender.Length < 2 || !int.TryParse(sender.Substring(1), out var nid)) return;
        var key = (Phase, nid);
        Raw.TryGetValue(key, out var r); Raw[key] = r + 1;
        float el = Time.realtimeSinceStartup - PhaseStart;
        if (el >= SettleFrom && el <= SettleTo) { Settled.TryGetValue(key, out var s); Settled[key] = s + 1; }
    }
}

/// Client side of the scenario: follow the phase RPCs; when done, report counts to the server and quit.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
public partial class VoiceTestClientSystem : SystemBase
{
    double m_QuitAt = -1;
    bool m_Sent;

    protected override void OnCreate() { if (!VoiceTest.Active) Enabled = false; }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<VoicePhaseRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>()))
        {
            using var es = q.ToEntityArray(Allocator.Temp);
            foreach (var e in es)
            {
                var m = em.GetComponentData<VoicePhaseRpc>(e);
                VoiceTest.SetPhase(m.Phase, m.Talker, (VoiceTalk)m.Mode, m.Done != 0);
                em.DestroyEntity(e);
            }
        }
        if (World.IsHost()) return;                       // the host's counts are read in-process by the server side
        if (VoiceTest.Done && !m_Sent)
        {
            m_Sent = true;
            foreach (var kv in VoiceTest.Raw)
            {
                VoiceTest.Settled.TryGetValue(kv.Key, out var s);
                Send(new VoiceCountRpc { Phase = kv.Key.Item1, Sender = kv.Key.Item2, Count = s, Raw = kv.Value });
            }
            Send(new VoiceCountRpc { Phase = -1 });           // end marker
            m_QuitAt = SystemAPI.Time.ElapsedTime + 4;
        }
        if (m_QuitAt > 0 && SystemAPI.Time.ElapsedTime > m_QuitAt) ViceRun.Quit(0);
    }

    void Send(VoiceCountRpc c)
    {
        var r = EntityManager.CreateEntity();
        EntityManager.AddComponentData(r, c);
        EntityManager.AddComponent<SendRpcCommandRequest>(r);
    }
}

/// Server side of the scenario (runs in the host's world): phases, positions, routing, judging, results JSON.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
public partial class VoiceTestServerSystem : SystemBase
{
    // who: 0 = host player, 1 = client A, 2 = client B
    struct P { public string Name; public int Talker; public VoiceTalk Mode; public bool BFar; public int PhoneH, PhoneB, RadioA, RadioB, BucketB; public int[] Yes, No; }
    [NoAutoStaticsCleanup]
    static readonly P[] Phases =
    {
        new P { Name = "near_host_talks", Talker = 0, Mode = VoiceTalk.Proximity, Yes = new[] { 1, 2 }, No = new int[0] },
        new P { Name = "near_client_talks", Talker = 1, Mode = VoiceTalk.Proximity, Yes = new[] { 0, 2 }, No = new int[0] },
        new P { Name = "far_cutoff", Talker = 1, Mode = VoiceTalk.Proximity, BFar = true, Yes = new[] { 0 }, No = new[] { 2 } },
        new P { Name = "phone", Talker = 0, Mode = VoiceTalk.Phone, BFar = true, PhoneH = 7, PhoneB = 7, Yes = new[] { 2 }, No = new[] { 1 } },
        new P { Name = "radio", Talker = 2, Mode = VoiceTalk.Radio, BFar = true, RadioA = 3, RadioB = 3, Yes = new[] { 1 }, No = new[] { 0 } },
        new P { Name = "bucket", Talker = 1, Mode = VoiceTalk.Proximity, BucketB = 2, Yes = new[] { 0 }, No = new[] { 2 } },
    };
    const int MinPackets = 40, MaxStray = 3;
    static readonly float3 Base = new float3(10, 0.45f, 30), Far = new float3(-290, 0.45f, -280);

    readonly Entity[] m_Who = new Entity[3];
    readonly int[] m_Nid = new int[3];
    int m_Phase = -1; double m_PhaseStart, m_Ready = -1, m_DoneAt = -1;
    bool m_Finished;
    readonly Dictionary<(int recv, int phase, int sender), (int settled, int raw)> m_Counts = new Dictionary<(int, int, int), (int, int)>();
    readonly HashSet<int> m_Reported = new HashSet<int>();
    readonly List<string> m_PhaseStats = new List<string>();
    long m_A0, m_DR0, m_DB0, m_DRoom0, m_Relay0;
    readonly List<(long range, long bucket)> m_Drops = new List<(long, long)>();

    protected override void OnCreate() { if (!VoiceTest.Active) Enabled = false; }

    protected override void OnUpdate()
    {
        if (m_Finished) return;
        CompleteDependency();
        var em = EntityManager;
        double now = SystemAPI.Time.ElapsedTime;
        if (now > ViceArgs.Warmup + 300) { Finish("timeout"); return; }

        // count reports from the client processes (receiver = the sending connection's NetworkId)
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<VoiceCountRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>()))
        {
            using var es = q.ToEntityArray(Allocator.Temp);
            foreach (var e in es)
            {
                var c = em.GetComponentData<VoiceCountRpc>(e);
                var src = em.GetComponentData<ReceiveRpcCommandRequest>(e).SourceConnection;
                int recv = em.HasComponent<NetworkId>(src) ? em.GetComponentData<NetworkId>(src).Value : -1;
                if (c.Phase < 0) m_Reported.Add(recv); else m_Counts[(recv, c.Phase, c.Sender)] = (c.Count, c.Raw);
                em.DestroyEntity(e);
            }
        }

        if (m_Phase < 0)
        {
            if (!FindPlayers()) { m_Ready = -1; return; }
            if (m_Ready < 0) m_Ready = now;
            if (now - m_Ready < 5 || now < ViceArgs.Warmup || VoiceTest.MyId == 0) return;
            StartPhase(0, now);
            return;
        }
        if (m_Phase < Phases.Length)
        {
            if (now - m_PhaseStart < VoiceTest.PhaseSeconds) return;
            ClosePhase();
            if (m_Phase + 1 < Phases.Length) { StartPhase(m_Phase + 1, now); return; }
            m_Phase = Phases.Length; m_DoneAt = now;
            Broadcast(new VoicePhaseRpc { Phase = m_Phase, Done = 1 });
            VoiceTest.SetPhase(m_Phase, 0, VoiceTalk.None, true);
            foreach (var kv in VoiceTest.Raw) { VoiceTest.Settled.TryGetValue(kv.Key, out var s); m_Counts[(m_Nid[0], kv.Key.Item1, kv.Key.Item2)] = (s, kv.Value); }
            m_Reported.Add(m_Nid[0]);
            return;
        }
        if (m_Reported.Contains(m_Nid[1]) && m_Reported.Contains(m_Nid[2]) || now - m_DoneAt > 15) Finish(null);
    }

    bool FindPlayers()
    {
        var em = EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<GhostOwner>(), ComponentType.ReadOnly<VoiceRouting>(), ComponentType.ReadOnly<PlayerTag>());
        using var es = q.ToEntityArray(Allocator.Temp);
        if (es.Length < 3) return false;
        Entity host = Entity.Null; var others = new List<(int, Entity)>();
        foreach (var e in es)
        {
            int nid = em.GetComponentData<GhostOwner>(e).NetworkId;
            if (em.HasComponent<GhostOwnerIsLocal>(e) && em.IsComponentEnabled<GhostOwnerIsLocal>(e)) { host = e; m_Nid[0] = nid; }
            else others.Add((nid, e));
        }
        if (host == Entity.Null || others.Count < 2) return false;
        others.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        m_Who[0] = host; m_Who[1] = others[0].Item2; m_Nid[1] = others[0].Item1; m_Who[2] = others[1].Item2; m_Nid[2] = others[1].Item1;
        return true;
    }

    void StartPhase(int i, double now)
    {
        m_Phase = i; m_PhaseStart = now;
        var p = Phases[i];
        var em = EntityManager;
        Place(m_Who[0], Base); Place(m_Who[1], Base + new float3(3, 0, 0)); Place(m_Who[2], p.BFar ? Far : Base + new float3(6, 0, 0));
        em.SetComponentData(m_Who[0], new VoiceRouting { PhoneCall = p.PhoneH });
        em.SetComponentData(m_Who[1], new VoiceRouting { Radio = p.RadioA });
        em.SetComponentData(m_Who[2], new VoiceRouting { PhoneCall = p.PhoneB, Radio = p.RadioB, Bucket = p.BucketB });
        int talker = m_Nid[p.Talker];
        Broadcast(new VoicePhaseRpc { Phase = i, Talker = talker, Mode = (byte)p.Mode });
        VoiceTest.SetPhase(i, talker, p.Mode, false);
        if (NfeServer.Policy is NfeVoiceRoutingPolicy pol) { m_A0 = pol.Allowed; m_DR0 = pol.DroppedRange; m_DB0 = pol.DroppedBucket; m_DRoom0 = pol.DroppedRoom; }
        m_Relay0 = NfeServer.RelayTicks;
    }

    void ClosePhase()
    {
        var pol = NfeServer.Policy as NfeVoiceRoutingPolicy;
        double relayMs = (NfeServer.RelayTicks - m_Relay0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        m_Drops.Add(pol == null ? (0, 0) : (pol.DroppedRange - m_DR0, pol.DroppedBucket - m_DB0));
        m_PhaseStats.Add(pol == null ? "{}" : $"{{\"allowed\":{pol.Allowed - m_A0},\"droppedRange\":{pol.DroppedRange - m_DR0},\"droppedBucket\":{pol.DroppedBucket - m_DB0},\"droppedRoom\":{pol.DroppedRoom - m_DRoom0},\"relayMs\":{relayMs.ToString("0.00", CultureInfo.InvariantCulture)}}}");
    }

    void Place(Entity e, float3 pos)
    {
        var em = EntityManager;
        em.SetComponentData(e, LocalTransform.FromPosition(pos));
        if (em.HasComponent<KinematicCharacterBody>(e)) { var kb = em.GetComponentData<KinematicCharacterBody>(e); kb.RelativeVelocity = 0; em.SetComponentData(e, kb); }
    }

    void Broadcast(VoicePhaseRpc m)
    {
        var em = EntityManager;
        var r = em.CreateEntity();
        em.AddComponentData(r, m);
        em.AddComponent<SendRpcCommandRequest>(r);                 // TargetConnection null = every connection
    }

    void Finish(string why)
    {
        m_Finished = true;
        var sb = new StringBuilder("{\"test\":\"voice\",\"players\":{");
        sb.Append($"\"host\":{m_Nid[0]},\"a\":{m_Nid[1]},\"b\":{m_Nid[2]}}},\"phases\":[");
        int pass = 0;
        for (int i = 0; i < Phases.Length; i++)
        {
            var p = Phases[i];
            int talker = m_Nid[p.Talker];
            bool ok = why == null;
            var rs = new StringBuilder();
            foreach (var w in p.Yes) { m_Counts.TryGetValue((m_Nid[w], i, talker), out var c); ok &= c.settled >= MinPackets; rs.Append($"{(rs.Length > 0 ? "," : "")}\"{Who(w)}\":{c.settled}"); }
            foreach (var w in p.No) { m_Counts.TryGetValue((m_Nid[w], i, talker), out var c); ok &= c.settled <= MaxStray; rs.Append($"{(rs.Length > 0 ? "," : "")}\"{Who(w)}(none)\":{c.settled}"); }
            // the server filter itself must have acted (not only the sender's or Dissonance's own room filter)
            if (p.Name == "far_cutoff") ok &= i < m_Drops.Count && m_Drops[i].range > 0;
            if (p.Name == "bucket") ok &= i < m_Drops.Count && m_Drops[i].bucket > 0;
            if (ok) pass++;
            sb.Append(i > 0 ? "," : "").Append($"{{\"name\":\"{p.Name}\",\"talker\":\"{Who(p.Talker)}\",\"mode\":\"{p.Mode}\",\"received\":{{{rs}}},\"relay\":{(i < m_PhaseStats.Count ? m_PhaseStats[i] : "{}")},\"result\":\"{(ok ? "pass" : "fail")}\"}}");
        }
        bool all = pass == Phases.Length && ViceRun.InvariantFailures == 0;
        sb.Append($"],\"passed\":{pass},\"total\":{Phases.Length},\"reports\":{m_Reported.Count},\"minPackets\":{MinPackets},\"maxStray\":{MaxStray},\"note\":\"{why ?? ""}\",\"invariantFailures\":{ViceRun.InvariantFailures},\"result\":\"{(all ? "pass" : "fail")}\"}}");
        var json = sb.ToString();
        Debug.Log("[Vice] VOICE " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ViceArgs.Out))); File.WriteAllText(ViceArgs.Out, json); }
        ViceRun.Quit(all ? 0 : 1);
    }

    static string Who(int w) => w == 0 ? "host" : w == 1 ? "a" : "b";
}
