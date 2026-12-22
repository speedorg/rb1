using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using UnityEngine;
using UnityEngine.InputSystem;
using Unity.Scripting.LifecycleManagement;

/// Car radio rules (ticket #41): the station cycle and the shared station clock. Pure, so EditMode tests call the same code.
public static partial class CarRadio
{
    public const int Off = -1;

    /// Keyboard N / pad left shoulder (LB) cycle stations while seated: not used in a car by the player input map
    /// (LB blocks / throws only on foot; d-pad down is Passenger / shuffle).
    public static bool KeyPressed()
    {
        var k = Keyboard.current; var g = Gamepad.current;
        return (k != null && k.nKey.wasPressedThisFrame) || (g != null && g.leftShoulder.wasPressedThisFrame);
    }

    /// 1 -> 2 -> ... -> n -> off -> 1 (indices from 0; Off = -1).
    public static int Next(int station, int count)
    {
        if (count <= 0) return Off;
        if (station == Off) return 0;
        return station + 1 < count ? station + 1 : Off;
    }

    /// Where a station is on the shared clock: every station plays its playlist end to end, forever, from clock 0 (shifted by
    /// its offset), whether anyone listens or not, so getting back in resumes mid-song. False for an empty playlist.
    public static bool Locate(float[] lengths, double clock, out int track, out float pos)
    {
        track = 0; pos = 0f;
        if (lengths == null || lengths.Length == 0) return false;
        double total = 0;
        foreach (var l in lengths) total += math.max(0f, l);
        if (total <= 0.01) return false;
        double t = clock % total;
        if (t < 0) t += total;
        for (int i = 0; i < lengths.Length; i++)
        {
            float l = math.max(0f, lengths[i]);
            if (t < l) { track = i; pos = (float)t; return true; }
            t -= l;
        }
        track = lengths.Length - 1; pos = 0f;
        return true;
    }

    [AutoStaticsCleanup]
    static RadioStations s_Table;
    public static RadioStations Table => s_Table != null ? s_Table : (s_Table = Resources.Load<RadioStations>("RadioStations"));

    /// The radio HUD value in client world `w` (the station name, "Off"), null when the local player is not in a car.
    public static string HudLine(World w)
    {
        if (w == null || !w.IsCreated) return null;
        var r = w.GetExistingSystemManaged<CarRadioSystem>();
        return r != null && r.Enabled ? r.HudLine : null;
    }
}

/// The car's radio station (GTA: the station belongs to the car): 0-based index, CarRadioState.Off = off. Replicated, so the
/// driver and a passenger hear the same station; only the server changes it (RadioPressRpc from the driver's client).
public struct CarRadioState : IComponentData
{
    public const byte Off = 255;
    [GhostField] public byte Station;   // a new car starts on station 1 (index 0)
    public int Index => Station == Off ? CarRadio.Off : Station;
}

/// Client -> server: the driver pressed the radio key (N / pad LB) once.
public struct RadioPressRpc : IRpcCommand { }

/// Server: a radio press from a seated driver cycles that car's station (station 1 -> 2 -> ... -> off -> 1).
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
public partial class CarRadioServerSystem : SystemBase
{
    [AutoStaticsCleanup]
    public static int Changes;

    protected override void OnUpdate()
    {
        var em = EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<RadioPressRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
        if (q.IsEmpty) return;
        using var reqs = q.ToEntityArray(Unity.Collections.Allocator.Temp);
        int count = CarRadio.Table != null ? CarRadio.Table.Stations.Length : 0;
        foreach (var r in reqs)
        {
            var conn = em.GetComponentData<ReceiveRpcCommandRequest>(r).SourceConnection;
            em.DestroyEntity(r);
            if (!em.Exists(conn) || !em.HasComponent<NetworkId>(conn)) continue;
            int nid = em.GetComponentData<NetworkId>(conn).Value;
            foreach (var (own, seat, e) in SystemAPI.Query<RefRO<GhostOwner>, RefRO<PlayerSeat>>().WithAll<PlayerTag>().WithEntityAccess())
            {
                if (own.ValueRO.NetworkId != nid) continue;
                var car = seat.ValueRO.Car;
                if (car == Entity.Null || !em.Exists(car) || !em.HasComponent<CarRadioState>(car) || !em.HasComponent<ViceCar>(car) || em.GetComponentData<ViceCar>(car).Driver != e) break;
                var st = em.GetComponentData<CarRadioState>(car);
                int next = CarRadio.Next(st.Index, count);
                st.Station = next == CarRadio.Off ? CarRadioState.Off : (byte)next;
                em.SetComponentData(car, st);
                Changes++;
                break;
            }
        }
    }
}

/// Client: the local player's car radio. Plays only on the client of a player seated in a car (driver or passenger) through
/// one 2D AudioSource on the Music mixer group: the car's replicated station (CarRadioState) on the server-tick clock, so
/// everyone in the car hears the same song at the same spot. The driver's radio key goes to the server (RadioPressRpc).
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class CarRadioSystem : SystemBase
{
    AudioSource m_Src;
    GameObject m_Root;
    int m_Pred = int.MinValue;   // the driver's own press, ahead of the replicated car state
    int m_Pending, m_PlayStation = int.MinValue, m_PlayTrack = -1;
    float[] m_Len = System.Array.Empty<float>();

    /// 0-based station index, or CarRadio.Off.
    public int Station { get; private set; }
    public bool Seated { get; private set; }
    public Entity Car { get; private set; }
    /// Radio key presses taken (seated presses change the station; on foot they do nothing).
    public int Presses { get; private set; }
    public int Track => m_PlayTrack;
    public AudioSource Source => m_Src;
    public AudioClip Clip => m_Src != null ? m_Src.clip : null;
    public bool Playing => m_Src != null && m_Src.clip != null && m_Src.isPlaying;
    /// AudioSources of this radio playing a clip (one source: 0 or 1).
    public int SourcesPlaying => Playing ? 1 : 0;
    public int StationCount => CarRadio.Table != null ? CarRadio.Table.Stations.Length : 0;
    public string StationName => Station >= 0 && Station < StationCount ? CarRadio.Table.Stations[Station].Name : null;
    /// What the HUD shows while seated: the station name, or "Off"; null on foot.
    public bool HasRadio { get; private set; }
    public string HudLine => !Seated || !HasRadio ? null : Station == CarRadio.Off ? "Off" : StationName;
    /// The station's playlist holds this clip.
    public bool InPlaylist(int station, AudioClip c)
    {
        if (c == null || station < 0 || station >= StationCount) return false;
        return System.Array.IndexOf(CarRadio.Table.Stations[station].Playlist, c) >= 0;
    }

    /// The radio key (CarRadio.KeyPressed) queues one press here; the next update applies it.
    public void PressRadioKey() => m_Pending++;

    /// The shared clock all stations run on (seconds): the server tick, the same for every client.
    public double Clock { get; private set; }

    protected override void OnCreate()
    {
        if (World.IsThinClient()) { Enabled = false; return; }
        Station = 0;
        m_Root = new GameObject("ViceRadio " + World.Name);
        Object.DontDestroyOnLoad(m_Root);
        m_Src = m_Root.AddComponent<AudioSource>();
        m_Src.playOnAwake = false; m_Src.loop = false; m_Src.spatialBlend = 0f; m_Src.volume = 0.7f;
        m_Src.outputAudioMixerGroup = ViceSound.Group("Music");
    }

    protected override void OnDestroy() { if (m_Root != null) Object.Destroy(m_Root); }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        bool seated = false; Entity car = Entity.Null, me = Entity.Null;
        foreach (var (ctl, seat, pe) in SystemAPI.Query<RefRO<ThirdPersonCharacterControl>, RefRO<PlayerSeat>>().WithAll<PlayerTag, GhostOwnerIsLocal>().WithEntityAccess())
        {
            car = seat.ValueRO.Car; me = pe;
            seated = ctl.ValueRO.Seated != 0 && car != Entity.Null && em.Exists(car);
        }
        if (!seated || car != Car) m_Pred = int.MinValue;   // a new car (or on foot): its own station
        Seated = seated; Car = seated ? car : Entity.Null;
        bool driver = seated && !(em.HasComponent<ViceCar>(car) && em.GetComponentData<ViceCar>(car).Passenger == me);   // the server ignores a passenger's press
        bool hasRadio = seated && em.HasComponent<CarRadioState>(car);   // cars; bikes and boats have none
        HasRadio = hasRadio;
        int serverSt = hasRadio ? em.GetComponentData<CarRadioState>(car).Index : CarRadio.Off;
        if (SystemAPI.TryGetSingleton<NetworkTime>(out var nt) && nt.ServerTick.IsValid)
            Clock = nt.ServerTick.TickIndexForValidTick / (double)Lanes.TickRate;

        if (seated && !ClientInputSystem.Suppressed && CarRadio.KeyPressed()) m_Pending++;
        int count = StationCount;
        while (m_Pending > 0)
        {
            m_Pending--; Presses++;
            if (driver && hasRadio)
            {   // the server cycles the car's station; the driver hears it now (predicted until the car's state agrees)
                m_Pred = CarRadio.Next(m_Pred != int.MinValue ? m_Pred : serverSt, count);
                var rpc = em.CreateEntity();
                em.AddComponent<RadioPressRpc>(rpc);
                em.AddComponent<SendRpcCommandRequest>(rpc);
            }
        }
        if (m_Pred != int.MinValue && serverSt == m_Pred) m_Pred = int.MinValue;
        if (seated) Station = m_Pred != int.MinValue ? m_Pred : serverSt;
        if (Station >= count) Station = count > 0 ? 0 : CarRadio.Off;

        if (!seated || Station == CarRadio.Off) { Stop(); return; }

        var st = CarRadio.Table.Stations[Station];
        var list = st.Playlist ?? System.Array.Empty<AudioClip>();
        if (m_Len.Length != list.Length) m_Len = new float[list.Length];
        for (int i = 0; i < list.Length; i++) m_Len[i] = list[i] != null ? list[i].length : 0f;
        if (!CarRadio.Locate(m_Len, Clock + st.ClockOffset, out int track, out float pos)) { Stop(); return; }
        // keep a playing track; (re)start on a station change, a track change or when the song ran out
        if (m_PlayStation == Station && m_PlayTrack == track && m_Src.clip == list[track] && m_Src.isPlaying) return;
        if (m_Len[track] - pos < 0.1f) { Stop(); return; }                // the last 0.1 s: the clock moves on to the next song
        m_Src.Stop();
        m_Src.clip = list[track];
        m_Src.time = math.clamp(pos, 0f, math.max(0f, m_Len[track] - 0.05f));
        m_Src.Play();
        m_PlayStation = Station; m_PlayTrack = track;
    }

    void Stop()
    {
        if (m_Src != null && m_Src.isPlaying) m_Src.Stop();
        m_PlayStation = int.MinValue; m_PlayTrack = -1;
    }
}
