using System.Collections.Generic;
using Unity.CharacterController;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Audio;
using Unity.Scripting.LifecycleManagement;

/// Client sound (ticket #14): one-shot cues from existing ECS events (shots, blasts, crashes, melee hits, the local
/// player's steps) through a pool of built-in AudioSources, engine loops for the nearest cars and siren loops on police
/// cars, all through one AudioMixer (Sfx / Music / Voice groups, Assets/Vice/Art/Audio/Resources/ViceMixer). Mute stays
/// AudioListener.volume (AudioMute: `-vice-audio`), so every cue is still voiced and counted while muted.
public enum SoundCue : byte { Pistol, Rifle, Launcher, Explosion, Crash, Punch, Kick, Footstep, Count }

/// Clips (copied from owned packs into Assets/Vice/Art/Audio/Resources/Sfx) and the mixer groups.
public static partial class ViceSound
{
    [NoAutoStaticsCleanup]
    static readonly string[][] k_Names = {
        new[] { "pistol" }, new[] { "rifle" }, new[] { "launcher" }, new[] { "explosion" },
        new[] { "crash1", "crash2", "crash3" }, new[] { "punch1", "punch2" }, new[] { "kick1", "kick2" },
        new[] { "step1", "step2", "step3", "step4" },
    };
    [AutoStaticsCleanup]
    static AudioClip[][] s_Clips;
    [AutoStaticsCleanup]
    static AudioClip s_Engine, s_Siren;
    [AutoStaticsCleanup]
    static AudioMixer s_Mixer;

    public static AudioMixer Mixer => s_Mixer != null ? s_Mixer : (s_Mixer = Resources.Load<AudioMixer>("ViceMixer"));

    /// "Sfx", "Music" or "Voice"; null without the mixer (the source then plays straight to the listener).
    public static AudioMixerGroup Group(string name)
    {
        var m = Mixer;
        if (m == null) return null;
        var g = m.FindMatchingGroups("Master/" + name);
        return g != null && g.Length > 0 ? g[0] : null;
    }

    public static AudioClip Clip(SoundCue c, int variant)
    {
        s_Clips ??= new AudioClip[k_Names.Length][];
        int i = (int)c;
        var set = s_Clips[i];
        if (set == null || set[0] == null)
        {
            set = s_Clips[i] = new AudioClip[k_Names[i].Length];
            for (int k = 0; k < set.Length; k++) set[k] = Resources.Load<AudioClip>("Sfx/" + k_Names[i][k]);
        }
        return set[(variant & 0x7fffffff) % set.Length];
    }

    public static AudioClip Engine => s_Engine != null ? s_Engine : (s_Engine = Resources.Load<AudioClip>("Sfx/engine"));

    /// No owned pack has a siren clip: a two-tone wail made once (3 s loop, 650 <-> 1300 Hz).
    public static AudioClip Siren
    {
        get
        {
            if (s_Siren != null) return s_Siren;
            const int rate = 22050, n = rate * 3;
            var d = new float[n];
            double phase = 0;
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / n;                                   // one rise and fall per loop
                float f = math.lerp(650f, 1300f, 0.5f - 0.5f * math.cos(t * 2f * math.PI));
                phase += 2 * math.PI_DBL * f / rate;
                float s = (float)math.sin(phase);
                d[i] = 0.35f * (s + 0.3f * math.sign(s));                // a little square edge: reads as a siren
            }
            s_Siren = AudioClip.Create("ViceSiren", n, 1, rate, false);
            s_Siren.SetData(d, 0);
            return s_Siren;
        }
    }

    public static AudioSource NewSource(Transform parent, string name, AudioMixerGroup g, bool loop)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var a = go.AddComponent<AudioSource>();
        a.playOnAwake = false; a.loop = loop; a.spatialBlend = 1f; a.dopplerLevel = 0f;
        a.rolloffMode = AudioRolloffMode.Logarithmic; a.minDistance = 2f; a.maxDistance = 120f;
        a.outputAudioMixerGroup = g;
        return a;
    }
}

/// One-shot voices: cue requests gather during a frame; Flush gives the free voices to the nearest requests and steals a
/// busy voice only for a request nearer than the sound it plays. Played counts every voiced cue (muted or not).
public sealed class SoundPool
{
    public const int Voices = 24;
    struct Req { public SoundCue Cue; public float3 Pos; public float Vol, Pitch, Dist; }

    readonly List<Req> m_Pending = new();
    readonly AudioSource[] m_Src;
    readonly float[] m_Until;
    readonly float3[] m_Pos;
    public readonly int[] Played = new int[(int)SoundCue.Count];
    public int Requested, Dropped, Silent;

    public SoundPool(Transform parent, AudioMixerGroup group, int voices = Voices)
    {
        m_Src = new AudioSource[voices]; m_Until = new float[voices]; m_Pos = new float3[voices];
        for (int i = 0; i < voices; i++) { m_Src[i] = ViceSound.NewSource(parent, "Sfx" + i, group, false); m_Until[i] = float.NegativeInfinity; }
    }

    public int VoiceCount => m_Src.Length;
    public bool Busy(int voice, float now) => m_Until[voice] > now;
    public float3 VoicePos(int voice) => m_Pos[voice];
    public int Active(float now) { int n = 0; for (int i = 0; i < m_Until.Length; i++) if (m_Until[i] > now) n++; return n; }
    public int Gunshots => Played[(int)SoundCue.Pistol] + Played[(int)SoundCue.Rifle] + Played[(int)SoundCue.Launcher];

    public void Request(SoundCue c, float3 pos, float vol = 1f, float pitch = 1f)
    {
        Requested++;
        m_Pending.Add(new Req { Cue = c, Pos = pos, Vol = vol, Pitch = pitch });
    }

    /// Voices this frame's requests; returns how many started.
    public int Flush(float3 listener, float now)
    {
        if (m_Pending.Count == 0) return 0;
        for (int i = 0; i < m_Pending.Count; i++) { var r = m_Pending[i]; r.Dist = math.distancesq(r.Pos, listener); m_Pending[i] = r; }
        m_Pending.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        int started = 0;
        for (int i = 0; i < m_Pending.Count; i++)
        {
            var r = m_Pending[i];
            int v = -1; float far = r.Dist;
            for (int k = 0; k < m_Src.Length; k++)
            {
                if (m_Until[k] <= now) { v = k; break; }
                float d = math.distancesq(m_Pos[k], listener);
                if (d > far) { far = d; v = k; }                          // the farthest busy voice, if farther than this cue
            }
            if (v < 0) { Dropped += m_Pending.Count - i; break; }          // sorted: nothing later is nearer
            var clip = ViceSound.Clip(r.Cue, Played[(int)r.Cue]);
            var a = m_Src[v];
            a.Stop();
            a.transform.position = r.Pos;
            a.clip = clip; a.volume = r.Vol; a.pitch = r.Pitch;
            if (clip != null) a.Play();
            m_Pos[v] = r.Pos;
            m_Until[v] = now + (clip != null ? math.max(0.05f, clip.length / math.max(0.1f, r.Pitch)) : 0.3f);
            if (clip != null) Played[(int)r.Cue]++; else Silent++;      // only a cue whose clip went to an AudioSource counts
            started++;
        }
        m_Pending.Clear();
        return started;
    }
}

/// Looping voices kept on the nearest keys (cars): Set gets the wanted keys, nearest first.
public sealed class LoopBank
{
    readonly AudioSource[] m_Src;
    readonly Entity[] m_Key;
    readonly AudioClip m_Clip;

    public LoopBank(Transform parent, string name, AudioMixerGroup group, int voices, AudioClip clip)
    {
        m_Clip = clip; m_Src = new AudioSource[voices]; m_Key = new Entity[voices];
        for (int i = 0; i < voices; i++) m_Src[i] = ViceSound.NewSource(parent, name + i, group, true);
    }

    public int Count { get { int n = 0; foreach (var k in m_Key) if (k != Entity.Null) n++; return n; } }
    public bool Playing(Entity key) { foreach (var k in m_Key) if (k == key && key != Entity.Null) return true; return false; }
    public Entity Key(int i) => m_Key[i];
    public int VoiceCount => m_Key.Length;
    /// The voice's AudioSource really plays a loop clip (not only assigned to a key): clip set, looping, isPlaying.
    public bool Audible(int i) { var a = m_Src[i]; return a != null && a.clip != null && a.loop && a.isPlaying; }
    /// Keys whose voice is audible (the beat's "engine loop playing" count).
    public float Pitch(int i) => m_Src[i] != null ? m_Src[i].pitch : -1f;
    public int AudibleCount { get { int n = 0; for (int v = 0; v < m_Key.Length; v++) if (m_Key[v] != Entity.Null && Audible(v)) n++; return n; } }

    public void Set(List<(Entity key, float3 pos, float dist, float pitch, float vol)> want)
    {
        int n = math.min(want.Count, m_Key.Length);
        for (int v = 0; v < m_Key.Length; v++)
        {
            if (m_Key[v] == Entity.Null) continue;
            bool keep = false;
            for (int i = 0; i < n; i++) if (want[i].key == m_Key[v]) { keep = true; break; }
            if (!keep) { m_Src[v].Stop(); m_Key[v] = Entity.Null; }
        }
        for (int i = 0; i < n; i++)
        {
            var w = want[i];
            int v = System.Array.IndexOf(m_Key, w.key);
            if (v < 0)
            {
                v = System.Array.IndexOf(m_Key, Entity.Null);
                m_Key[v] = w.key;
                m_Src[v].clip = m_Clip;
                if (m_Clip != null) m_Src[v].Play();
            }
            var a = m_Src[v];
            a.transform.position = w.pos; a.pitch = w.pitch; a.volume = w.vol;
        }
    }

    public void Clear() { for (int v = 0; v < m_Key.Length; v++) { if (m_Src[v] != null) m_Src[v].Stop(); m_Key[v] = Entity.Null; } }
}

/// Client: reads the replicated events each frame and voices them. One per client world (the beat reads the counters).
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
[UpdateAfter(typeof(ShotFxSystem))]
public partial class SoundSystem : SystemBase
{
    public const int Engines = 8, Sirens = 4;
    public SoundPool Pool { get; private set; }
    LoopBank m_Engines, m_Sirens;
    GameObject m_Root;
    readonly Dictionary<Entity, uint> m_CrashSeq = new();
    readonly Dictionary<Entity, byte> m_MeleeSeq = new();
    readonly Dictionary<Entity, float3> m_CarPos = new();
    readonly List<(Entity key, float3 pos, float dist, float pitch, float vol)> m_Want = new(), m_WantSiren = new();
    readonly List<Entity> m_Gone = new();
    float m_Stride;
    uint m_Rand = 0x9e3779b9u;

    public int Gunshots => Pool?.Gunshots ?? 0;
    public int EnginesPlaying => m_Engines?.AudibleCount ?? 0;
    public int SirensPlaying => m_Sirens?.AudibleCount ?? 0;
    public bool EngineOn(Entity car) => m_Engines != null && m_Engines.Playing(car);

    /// An engine loop is audibly playing (AudioSource with the engine clip, isPlaying) for the car this client knows by that
    /// ghost id (the beat matches the server's car this way).
    public bool EngineOnGhost(int ghostId)
    {
        if (m_Engines == null) return false;
        for (int v = 0; v < m_Engines.VoiceCount; v++)
        {
            var k = m_Engines.Key(v);
            if (k != Entity.Null && m_Engines.Audible(v) && EntityManager.Exists(k) && EntityManager.HasComponent<GhostInstance>(k) && EntityManager.GetComponentData<GhostInstance>(k).ghostId == ghostId) return true;
        }
        return false;
    }

    /// Audible engine-loop voices for the car with that ghost id, and the pitch of the last one (-1 when none): the beat's measured values.
    public int EngineVoicesOnGhost(int ghostId, out float pitch)
    {
        pitch = -1f; int n = 0;
        if (m_Engines == null) return 0;
        for (int v = 0; v < m_Engines.VoiceCount; v++)
        {
            var k = m_Engines.Key(v);
            if (k != Entity.Null && m_Engines.Audible(v) && EntityManager.Exists(k) && EntityManager.HasComponent<GhostInstance>(k) && EntityManager.GetComponentData<GhostInstance>(k).ghostId == ghostId)
            { n++; pitch = m_Engines.Pitch(v); }
        }
        return n;
    }

    public void Cue(SoundCue c, float3 pos, float vol = 1f, float pitch = 1f) => Pool?.Request(c, pos, vol, pitch);

    protected override void OnCreate()
    {
        if (World.IsThinClient()) { Enabled = false; return; }
        m_Root = new GameObject("ViceSound " + World.Name);
        Object.DontDestroyOnLoad(m_Root);
        var sfx = ViceSound.Group("Sfx");
        Pool = new SoundPool(m_Root.transform, sfx);
        m_Engines = new LoopBank(m_Root.transform, "Engine", sfx, Engines, ViceSound.Engine);
        m_Sirens = new LoopBank(m_Root.transform, "Siren", sfx, Sirens, ViceSound.Siren);
    }

    protected override void OnDestroy() { if (m_Root != null) Object.Destroy(m_Root); }

    float Rand(float lo, float hi) { m_Rand ^= m_Rand << 13; m_Rand ^= m_Rand >> 17; m_Rand ^= m_Rand << 5; return math.lerp(lo, hi, (m_Rand & 0xffff) / 65535f); }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        float dt = UnityEngine.Time.deltaTime, now = UnityEngine.Time.realtimeSinceStartup;
        float3 listener = default; bool haveMe = false;

        // the local player's footsteps (on foot, grounded, moving)
        foreach (var (xf, body, ctl) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<KinematicCharacterBody>, RefRO<ThirdPersonCharacterControl>>().WithAll<PlayerTag, GhostOwnerIsLocal>())
        {
            listener = xf.ValueRO.Position; haveMe = true;
            float speed = math.length(body.ValueRO.RelativeVelocity.xz);
            if (ctl.ValueRO.Seated != 0 || !body.ValueRO.IsGrounded || speed < 0.6f) { m_Stride = 0; continue; }
            m_Stride += speed * dt;
            float stride = speed > 4.5f ? 1.25f : 0.8f;
            if (m_Stride < stride) continue;
            m_Stride = 0;
            Cue(SoundCue.Footstep, xf.ValueRO.Position, speed > 4.5f ? 0.7f : 0.45f, Rand(0.92f, 1.08f));
        }
        var cam = Camera.main;
        if (cam != null) listener = cam.transform.position; else if (!haveMe && ViceCamera.HasTarget) listener = ViceCamera.Target;

        // melee hits (MeleeNet.Seq bumps on each result at the victim)
        foreach (var (mn, xf, e) in SystemAPI.Query<RefRO<MeleeNet>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            byte seq = mn.ValueRO.Seq;
            if (!m_MeleeSeq.TryGetValue(e, out var seen)) { m_MeleeSeq[e] = seq; continue; }   // first sight: old hits are not news
            if (seen == seq) continue;
            m_MeleeSeq[e] = seq;
            if (mn.ValueRO.Result == MeleeResult.Dodged) continue;
            byte mv = mn.ValueRO.Move;
            bool kick = mv == MeleeMove.Kick || mv == MeleeMove.SprintAttack || mv == MeleeMove.Stomp;
            Cue(kick ? SoundCue.Kick : SoundCue.Punch, xf.ValueRO.Position + new float3(0, 1.2f, 0), mn.ValueRO.Result == MeleeResult.Blocked ? 0.5f : 0.9f, Rand(0.95f, 1.05f));
        }

        // car crashes (DamageNet.Seq bumps per impact; loudness from the impulse) and the engine / siren loops
        m_Want.Clear(); m_WantSiren.Clear();
        float idt = dt > 1e-4f ? 1f / dt : 0f;
        foreach (var (vc, xf, e) in SystemAPI.Query<RefRO<ViceCar>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            float3 p = xf.ValueRO.Position;
            float speed = m_CarPos.TryGetValue(e, out var last) ? math.min(math.length(p - last) * idt, 80f) : 0f;
            m_CarPos[e] = p;
            float dist = math.distancesq(p, listener);
            if (em.HasComponent<DamageNet>(e))
            {
                var dn = em.GetComponentData<DamageNet>(e);
                if (!m_CrashSeq.TryGetValue(e, out var seen)) m_CrashSeq[e] = dn.Seq;
                else if (seen != dn.Seq)
                {
                    m_CrashSeq[e] = dn.Seq;
                    bool baseline = em.HasComponent<DamageApplied>(e) && em.GetComponentData<DamageApplied>(e).Baseline != 0
                        && em.GetComponentData<DamageApplied>(e).Seq == dn.Seq;
                    if (!baseline)
                    {
                        float j = DamageHit.DecodeImpulse(DamageWire.Unpack(dn.H0).Mag);
                        float loud = math.saturate(math.log2(math.max(j, 1000f) / 1000f) / 6f);
                        Cue(SoundCue.Crash, p, math.lerp(0.4f, 1f, loud), math.lerp(1.1f, 0.85f, loud));
                    }
                }
            }
            if (vc.ValueRO.Driver != Entity.Null || speed > 1f)
                m_Want.Add((e, p, dist, math.clamp(0.75f + speed / 22f, 0.75f, 2.2f), math.clamp(0.35f + speed / 40f, 0.35f, 0.9f)));
            if (vc.ValueRO.Color == GameLoopRules.PoliceColor)
                m_WantSiren.Add((e, p + new float3(0, 1.6f, 0), dist, 1f, 0.8f));
        }
        m_Want.Sort((a, b) => a.dist.CompareTo(b.dist));
        m_WantSiren.Sort((a, b) => a.dist.CompareTo(b.dist));
        m_Engines.Set(m_Want);
        m_Sirens.Set(m_WantSiren);

        if (m_CarPos.Count > 256)
        {   // forget despawned cars
            m_Gone.Clear();
            foreach (var k in m_CarPos.Keys) if (!em.Exists(k)) m_Gone.Add(k);
            foreach (var k in m_Gone) { m_CarPos.Remove(k); m_CrashSeq.Remove(k); }
        }
        if (m_MeleeSeq.Count > 512)
        {
            m_Gone.Clear();
            foreach (var k in m_MeleeSeq.Keys) if (!em.Exists(k)) m_Gone.Add(k);
            foreach (var k in m_Gone) m_MeleeSeq.Remove(k);
        }

        Pool.Flush(listener, now);
    }
}
