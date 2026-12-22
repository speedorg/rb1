using System;
using System.IO;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Player settings (pause menu > Settings): volumes, look sensitivity, invert Y, field of view. Saved as JSON in
/// Application.persistentDataPath/settings.json, loaded and applied before the first scene. Every value is clamped on
/// load and on save: volumes 0-1, sensitivities 0.1-5 (multipliers on the camera's own look speed), FOV 50-100 degrees.
/// Readers: ViceCamera (sensitivity, invert Y, FOV), AudioMute (master on the listener, sfx and music on the ViceMixer
/// groups), ViceVoice (voice).
[Serializable]
public partial class ViceSettings
{
    public const float MinSensitivity = 0.1f, MaxSensitivity = 5f, MinFov = 50f, MaxFov = 100f;

    public float MasterVolume = 1f, SfxVolume = 1f, MusicVolume = 1f, VoiceVolume = 1f;
    public float MouseSensitivity = 1f, PadSensitivity = 1f;
    public bool InvertY;
    public float FieldOfView = 65f;

    [AutoStaticsCleanup]
    static ViceSettings s_Current;
    /// The live settings (loaded from DefaultPath on first use).
    public static ViceSettings Current => s_Current ??= Load(DefaultPath);

    public static string DefaultPath => Path.Combine(Application.persistentDataPath, "settings.json");

    public ViceSettings Clamp()
    {
        MasterVolume = Clamp01(MasterVolume); SfxVolume = Clamp01(SfxVolume); MusicVolume = Clamp01(MusicVolume); VoiceVolume = Clamp01(VoiceVolume);
        MouseSensitivity = ClampOr(MouseSensitivity, MinSensitivity, MaxSensitivity, 1f);
        PadSensitivity = ClampOr(PadSensitivity, MinSensitivity, MaxSensitivity, 1f);
        FieldOfView = ClampOr(FieldOfView, MinFov, MaxFov, 65f);
        return this;
    }

    static float Clamp01(float v) => ClampOr(v, 0f, 1f, 1f);
    static float ClampOr(float v, float lo, float hi, float fallback) => float.IsNaN(v) ? fallback : Mathf.Clamp(v, lo, hi);

    /// Read a settings file; a missing or broken file gives the defaults. Always clamped.
    public static ViceSettings Load(string path)
    {
        var s = new ViceSettings();
        try { if (File.Exists(path)) JsonUtility.FromJsonOverwrite(File.ReadAllText(path), s); }
        catch (Exception e) { Debug.LogWarning($"[settings] {path}: {e.Message}, using defaults"); s = new ViceSettings(); }
        return s.Clamp();
    }

    /// Clamp and write (pretty JSON). Errors are logged, never thrown (a read-only disk must not break the pause menu).
    public void Save(string path)
    {
        Clamp();
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonUtility.ToJson(this, true));
        }
        catch (Exception e) { Debug.LogWarning($"[settings] save {path}: {e.Message}"); }
    }

    /// Clamp, apply the values that live outside the per-frame readers (audio), and save to DefaultPath.
    public static void Commit()
    {
        Current.Clamp();
        Apply();
        Current.Save(DefaultPath);
    }

    /// The camera reads Current every frame; audio volumes are pushed here.
    public static void Apply()
    {
        AudioMute.ApplyVolume();
        ViceVoice.ApplyVolume();
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void LoadOnStart()
    {
        s_Current = Load(DefaultPath);
        Apply();
    }
}
