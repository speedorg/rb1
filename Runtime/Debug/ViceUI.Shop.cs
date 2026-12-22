using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;
using Unity.Scripting.LifecycleManagement;

/// Gun shop list (#22, UI Toolkit): at a shop marker on foot, F / pad Y opens it (a hint shows while in range). W/S, arrows or
/// the d-pad choose, Enter / Space / pad A buys (one ShopBuyRpc through ShopClientSystem.Buy), a mouse click on a row buys
/// it; Esc, F, pad B or pad Y closes. The server's answer ("Bought Rifle ammo", "Not enough cash") shows under the list.
/// Local input is blocked while it is open (ApplyInputBlock), like the pause panel.
public partial class ViceUI
{
    [AutoStaticsCleanup]
    public static bool ShopOpen;
    /// Shop list opens (F / pad Y) and buy requests sent from the list (Enter / pad A / click); the net check reads them.
    [AutoStaticsCleanup]
    public static int ShopOpens, ShopBuys;
    /// The net check's key script trace ("F F(open) Down Enter ..."), and its result ("" running / none, "ok", the failure).
    [AutoStaticsCleanup]
    public static string ShopPokeTrace = "", ShopPokeResult = "";
    VisualElement m_Shop;
    Label m_ShopCash, m_ShopMsg, m_ShopHint;
    readonly List<Button> m_ShopRows = new();
    int m_ShopSel;

    static readonly Color k_Row = new(0.16f, 0.18f, 0.22f, 0.95f), k_RowSel = new(0.85f, 0.62f, 0.15f, 1f);

    void BuildShop(VisualElement parent)
    {
        m_Shop = new VisualElement();
        m_Shop.AddToClassList("vice-shop");
        m_Shop.style.position = Position.Absolute; m_Shop.style.left = 0; m_Shop.style.right = 0; m_Shop.style.top = 0; m_Shop.style.bottom = 0;
        m_Shop.style.alignItems = Align.Center; m_Shop.style.justifyContent = Justify.Center;
        var card = new VisualElement();
        card.style.width = 520; card.style.backgroundColor = new Color(0.05f, 0.06f, 0.08f, 0.92f);
        card.style.paddingLeft = 18; card.style.paddingRight = 18; card.style.paddingTop = 14; card.style.paddingBottom = 14;
        m_Shop.Add(card);
        var title = new Label("GUN SHOP");
        title.style.fontSize = 34; title.style.unityFontStyleAndWeight = FontStyle.Bold; title.style.color = new Color(1f, 0.85f, 0.3f);
        card.Add(title);
        m_ShopCash = new Label();
        m_ShopCash.style.fontSize = 20; m_ShopCash.style.color = new Color(0.4f, 0.95f, 0.45f); m_ShopCash.style.marginBottom = 8;
        card.Add(m_ShopCash);
        m_ShopRows.Clear();
        var items = GameLoopData.Get.shopItems;
        for (int i = 0; i < items.Length; i++)
        {
            int at = i;
            var b = new Button(() => { m_ShopSel = at; ShopBuy(); }) { text = ShopRules.Line(items[i]), focusable = false };
            b.AddToClassList("vice-shop__row");
            b.style.fontSize = 20; b.style.height = 38; b.style.unityTextAlign = TextAnchor.MiddleLeft; b.style.color = Color.white;
            b.RegisterCallback<PointerEnterEvent>(_ => { m_ShopSel = at; PaintShopRows(); });
            m_ShopRows.Add(b);
            card.Add(b);
        }
        m_ShopMsg = new Label();
        m_ShopMsg.style.fontSize = 20; m_ShopMsg.style.marginTop = 8; m_ShopMsg.style.minHeight = 26;
        card.Add(m_ShopMsg);
        var keys = new Label("W/S choose   Enter buy   Esc close   (pad: A buy, B close)");
        keys.style.fontSize = 14; keys.style.color = new Color(0.7f, 0.72f, 0.76f);
        card.Add(keys);
        parent.Add(m_Shop);
        m_Shop.style.display = DisplayStyle.None;

        m_ShopHint = new Label("F  Gun Shop") { pickingMode = PickingMode.Ignore };
        m_ShopHint.style.position = Position.Absolute; m_ShopHint.style.left = 0; m_ShopHint.style.right = 0; m_ShopHint.style.top = Length.Percent(62);
        m_ShopHint.style.unityTextAlign = TextAnchor.MiddleCenter; m_ShopHint.style.fontSize = 24; m_ShopHint.style.color = new Color(0.4f, 0.95f, 0.45f);
        m_ShopHint.style.display = DisplayStyle.None;
        parent.Add(m_ShopHint);
        ShopOpen = false;
    }

    static ShopClientSystem ShopSystem()
    {
        var w = ViceCamera.ClientWorld();
        return w != null && w.IsCreated ? w.GetExistingSystemManaged<ShopClientSystem>() : null;
    }

    public void SetShop(bool open)
    {
        if (m_Shop == null) return;
        var sys = ShopSystem();
        if (open && (sys == null || !sys.PressOpen())) open = false;
        if (!open) sys?.Close();
        ShopOpen = open;
        m_Shop.style.display = open ? DisplayStyle.Flex : DisplayStyle.None;
        if (open) { ShopOpens++; m_ShopSel = Mathf.Clamp(m_ShopSel, 0, Mathf.Max(0, m_ShopRows.Count - 1)); PaintShopRows(); }
        ApplyInputBlock();
    }

    void ShopBuy()
    {
        var sys = ShopSystem();
        if (sys == null || m_ShopSel < 0 || m_ShopSel >= m_ShopRows.Count) return;
        if (sys.Buy(m_ShopSel)) ShopBuys++; else SetShop(false);
    }

    void PaintShopRows()
    {
        for (int i = 0; i < m_ShopRows.Count; i++) m_ShopRows[i].style.backgroundColor = i == m_ShopSel ? k_RowSel : k_Row;
    }

    /// F / pad Y at a shop opens it; while open: choose, buy, close (Esc goes through Escape()).
    void ShopKeys(Keyboard kb)
    {
        if (m_Shop == null) return;
        var pad = Gamepad.current;
        var sys = ShopSystem();
        bool f = (kb != null && kb.fKey.wasPressedThisFrame) || (pad != null && pad.buttonNorth.wasPressedThisFrame);
        if (f) m_ShopFSeen++;
        if (!ShopOpen)
        {
            bool can = sys != null && sys.Near && !ConsoleOpen && !PauseOpen && !MapOpen;
            m_ShopHint.style.display = can ? DisplayStyle.Flex : DisplayStyle.None;
            if (can && f) SetShop(true);
            return;
        }
        m_ShopHint.style.display = DisplayStyle.None;
        if (sys == null || !sys.Open || f || (pad != null && pad.buttonEast.wasPressedThisFrame)) { SetShop(false); return; }
        int step = 0;
        if (kb != null && (kb.wKey.wasPressedThisFrame || kb.upArrowKey.wasPressedThisFrame)) step = -1;
        if (kb != null && (kb.sKey.wasPressedThisFrame || kb.downArrowKey.wasPressedThisFrame)) step = 1;
        if (pad != null && pad.dpad.up.wasPressedThisFrame) step = -1;
        if (pad != null && pad.dpad.down.wasPressedThisFrame) step = 1;
        if (step != 0 && m_ShopRows.Count > 0) { m_ShopSel = (m_ShopSel + step + m_ShopRows.Count) % m_ShopRows.Count; PaintShopRows(); }
        if ((kb != null && (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame || kb.spaceKey.wasPressedThisFrame))
            || (pad != null && pad.buttonSouth.wasPressedThisFrame)) ShopBuy();
        GameLoopHud.Local(ViceCamera.ClientWorld(), out var cash, out _, out _, out _);
        m_ShopCash.text = "$" + cash.Value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        m_ShopMsg.text = sys.Message;
        m_ShopMsg.style.color = sys.MessageOk ? new Color(0.4f, 0.95f, 0.45f) : new Color(1f, 0.35f, 0.3f);
    }

    // ---- net check (GunScenario gun_shop): a ShopPokeRpc makes this client's UI press the keys a player would, on a virtual
    // keyboard through the Input System: F opens the list, Down until the item is chosen, Enter buys, Esc closes. Each key is
    // down for one frame (ShopKeys sees wasPressedThisFrame) and up the next. Runs at the start of Update, before ShopKeys.
    Keyboard m_PokeKb;
    Key m_PokeHeld = Key.None;
    InputSettings.BackgroundBehavior m_PokeBg;
    InputSettings.EditorInputBehaviorInPlayMode m_PokeEd;
    int m_PokeItem = -1, m_PokeStage, m_PokeTries, m_PokeReplies, m_ShopFSeen;

    void ShopPokeKeys()
    {
        var sys = ShopSystem();
        if (m_PokeItem < 0)
        {
            if (sys == null || sys.PokeItem < 0) return;
            m_PokeItem = sys.PokeItem; sys.PokeItem = -1;
            m_PokeStage = 0; m_PokeTries = 0; m_PokeReplies = sys.Replies;
            ShopPokeTrace = ""; ShopPokeResult = "";
            // a batch / unfocused Editor disables keyboards in the background: for the check only, input ignores focus
            var set = InputSystem.settings;
            m_PokeBg = set.backgroundBehavior; m_PokeEd = set.editorInputBehaviorInPlayMode;
            set.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            set.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
            m_PokeKb ??= InputSystem.AddDevice<Keyboard>("ViceShopCheckKeyboard");
            if (!m_PokeKb.enabled) InputSystem.EnableDevice(m_PokeKb);
            m_PokeKb.MakeCurrent();
        }
        if (m_PokeHeld != Key.None)   // last frame's key went down this frame: let it up
        {
            InputSystem.QueueStateEvent(m_PokeKb, new KeyboardState());
            m_PokeHeld = Key.None;
            return;
        }
        if (++m_PokeTries > 600) { EndPoke($"stuck at stage {m_PokeStage}"); return; }
        switch (m_PokeStage)
        {
            case 0:   // F until the list is open
                if (ShopOpen) { m_PokeStage = 1; ShopPokeTrace += "(open)"; goto case 1; }
                if (m_PokeTries > 20)
                {
                    EndPoke($"F did not open the shop: F seen {m_ShopFSeen}, near {sys?.Near}, world {sys?.World.Name}, keyboard {Keyboard.current?.name}"
                        + $" enabled {m_PokeKb.enabled}, console {ConsoleOpen} pause {PauseOpen} map {MapOpen}");
                    return;
                }
                PokeKey(Key.F);
                return;
            case 1:   // Down until the item is chosen
                if (!ShopOpen) { EndPoke("the shop closed while choosing"); return; }
                if (m_ShopSel == m_PokeItem) { m_PokeStage = 2; goto case 2; }
                PokeKey(Key.DownArrow);
                return;
            case 2:   // Enter buys
                PokeKey(Key.Enter); m_PokeStage = 3;
                return;
            case 3:   // the server's answer shows under the list, then Esc
                if (sys == null || sys.Replies == m_PokeReplies) return;
                ShopPokeTrace += $"[{sys.Message}]";
                PokeKey(Key.Escape); m_PokeStage = 4;
                return;
            default:
                EndPoke(ShopOpen ? "Esc did not close the shop" : "ok");
                return;
        }
    }

    void PokeKey(Key k)
    {
        InputSystem.QueueStateEvent(m_PokeKb, new KeyboardState(k));
        m_PokeHeld = k;
        ShopPokeTrace += " " + k;
    }

    void EndPoke(string result)
    {
        ShopPokeResult = result;
        Debug.Log($"[Vice] SHOP keys:{ShopPokeTrace} -> {result}");
        m_PokeItem = -1;
        StopPokeKeyboard();
    }

    void StopPokeKeyboard()
    {
        if (m_PokeKb == null) return;
        InputSystem.RemoveDevice(m_PokeKb); m_PokeKb = null;
        InputSystem.settings.backgroundBehavior = m_PokeBg;
        InputSystem.settings.editorInputBehaviorInPlayMode = m_PokeEd;
    }
}
