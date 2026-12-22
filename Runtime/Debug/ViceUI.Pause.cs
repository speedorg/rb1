using System;
using Unity.Entities;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using Unity.Scripting.LifecycleManagement;

/// Pause panel (UI Toolkit, ViceHud.uss): Esc / pad Menu opens Resume, Settings, Quit. Single player (a host with one
/// player, no split screen, no other connection): the game freezes until Resume (#74: Time.timeScale 0 stops the netcode
/// ticks, so traffic, peds, cops, physics, animation and mission timers stop; audio pauses). More than one player: the
/// panel opens and the game keeps running (the host serves the others). Local input is blocked while it is open
/// (ClientInputSystem.Suppressed).
/// Esc closes the dev console first, then the settings page, then the panel. Settings edit ViceSettings.Current live and
/// are saved on Back / Resume.
public partial class ViceUI
{
    [AutoStaticsCleanup]
    public static bool PauseOpen;
    /// The pause panel froze the game (single player); Time.timeScale is 0 while this is set.
    [AutoStaticsCleanup]
    public static bool TimeFrozen;
    [AutoStaticsCleanup]
    static float s_ScaleBefore = 1f;
    VisualElement m_Pause, m_PauseMain, m_PauseSettings;
    Button m_Resume, m_Back;

    /// The settings page is showing (inside the open pause panel).
    public bool SettingsOpen => PauseOpen && m_PauseSettings != null && m_PauseSettings.style.display == DisplayStyle.Flex;

    void BuildPause(VisualElement parent)
    {
        m_Pause = new VisualElement();
        m_Pause.AddToClassList("vice-pause");
        var card = new VisualElement();
        card.AddToClassList("vice-pause__card");
        m_Pause.Add(card);

        m_PauseMain = new VisualElement();
        var title = new Label("PAUSED");
        title.AddToClassList("vice-pause__title");
        m_PauseMain.Add(title);
        m_Resume = PauseButton(m_PauseMain, "Resume", () => SetPause(false));
        PauseButton(m_PauseMain, "Settings", () => ShowSettings(true));
        PauseButton(m_PauseMain, "Quit", Quit);
        card.Add(m_PauseMain);

        m_PauseSettings = new VisualElement();
        var st = new Label("SETTINGS");
        st.AddToClassList("vice-pause__title");
        m_PauseSettings.Add(st);
        var s = ViceSettings.Current;
        SettingSlider("Master volume", 0f, 1f, s.MasterVolume, v => ViceSettings.Current.MasterVolume = v);
        SettingSlider("Sound effects", 0f, 1f, s.SfxVolume, v => ViceSettings.Current.SfxVolume = v);
        SettingSlider("Music", 0f, 1f, s.MusicVolume, v => ViceSettings.Current.MusicVolume = v);
        SettingSlider("Voice chat", 0f, 1f, s.VoiceVolume, v => ViceSettings.Current.VoiceVolume = v);
        SettingSlider("Mouse sensitivity", ViceSettings.MinSensitivity, ViceSettings.MaxSensitivity, s.MouseSensitivity, v => ViceSettings.Current.MouseSensitivity = v);
        SettingSlider("Pad sensitivity", ViceSettings.MinSensitivity, ViceSettings.MaxSensitivity, s.PadSensitivity, v => ViceSettings.Current.PadSensitivity = v);
        var inv = new Toggle("Invert Y") { value = s.InvertY };
        inv.AddToClassList("vice-pause__row");
        inv.RegisterValueChangedCallback(e => ViceSettings.Current.InvertY = e.newValue);
        m_PauseSettings.Add(inv);
        SettingSlider("Field of view", ViceSettings.MinFov, ViceSettings.MaxFov, s.FieldOfView, v => ViceSettings.Current.FieldOfView = v);
        m_Back = PauseButton(m_PauseSettings, "Back", () => ShowSettings(false));
        card.Add(m_PauseSettings);

        parent.Add(m_Pause);
        m_Pause.style.display = DisplayStyle.None;
        m_PauseSettings.style.display = DisplayStyle.None;
    }

    static Button PauseButton(VisualElement parent, string text, Action click)
    {
        var b = new Button(click) { text = text };
        b.AddToClassList("vice-pause__button");
        parent.Add(b);
        return b;
    }

    void SettingSlider(string label, float lo, float hi, float value, Action<float> set)
    {
        var sl = new Slider(label, lo, hi) { value = value, showInputField = true };
        sl.AddToClassList("vice-pause__row");
        sl.RegisterValueChangedCallback(e => { set(e.newValue); ViceSettings.Apply(); });
        m_PauseSettings.Add(sl);
    }

    /// Esc / pad Menu: the console closes first, then the settings page, then the panel toggles.
    public void Escape()
    {
        if (ConsoleOpen) { SetConsole(false); return; }
        if (ShopOpen) { SetShop(false); return; }
        if (MapOpen) { SetMap(false); return; }
        if (SettingsOpen) { ShowSettings(false); return; }
        SetPause(!PauseOpen);
    }

    public void SetPause(bool open)
    {
        if (m_Pause == null) return;
        bool was = PauseOpen;
        PauseOpen = open;
        m_Pause.style.display = open ? DisplayStyle.Flex : DisplayStyle.None;
        m_PauseMain.style.display = DisplayStyle.Flex;
        m_PauseSettings.style.display = DisplayStyle.None;
        ApplyInputBlock();
        ApplyFreeze();
        if (open) m_Resume.schedule.Execute(() => m_Resume.Focus());
        else if (was) ViceSettings.Commit();
    }

    /// Freeze rule (pure, tested): only a host with one player, no split screen and no other connection stops time.
    public static bool ShouldFreeze(bool pauseOpen, string role, bool split, int players, int connections)
        => pauseOpen && role == "host" && !split && players <= 1 && connections <= 1;

    /// Players and connections in the host world (-1, -1 when there is none).
    static (int players, int connections) HostCounts()
    {
        foreach (var w in World.All)
        {
            if (!w.IsCreated || !w.IsHost()) continue;
            var em = w.EntityManager;
            using var pq = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>());
            using var cq = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkId>());
            return (pq.CalculateEntityCount(), cq.CalculateEntityCount());
        }
        return (-1, -1);
    }

    /// Called on open / close and every frame while open: a second player joining a frozen game unfreezes it.
    void ApplyFreeze()
    {
        bool freeze = false;
        if (PauseOpen && ViceBootstrap.ActiveRole == "host" && !ViceArgs.Split)
        {
            var (players, conns) = HostCounts();
            freeze = players >= 0 && ShouldFreeze(true, ViceBootstrap.ActiveRole, ViceArgs.Split, players, conns);
        }
        if (freeze == TimeFrozen) return;
        TimeFrozen = freeze;
        if (freeze) { s_ScaleBefore = Time.timeScale > 0f ? Time.timeScale : 1f; Time.timeScale = 0f; }
        else Time.timeScale = s_ScaleBefore;
        AudioListener.pause = freeze;
    }

    void ShowSettings(bool on)
    {
        m_PauseMain.style.display = on ? DisplayStyle.None : DisplayStyle.Flex;
        m_PauseSettings.style.display = on ? DisplayStyle.Flex : DisplayStyle.None;
        if (on) m_Back.schedule.Execute(() => m_Back.Focus());
        else { ViceSettings.Commit(); m_Resume.schedule.Execute(() => m_Resume.Focus()); }
    }

    /// Local input and the cursor: free while the console or the pause panel is open.
    void ApplyInputBlock()
    {
        bool block = ConsoleOpen || PauseOpen || MapOpen || ShopOpen;
        ClientInputSystem.Suppressed = block;
        UnityEngine.Cursor.lockState = block ? CursorLockMode.None : CursorLockMode.Locked;
        UnityEngine.Cursor.visible = block;
    }

    /// Esc, pad Menu (start) and, while paused, pad B.
    void PauseKeys(Keyboard kb)
    {
        var pad = Gamepad.current;
        bool esc = (kb != null && kb.escapeKey.wasPressedThisFrame) || (pad != null && pad.startButton.wasPressedThisFrame)
                   || (PauseOpen && pad != null && pad.buttonEast.wasPressedThisFrame);
        if (esc) Escape();
        if (PauseOpen) ApplyFreeze();
    }

    static void Quit()
    {
        ViceSettings.Commit();
        if (TimeFrozen) { TimeFrozen = false; Time.timeScale = s_ScaleBefore; AudioListener.pause = false; }
#if UNITY_EDITOR
        UnityEditor.EditorApplication.ExitPlaymode();
#else
        Application.Quit();
#endif
    }
}
