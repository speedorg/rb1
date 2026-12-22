using GameUI.UI.Hud;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using Unity.Scripting.LifecycleManagement;

/// UI Toolkit view: the dev console (backquote / F1 toggles, Esc closes; Enter runs, Up/Down history) over the SuperConsole core
/// (ViceConsole), the pause panel (Esc / pad Menu, ViceUI.Pause.cs) and a minimal HUD on GameUI's HudComposition: speed, health (MeleeBody), minimap dot.
/// PanelSettings is built at runtime from Resources/ViceTheme.tss, so the scene needs only this component.
public partial class ViceUI : MonoBehaviour
{
    UIDocument m_Doc;
    HudComposition m_Hud;
    HudTextWidget m_Speed, m_Health, m_Wanted, m_Money, m_Objective, m_Packages;
    VisualElement m_Console, m_Cross;
    ViceRadar m_Radar;
    ViceMap m_Map;
    Label m_Banner;
    float m_BannerUntil;
    byte m_MissionSeq;
    bool m_SeqKnown;
    byte m_SpraySeq;
    bool m_SprayKnown;
    ScrollView m_Log;
    TextField m_Input;
    int m_LogCount = -1, m_Hist = -1;
    readonly System.Collections.Generic.List<string> m_History = new();
    [AutoStaticsCleanup]
    public static bool ConsoleOpen;
    [AutoStaticsCleanup]
    public static bool MapOpen;

    void OnEnable()
    {
        var ps = ScriptableObject.CreateInstance<PanelSettings>();
        ps.themeStyleSheet = Resources.Load<ThemeStyleSheet>("ViceTheme");
        ps.scaleMode = PanelScaleMode.ScaleWithScreenSize;
        ps.referenceResolution = new Vector2Int(1920, 1080);
        ps.sortingOrder = 100;
        m_Doc = gameObject.GetComponent<UIDocument>() ?? gameObject.AddComponent<UIDocument>();
        m_Doc.panelSettings = ps;
        Build(m_Doc.rootVisualElement);
    }

    /// Builds the HUD, the console and the pause panel under root (OnEnable; tests build on a bare VisualElement).
    public void Build(VisualElement root)
    {
        root.Clear();
        root.pickingMode = PickingMode.Ignore;
        var vice = new VisualElement { pickingMode = PickingMode.Ignore };
        vice.AddToClassList("vice-root");
        var uss = Resources.Load<StyleSheet>("ViceHud");
        if (uss != null) vice.styleSheets.Add(uss);
        root.Add(vice);

        m_Hud = new HudComposition(vice, Resources.Load<StyleSheet>("GameUi/Hud"));
        m_Speed = HudBuiltIns.Status(); m_Health = HudBuiltIns.SquadStatus();
        m_Hud.Mount("speed", HudRegions.BottomRight, 0, m_Speed.View);
        m_Hud.Mount("health", HudRegions.BottomLeft, 0, m_Health.View);
        m_Wanted = HudBuiltIns.Status();
        m_Hud.Mount("wanted", HudRegions.TopLeft, 0, m_Wanted.View);
        var map = new VisualElement { pickingMode = PickingMode.Ignore };
        map.AddToClassList("vice-minimap");
        map.style.overflow = Overflow.Hidden;
        m_Radar = new ViceRadar();
        map.Add(m_Radar);
        m_Hud.Mount("minimap", HudRegions.TopRight, 0, map);
        m_Money = HudBuiltIns.Status();
        m_Hud.Mount("money", HudRegions.TopRight, 1, m_Money.View);
        m_Packages = HudBuiltIns.Status();
        m_Hud.Mount("packages", HudRegions.TopRight, 2, m_Packages.View);
        m_Objective = HudBuiltIns.Objective();
        m_Hud.Mount("objective", HudRegions.TopCenter, 0, m_Objective.View);
        // GTA's big centre words: WASTED, BUSTED, MISSION PASSED
        m_Banner = new Label { pickingMode = PickingMode.Ignore };
        m_Banner.style.position = Position.Absolute; m_Banner.style.left = 0; m_Banner.style.right = 0; m_Banner.style.top = Length.Percent(38);
        m_Banner.style.unityTextAlign = TextAnchor.MiddleCenter; m_Banner.style.fontSize = 64; m_Banner.style.unityFontStyleAndWeight = FontStyle.Bold;
        m_Banner.style.color = new Color(1f, 0.85f, 0.3f); m_Banner.style.display = DisplayStyle.None;
        vice.Add(m_Banner);

        // crosshair: the TP/FP aim ray goes through the screen centre (the camera looks through GunDefs.Eye)
        m_Cross = new VisualElement { pickingMode = PickingMode.Ignore };
        m_Cross.style.position = Position.Absolute; m_Cross.style.left = Length.Percent(50); m_Cross.style.top = Length.Percent(50);
        foreach (var (x, y, w, h) in new[] { (-14, -1, 9, 2), (5, -1, 9, 2), (-1, -14, 2, 9), (-1, 5, 2, 9) })
        {
            var bar = new VisualElement { pickingMode = PickingMode.Ignore };
            bar.style.position = Position.Absolute; bar.style.left = x; bar.style.top = y; bar.style.width = w; bar.style.height = h;
            bar.style.backgroundColor = new Color(1f, 1f, 1f, 0.85f);
            m_Cross.Add(bar);
        }
        vice.Add(m_Cross);

        m_Console = new VisualElement();
        m_Console.AddToClassList("vice-console");
        m_Log = new ScrollView(ScrollViewMode.Vertical);
        m_Log.AddToClassList("vice-console__log");
        m_Input = new TextField();
        m_Input.AddToClassList("vice-console__input");
        m_Input.RegisterCallback<KeyDownEvent>(OnKey, TrickleDown.TrickleDown);
        m_Console.Add(m_Log); m_Console.Add(m_Input);
        m_Map = new ViceMap();                       // under the console, over the HUD
        m_Map.style.display = DisplayStyle.None;
        vice.Add(m_Map);
        vice.Add(m_Console);
        BuildPause(vice);
        BuildShop(vice);                             // gun shop list (#22, ViceUI.Shop.cs)
        MapOpen = false;
        SetConsole(false);
    }

    void OnDisable() { m_Hud?.Dispose(); m_Hud = null; ConsoleOpen = false; PauseOpen = false; MapOpen = false; ShopOpen = false; ClientInputSystem.Suppressed = false;
        StopPokeKeyboard(); m_PokeItem = -1; m_PokeHeld = Key.None; }

    public void SetConsole(bool open)
    {
        ConsoleOpen = open;
        m_Console.style.display = open ? DisplayStyle.Flex : DisplayStyle.None;
        SyncInputBlock();
        if (open) { m_Input.value = ""; m_Input.schedule.Execute(() => m_Input.Focus()); m_LogCount = -1; }
    }

    void OnKey(KeyDownEvent e)
    {
        if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)
        {
            var line = m_Input.value?.Trim();
            if (!string.IsNullOrEmpty(line)) { m_History.Add(line); m_Hist = -1; ViceConsole.Run(line); }
            m_Input.value = "";
            e.StopPropagation();
        }
        else if (e.keyCode == KeyCode.UpArrow || e.keyCode == KeyCode.DownArrow)
        {
            if (m_History.Count == 0) return;
            if (m_Hist < 0) m_Hist = m_History.Count;
            m_Hist = math.clamp(m_Hist + (e.keyCode == KeyCode.UpArrow ? -1 : 1), 0, m_History.Count - 1);
            m_Input.value = m_History[m_Hist];
            e.StopPropagation();
        }
        else if (e.keyCode == KeyCode.BackQuote) e.StopPropagation();
    }

    void Update()
    {
        ShopPokeKeys();                                                        // net check only: presses the shop keys (#22)
        var kb = Keyboard.current;
        if (kb != null && (kb.backquoteKey.wasPressedThisFrame || kb.f1Key.wasPressedThisFrame)) SetConsole(!ConsoleOpen);
        ShopKeys(kb);                                                          // F at a gun shop (#22)
        PauseKeys(kb);                                                         // Esc: console first, then the pause panel
        if (ConsoleOpen && m_LogCount != ViceConsole.Log.Count) RefreshLog();
        UpdateMapInput(kb);
        UpdateHud();
    }

    void RefreshLog()
    {
        var log = ViceConsole.Log;
        if (m_LogCount < 0 || m_LogCount > log.Count) { m_Log.Clear(); m_LogCount = math.max(0, log.Count - 200); }
        for (; m_LogCount < log.Count; m_LogCount++)
        {
            var l = new Label(log[m_LogCount]) { enableRichText = false };
            l.AddToClassList("vice-console__line");
            m_Log.Add(l);
        }
        while (m_Log.contentContainer.childCount > 200) m_Log.contentContainer.RemoveAt(0);
        m_Log.schedule.Execute(() => m_Log.scrollOffset = new Vector2(0, float.MaxValue));
    }

    void UpdateHud()
    {
        if (m_Hud == null) return;
        bool have = ViceCamera.HasTarget || ReplayViewerSystem.HasFocus;
        float3 p = ViceCamera.HasTarget ? ViceCamera.Target : ReplayViewerSystem.Focus;
        string gun = ClientInputSystem.Weapon switch { GunSlot.Pistol => "PISTOL", GunSlot.Rifle => "RIFLE", GunSlot.Launcher => "LAUNCHER", _ => "FISTS" };
        m_Speed.Set(ViceCamera.InCar ? "SPEED" : "ON FOOT", ViceCamera.InCar ? $"{math.abs(ViceCamera.Speed) * 3.6f:0} km/h" : gun + Ammo());
        bool cross = have && !ViceCamera.InCar && ClientInputSystem.Weapon != GunSlot.Fists && ViceCamera.View != ViewMode.Top;
        m_Cross.style.display = cross ? DisplayStyle.Flex : DisplayStyle.None;
        float hp = Health();
        string hs = hp < 0 ? "-" : Mathf.CeilToInt(Mathf.Max(0f, hp)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        m_Health.Set("HEALTH", Knocked() ? hs + "  (down)" : hs);
        int stars = Stars();
        m_Wanted.Set(stars > 0 ? "WANTED" : "", stars > 0 ? new string('*', stars) + new string('-', 5 - math.min(5, stars)) : "");
        m_Wanted.View.style.display = stars > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        GameLoopView(have, p);
    }

    /// Money, mission objective, banners and the radar (GameLoop.cs).
    void GameLoopView(bool have, float3 p)
    {
        var w = ViceCamera.ClientWorld();
        bool me = GameLoopHud.Local(w, out var cash, out var ms, out var fate, out bool dead);
        m_Money.Set("", me ? "$" + cash.Value.ToString("D8", System.Globalization.CultureInfo.InvariantCulture) : "");
        m_Money.View.style.display = me ? DisplayStyle.Flex : DisplayStyle.None;
        string pkg = me ? GameLoopHud.PackageLine(w) : null;   // "Package 3/20" once the first is found (Packages.cs)
        m_Packages.Set("", pkg ?? "");
        m_Packages.View.style.display = pkg != null ? DisplayStyle.Flex : DisplayStyle.None;
        var data = GameLoopData.Get;
        FeedMap(have, p, me, ms, data);
        if (me && ms.Id != 0 && ms.Id <= data.missions.Length && ms.Step < data.missions[ms.Id - 1].steps.Length)
        {
            m_Objective.Set(data.missions[ms.Id - 1].title.ToUpperInvariant(), data.missions[ms.Id - 1].steps[ms.Step].text);
            m_Objective.View.style.display = DisplayStyle.Flex;
        }
        else m_Objective.View.style.display = DisplayStyle.None;
        // banners: the mission result once per change; wasted / busted while they last
        if (me && (!m_SeqKnown || ms.Seq != m_MissionSeq))
        {
            if (m_SeqKnown && ms.Result != 0) { m_Banner.text = ms.Result == 1 ? $"MISSION PASSED!\n${ms.Reward}" : "MISSION FAILED!"; m_BannerUntil = Time.time + 4f; }
            m_MissionSeq = ms.Seq; m_SeqKnown = true;
        }
        if (me)   // spray garage result once per change (Spray.cs, #23): "RESPRAYED", "Need $100", seen
        {
            var sp = GameLoopHud.LocalSpray(w.EntityManager);
            if (m_SprayKnown && sp.Seq != m_SpraySeq && SprayRules.Banner(sp.Result, GameLoopData.Get.sprayCost) is string sb) { m_Banner.text = sb; m_BannerUntil = Time.time + 3f; }
            m_SpraySeq = sp.Seq; m_SprayKnown = true;
        }
        string fateText = me && dead ? "WASTED" : me && fate.Kind == 2 ? "BUSTED" : null;
        if (fateText != null) { m_Banner.text = fateText; m_BannerUntil = Time.time + 0.5f; }
        m_Banner.style.color = fateText != null ? new Color(0.85f, 0.1f, 0.1f) : new Color(1f, 0.85f, 0.3f);
        m_Banner.style.display = Time.time < m_BannerUntil ? DisplayStyle.Flex : DisplayStyle.None;

        // radar
        m_Radar.Show = have;
        if (!have) { m_Radar.MarkDirtyRepaint(); return; }
        m_Radar.Center = p; m_Radar.Heading = ViceCamera.AimYaw; m_Radar.Range = ViceCamera.InCar ? 220f : 140f;
        m_Radar.Blips.Clear(); m_Radar.Route.Clear();
        if (w != null)
        {
            var em = w.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PedWalker>(), ComponentType.ReadOnly<Unity.Transforms.LocalTransform>()))
            {
                using var pw = q.ToComponentDataArray<PedWalker>(Unity.Collections.Allocator.Temp);
                using var px = q.ToComponentDataArray<Unity.Transforms.LocalTransform>(Unity.Collections.Allocator.Temp);
                for (int i = 0; i < pw.Length; i++)
                    if (pw[i].Look == ViceLife.LifeKinds.LookCop) m_Radar.Blips.Add((px[i].Position, new Color(0.3f, 0.5f, 1f), 3f, false));
                    else if (pw[i].Look == ViceLife.LifeKinds.LookGang) m_Radar.Blips.Add((px[i].Position, new Color(0.9f, 0.25f, 0.25f), 2.5f, false));
            }
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ViceCar>(), ComponentType.ReadOnly<Unity.Transforms.LocalTransform>()))
            {
                using var cars = q.ToComponentDataArray<ViceCar>(Unity.Collections.Allocator.Temp);
                using var cx = q.ToComponentDataArray<Unity.Transforms.LocalTransform>(Unity.Collections.Allocator.Temp);
                bool flash = ((int)(Time.time * 4f) & 1) == 0;
                for (int i = 0; i < cars.Length; i++)
                    if (cars[i].Color == GameLoopRules.PoliceColor) m_Radar.Blips.Add((cx[i].Position, flash ? new Color(1f, 0.2f, 0.2f) : new Color(0.3f, 0.5f, 1f), 4.5f, false));
            }
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CashPickup>(), ComponentType.ReadOnly<Unity.Transforms.LocalTransform>()))
            {
                using var cx = q.ToComponentDataArray<Unity.Transforms.LocalTransform>(Unity.Collections.Allocator.Temp);
                foreach (var x in cx) m_Radar.Blips.Add((x.Position, new Color(0.3f, 0.9f, 0.35f), 2.5f, false));
            }
        }
        if (me && ms.Id == 0) foreach (var m in data.missions) m_Radar.Blips.Add((m.start.P, new Color(1f, 0.85f, 0.1f), 5f, true));
        if (me && GameLoopHud.Goal(ms, out var goal))
        {
            var route = new Unity.Collections.FixedList128Bytes<float3>();
            ViceLife.Town.Plan(p, goal, ViceLife.Town.N, ref route);
            for (int i = 0; i < route.Length; i++) m_Radar.Route.Add(route[i]);
            m_Radar.Blips.Add((goal, ms.Id != 0 ? new Color(1f, 0.85f, 0.1f) : new Color(0.85f, 0.3f, 0.85f), 5f, true));
        }
        m_Radar.MarkDirtyRepaint();
    }

    /// The equipped magazine and reserve of the local player: "  9/12  36", or "  RELOAD" (AmmoRules.GunLine, #16).
    static string Ammo()
    {
        var w = ViceCamera.ClientWorld();
        if (w == null || ClientInputSystem.Weapon == GunSlot.Fists || ClientInputSystem.Weapon >= GunSlot.Count) return "";
        using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<Gun>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var a = q.ToComponentDataArray<Gun>(Unity.Collections.Allocator.Temp);
        if (a.Length == 0) return "";
        return AmmoRules.GunLine(ClientInputSystem.Weapon, a[0]);
    }

    static float Health()
    {
        var w = ViceCamera.ClientWorld();
        if (w == null) return -1f;
        var em = w.EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<MeleeBody>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var a = q.ToComponentDataArray<MeleeBody>(Unity.Collections.Allocator.Temp);
        return a.Length > 0 ? a[0].Health : -1f;
    }

    /// Police stars (Life heat) of the local player.
    static int Stars()
    {
        var w = ViceCamera.ClientWorld();
        if (w == null) return 0;
        using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Wanted>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var a = q.ToComponentDataArray<Wanted>(Unity.Collections.Allocator.Temp);
        return a.Length > 0 ? a[0].Stars : 0;
    }

    static bool Knocked()
    {
        var w = ViceCamera.ClientWorld();
        if (w == null) return false;
        var em = w.EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<ThirdPersonCharacterControl>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var a = q.ToComponentDataArray<ThirdPersonCharacterControl>(Unity.Collections.Allocator.Temp);
        return a.Length > 0 && a[0].Knocked != 0;
    }
}
