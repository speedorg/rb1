using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// ViceUI: the pause map (Map S2). A MapView in pause mode over the same atlas, blips and GPS line as the radar, north up.
/// M / pad View toggles it, Esc / pad B closes it; while open the game input is blocked and the cursor is free. Drag pans,
/// the wheel zooms about the cursor, a click sets the waypoint on the nearest road lane (MapWaypoint: a click on it clears
/// it, a click elsewhere moves it); on the pad the left stick pans, the triggers zoom and A clicks the centre cross.
/// Legend + index on the right: one row per category on the map with its count; clicking a row routes the GPS to the
/// nearest of that category; Tab / Shift+Tab or pad D-pad up/down select a row, Enter or pad Y routes to it. The waypoint lives on this ViceUI (one per HUD), never in a static.
public partial class ViceUI
{
    MapView m_Map;
    VisualElement m_MapRoot, m_Legend;
    Label m_MapInfo;
    readonly MapWaypoint m_Waypoint = new();
    bool m_ConsoleWas, m_MapDown, m_MapDragged;
    Vector2 m_MapDownAt, m_MapLast;
    readonly Dictionary<MapCat, (int n, Label row)> m_LegendRows = new();
    int m_LegendSel = -1;   // index into LegendOrder, -1 = none
    int m_LegendSelDrawn = -2, m_InfoLen = -2;
    bool m_LegendDrawn;
    readonly bool[] m_LegendVis = new bool[LegendOrder.Length];
    public MapView PauseMap => m_Map;
    public MapWaypoint Waypoint => m_Waypoint;

    public static readonly (MapCat cat, string name)[] LegendOrder =
    {
        (MapCat.Waypoint, "Waypoint"), (MapCat.Mission, "Missions"), (MapCat.Player, "Players"), (MapCat.Hospital, "Hospitals"),
        (MapCat.Police, "Police stations"), (MapCat.Shop, "Gun shops"), (MapCat.Spray, "Spray garages"),
    };

    /// Console `waypoint x z` / `waypoint off`: every local HUD's own waypoint.
    public static void WaypointAll(float3? p)
    {
        foreach (var ui in Object.FindObjectsByType<ViceUI>(FindObjectsSortMode.None))
            if (p.HasValue) ui.m_Waypoint.Set(p.Value); else ui.m_Waypoint.Clear();
    }

    void BuildMap(VisualElement parent)
    {
        m_MapRoot = new VisualElement { pickingMode = PickingMode.Ignore };
        m_MapRoot.style.position = Position.Absolute; m_MapRoot.style.left = 0; m_MapRoot.style.top = 0; m_MapRoot.style.right = 0; m_MapRoot.style.bottom = 0;
        m_MapRoot.style.backgroundColor = (Color)MapAtlas.Grass;
        m_MapRoot.style.display = DisplayStyle.None;
        m_Map = new MapView { Atlas = MapAtlas.Texture, AtlasMin = MapAtlas.Min, AtlasMax = MapAtlas.Max, IsPauseMap = true, Range = 500f, RouteWidth = 5f };
        m_Map.ViewSize = new Vector2(1920, 1080);
        m_Map.pickingMode = PickingMode.Position;
        m_Map.RegisterCallback<PointerDownEvent>(e => { if (e.button != 0) return; m_MapDown = true; m_MapDragged = false; m_MapDownAt = m_MapLast = e.localPosition; m_Map.CapturePointer(e.pointerId); });
        m_Map.RegisterCallback<PointerMoveEvent>(e =>
        {
            if (!m_MapDown) return;
            Vector2 at = e.localPosition;
            if (!m_MapDragged && (at - m_MapDownAt).sqrMagnitude > 36f) m_MapDragged = true;
            if (m_MapDragged) m_Map.Pan(at - m_MapLast);
            m_MapLast = at;
        });
        m_Map.RegisterCallback<PointerUpEvent>(e =>
        {
            if (!m_MapDown || e.button != 0) return;
            m_MapDown = false; m_Map.ReleasePointer(e.pointerId);
            if (!m_MapDragged) MapClick(e.localPosition);
        });
        m_Map.RegisterCallback<WheelEvent>(e => { m_Map.ZoomAt(e.localMousePosition, e.delta.y < 0 ? 1.25f : 0.8f); e.StopPropagation(); });
        m_MapRoot.Add(m_Map);

        m_Legend = new VisualElement { pickingMode = PickingMode.Position };
        m_Legend.style.position = Position.Absolute; m_Legend.style.right = 24; m_Legend.style.top = 80; m_Legend.style.width = 230;
        m_Legend.style.backgroundColor = new Color(0.04f, 0.05f, 0.07f, 0.82f);
        m_Legend.style.paddingLeft = 10; m_Legend.style.paddingRight = 10; m_Legend.style.paddingTop = 8; m_Legend.style.paddingBottom = 8;
        var title = new Label("LEGEND") { pickingMode = PickingMode.Ignore };
        title.style.color = new Color(1f, 0.85f, 0.3f); title.style.unityFontStyleAndWeight = FontStyle.Bold; title.style.marginBottom = 4;
        m_Legend.Add(title);
        foreach (var (cat, name) in LegendOrder)
        {
            var row = new Label(name);
            row.style.color = Color.white; row.style.fontSize = 15; row.style.paddingTop = 3; row.style.paddingBottom = 3;
            row.style.borderLeftWidth = 8; row.style.paddingLeft = 8;
            row.style.borderLeftColor = LegendColor(cat);
            var c = cat;
            row.RegisterCallback<ClickEvent>(e => { RouteToNearest(c); e.StopPropagation(); });
            m_Legend.Add(row);
            m_LegendRows[cat] = (0, row);
        }
        m_MapRoot.Add(m_Legend);

        m_MapInfo = new Label { pickingMode = PickingMode.Ignore };
        m_MapInfo.style.position = Position.Absolute; m_MapInfo.style.left = 24; m_MapInfo.style.bottom = 20;
        m_MapInfo.style.color = new Color(1f, 1f, 1f, 0.85f); m_MapInfo.style.fontSize = 15;
        m_MapRoot.Add(m_MapInfo);
        parent.Add(m_MapRoot);
    }

    static Color LegendColor(MapCat c) => c switch
    {
        MapCat.Waypoint => BlipWaypoint, MapCat.Mission => BlipMission, MapCat.Player => BlipPlayer, MapCat.Hospital => BlipHospital,
        MapCat.Police => BlipPolice, MapCat.Shop => BlipShop, MapCat.Spray => BlipSpray, _ => Color.gray,
    };

    public void SetMap(bool open)
    {
        if (m_MapRoot == null || (open && PauseOpen)) return;   // never under the pause card
        bool was = MapOpen;
        MapOpen = open;
        m_MapRoot.style.display = open ? DisplayStyle.Flex : DisplayStyle.None;
        if (open && !was && ViceCamera.HasTarget) { m_Map.Center = ViceCamera.Target.xz; m_Map.Range = 500f; }
        SyncInputBlock();
        if (open && !was) m_MapLogPending = true;
    }

    bool m_MapLogPending;

    /// A click on the pause map at a view point: the waypoint rules (MapWaypoint); 14 px around the waypoint clears it.
    public void MapClick(Vector2 local)
    {
        m_Map.Setup();
        var w = m_Map.ToWorld(local);
        float clear = 14f / math.max(m_Map.PixelsPerMetre, 1e-3f);
        m_Waypoint.Click(m_Router, ref TrafficGraph.Blob.Value, w, clear);
        if (m_Waypoint.Has) Debug.Log(Inv($"[Vice] MAP waypoint=({m_Waypoint.At.x:0},{m_Waypoint.At.z:0}) click=({w.x:0},{w.z:0}) snap={math.distance(w.xz, m_Waypoint.At.xz):0.0}m"));
        else Debug.Log(Inv($"[Vice] MAP waypoint cleared click=({w.x:0},{w.z:0})"));
    }

    static string Inv(System.FormattableString f) => System.FormattableString.Invariant(f);

    /// Legend row click: the waypoint goes to the nearest place of that category (from the player, else the map centre).
    public bool RouteToNearest(MapCat cat)
    {
        float2 from = ViceCamera.HasTarget ? ViceCamera.Target.xz : m_Map.Center;
        if (!NearestOf(m_Map.Blips, cat, from, out var p)) return false;
        m_Waypoint.Set(p);
        Debug.Log(Inv($"[Vice] MAP index {cat} -> waypoint=({p.x:0},{p.z:0})"));
        return true;
    }

    /// Nearest blip of a category (pure, tested).
    public static bool NearestOf(List<RadarBlip> blips, MapCat cat, float2 from, out float3 p)
    {
        p = default; float best = float.MaxValue;
        foreach (var b in blips)
        {
            if (b.Cat != cat) continue;
            float d = math.distance(b.P.xz, from);
            if (d < best) { best = d; p = b.P; }
        }
        return best < float.MaxValue;
    }

    void UpdateMapInput(Keyboard kb)
    {
        bool consoleWas = m_ConsoleWas; m_ConsoleWas = ConsoleOpen;
        if (!MapOwnsInput(ConsoleOpen, consoleWas, ShopOpen, PauseOpen)) return;
        var g = Gamepad.current;
        bool toggle = (kb != null && kb.mKey.wasPressedThisFrame) || (g != null && g.selectButton.wasPressedThisFrame);
        bool close = (kb != null && kb.escapeKey.wasPressedThisFrame) || (g != null && g.buttonEast.wasPressedThisFrame);
        if (toggle) SetMap(!MapOpen);
        else if (MapOpen && close) SetMap(false);
        if (!MapOpen) return;
        float dt = Time.unscaledDeltaTime;
        float2 pan = 0; float zoom = 0;
        if (kb != null)
        {
            if (kb.wKey.isPressed || kb.upArrowKey.isPressed) pan.y += 1;
            if (kb.sKey.isPressed || kb.downArrowKey.isPressed) pan.y -= 1;
            if (kb.dKey.isPressed || kb.rightArrowKey.isPressed) pan.x += 1;
            if (kb.aKey.isPressed || kb.leftArrowKey.isPressed) pan.x -= 1;
            if (kb.equalsKey.isPressed || kb.numpadPlusKey.isPressed) zoom += 1;
            if (kb.minusKey.isPressed || kb.numpadMinusKey.isPressed) zoom -= 1;
        }
        if (g != null)
        {
            var s = (float2)g.leftStick.ReadValue(); if (math.lengthsq(s) > 0.04f) pan = s;
            zoom += g.rightTrigger.ReadValue() - g.leftTrigger.ReadValue();
        }
        var mid = m_Map.ViewSize * 0.5f;
        if (math.lengthsq(pan) > 0) m_Map.Pan(new Vector2(-pan.x, pan.y) * 900f * dt);   // the view moves toward the stick
        if (math.abs(zoom) > 0.05f) m_Map.ZoomAt(mid, math.exp(zoom * 1.5f * dt));
        if (g != null && g.buttonSouth.wasPressedThisFrame) MapClick(mid);
        // legend rows without a mouse
        int dir = 0;
        if (kb != null && kb.tabKey.wasPressedThisFrame) dir = kb.shiftKey.isPressed ? -1 : 1;
        if (g != null && g.dpad.down.wasPressedThisFrame) dir = 1;
        if (g != null && g.dpad.up.wasPressedThisFrame) dir = -1;
        if (dir != 0) m_LegendSel = LegendStep(m_LegendSel, LegendVisible(), dir);
        bool go = (kb != null && (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)) || (g != null && g.buttonNorth.wasPressedThisFrame);
        if (go && m_LegendSel >= 0) RouteToNearest(LegendOrder[m_LegendSel].cat);
    }

    /// The map reads keys only when nothing above it does: the console's text field (and its closing Esc), the shop list
    /// (#22) and the pause card (the map would open hidden under it and eat its pad A / Enter / Esc) (pure, tested).
    public static bool MapOwnsInput(bool console, bool consoleWas, bool shop, bool pause) => !(console || consoleWas || shop || pause);

    bool[] LegendVisible()
    {
        var v = new bool[LegendOrder.Length];
        for (int i = 0; i < v.Length; i++) v[i] = m_LegendRows[LegendOrder[i].cat].row.style.display != DisplayStyle.None;
        return v;
    }

    /// Next selectable legend row from current in dir (+1 down, -1 up), wrapping, skipping hidden rows and the waypoint row
    /// (routing to the waypoint is a no-op); -1 when none is selectable (pure, tested).
    public static int LegendStep(int current, bool[] visible, int dir)
    {
        int n = visible.Length;
        int start = current < 0 ? (dir > 0 ? -1 : n) : current;
        for (int k = 1; k <= n; k++)
        {
            int i = ((start + dir * k) % n + n) % n;
            if (visible[i] && LegendOrder[i].cat != MapCat.Waypoint) return i;
        }
        return -1;
    }

    /// Fills the pause map while it is open: the radar's blips (no ECS short-range clutter: cops, gang, cash stay radar
    /// only), the GPS line, the player; then the legend counts.
    void FeedMap(bool have, float3 p, bool me, MissionState ms, GameLoopData data)
    {
        if (!MapOpen || m_Map == null) return;
        m_Map.ShowPlayer = have; m_Map.Player = p; m_Map.PlayerYaw = ViceCamera.AimYaw; m_Map.Rotation = 0f;
        m_Map.Blips.Clear(); m_Map.Route.Clear();
        if (m_Radar != null)
            foreach (var b in m_Radar.Blips)
                if (b.Cat != MapCat.Cop && b.Cat != MapCat.Gang && b.Cat != MapCat.Cash && b.Cat != MapCat.Other) m_Map.Blips.Add(b);
        m_Map.Route.AddRange(m_Gps.Points);
        m_Map.RouteColor = m_Radar != null ? m_Radar.RouteColor : BlipWaypoint;
        if (m_Waypoint.Has && !ContainsCat(m_Map.Blips, MapCat.Waypoint))
            m_Map.Blips.Add(new RadarBlip(m_Waypoint.At, BlipWaypoint, BlipIcon.Pin, 1.2f, 11) { Cat = MapCat.Waypoint });
        m_Map.Refresh();
        // legend and info text: rebuilt only on a change (no per-frame strings / inline styles)
        int shown = 0;
        for (int i = 0; i < LegendOrder.Length; i++)
        {
            var cat = LegendOrder[i].cat;
            int n = 0; foreach (var b in m_Map.Blips) if (b.Cat == cat) n++;
            m_LegendVis[i] = n > 0;
            if (n > 0) shown++;
            var (was, row) = m_LegendRows[cat];
            if (n == was && m_LegendDrawn) continue;
            m_LegendRows[cat] = (n, row);
            row.text = n > 1 ? $"{LegendOrder[i].name} ({n})" : LegendOrder[i].name;
            row.style.display = n > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }
        // the selected row hid (its category left the map): step to the next shown one
        if (m_LegendSel >= 0 && !m_LegendVis[m_LegendSel]) m_LegendSel = LegendStep(m_LegendSel, m_LegendVis, 1);
        if (m_LegendSel != m_LegendSelDrawn || !m_LegendDrawn)
        {
            for (int i = 0; i < LegendOrder.Length; i++)
                m_LegendRows[LegendOrder[i].cat].row.style.backgroundColor = i == m_LegendSel ? new Color(1f, 1f, 1f, 0.18f) : Color.clear;
            m_LegendSelDrawn = m_LegendSel;
        }
        m_LegendDrawn = true;
        int len = m_Waypoint.Has ? (int)math.round(m_Gps.Length) : -1;
        if (len != m_InfoLen || m_MapInfo.text.Length == 0)
        {
            m_InfoLen = len;
            m_MapInfo.text = (len >= 0 ? $"Waypoint {len} m    " : "") + "Click: waypoint   Drag / WASD: pan   Wheel / +-: zoom   Tab + Enter or legend click: GPS to nearest";
        }
        if (m_MapLogPending)
        {
            m_MapLogPending = false;
            Debug.Log(Inv($"[Vice] MAP open range={m_Map.Range:0} pins={m_Map.Blips.Count} legend={shown} route={m_Gps.Length:0}m"));
        }
    }

    static bool ContainsCat(List<RadarBlip> blips, MapCat c) { foreach (var b in blips) if (b.Cat == c) return true; return false; }
}
