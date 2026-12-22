using UnityEngine;
using Unity.Scripting.LifecycleManagement;

public static partial class ViceArgs
{
    /// -vice-mute: silent player (tests, smoke, CI, benches). #73: the game plays sound by default.
    [AutoStaticsCleanup]
    public static bool Mute;
    /// -vice-audio: the old opt-in, now the default (kept so old command lines do not warn).
    [AutoStaticsCleanup]
    public static bool Audio;
}

/// #73: the player is audible by default; `-vice-mute` silences it. The master volume comes from ViceSettings, the Sfx
/// and Music sliders drive the ViceMixer groups (exposed SfxVolume / MusicVolume, dB). Editors stay muted
/// (AudioMuteEditor: EditorUtility.audioMasterMute).
public static partial class AudioMute
{
    [AutoStaticsCleanup]
    public static bool On = true;

    /// Audible unless the args hold -vice-mute.
    public static bool AudibleWith(string[] args) => System.Array.FindIndex(args, a => string.Equals(a, "-vice-mute", System.StringComparison.OrdinalIgnoreCase)) < 0;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Init()
    {
        ViceArgs.Parse();
        On = AudibleWith(System.Environment.GetCommandLineArgs()) && !ViceArgs.Mute;
        AudioListener.volume = On ? 1f : 0f;
    }

    /// Mixer parameter names (ViceMixer exposed parameters: the Sfx and Music group volumes).
    public const string SfxParam = "SfxVolume", MusicParam = "MusicVolume";

    /// Slider 0..1 -> mixer dB (-80 = off).
    public static float ToDb(float v) => v <= 0.0001f ? -80f : 20f * Mathf.Log10(v);

    /// Master volume on the listener (0 when muted); Sfx and Music on their mixer groups.
    public static void ApplyVolume()
    {
        var s = ViceSettings.Current;
        AudioListener.volume = On ? s.MasterVolume : 0f;
        var m = ViceSound.Mixer;
        if (m == null) return;
        SfxDb = ToDb(s.SfxVolume); MusicDb = ToDb(s.MusicVolume);
        MixerSet = m.SetFloat(SfxParam, SfxDb) & m.SetFloat(MusicParam, MusicDb);
    }

    /// What ApplyVolume last pushed (tests; a batch Editor runs no mixer, SetFloat fails there: the player log line checks it).
    [AutoStaticsCleanup]
    public static float SfxDb, MusicDb;
    [AutoStaticsCleanup]
    public static bool MixerSet;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Report()
    {   // one line in the player log: what the listener and the mixer groups play at
        ViceSettings.Apply();
        var m = ViceSound.Mixer; float sfx = 0, music = 0;
        bool ok = m != null && m.GetFloat(SfxParam, out sfx) & m.GetFloat(MusicParam, out music);
        Debug.Log($"[Vice] audio {(On ? "on" : "muted (-vice-mute)")}: listener {AudioListener.volume:0.00}, sfx {sfx:0.0} dB, music {music:0.0} dB{(ok && MixerSet ? "" : $" (mixer: read {ok}, set {MixerSet})")}");
    }
}
