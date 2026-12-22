using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// ViceUI: the full-screen map (ViceMap). M / pad View (Select) toggles it, Esc / pad B closes it. While it is open the
/// game input is blocked (ClientInputSystem.Suppressed) and the cursor is free: drag pans, the wheel zooms, a click sets
/// or clears the waypoint; on the pad the left stick pans, the triggers zoom and A clicks the centre cross.
public partial class ViceUI
{
    bool m_ConsoleWas;

    void SetMap(bool open)
    {
        MapOpen = open;
        m_Map.style.display = open ? DisplayStyle.Flex : DisplayStyle.None;
        if (open && ViceCamera.HasTarget) m_Map.Recenter(ViceCamera.Target);
        SyncInputBlock();
    }

    /// Game input and the cursor: blocked / free while the console, the map or the pause panel is open.
    void SyncInputBlock()
    {
        bool block = ConsoleOpen || MapOpen || PauseOpen || ShopOpen;
        ClientInputSystem.Suppressed = block;
        UnityEngine.Cursor.lockState = block ? CursorLockMode.None : CursorLockMode.Locked;
        UnityEngine.Cursor.visible = block;
    }

    void UpdateMapInput(Keyboard kb)
    {
        bool consoleWas = m_ConsoleWas; m_ConsoleWas = ConsoleOpen;
        if (ConsoleOpen || consoleWas || ShopOpen) return;   // the shop list (#22) and the console's text field owns the keyboard (and its closing Esc)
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
        if (g != null && g.buttonSouth.wasPressedThisFrame) m_Map.Click(mid);
    }

    void FeedMap(bool have, float3 p, bool me, MissionState ms, GameLoopData data)
    {
        if (!MapOpen) return;
        m_Map.HavePlayer = have; m_Map.Player = p; m_Map.Heading = ViceCamera.AimYaw;
        m_Map.Pins.Clear(); m_Map.Route.Clear();
        ViceMap.AddPlaces(m_Map.Pins, data);
        if (me && ms.Id == 0) foreach (var m in data.missions) m_Map.Pins.Add((m.start.P, ViceMap.Mission, 8f));
        if (have && me && GameLoopHud.Goal(ms, out var goal))
        {
            var route = new Unity.Collections.FixedList128Bytes<float3>();
            ViceLife.Town.Plan(p, goal, ViceLife.Town.N, ref route);
            for (int i = 0; i < route.Length; i++) m_Map.Route.Add(route[i]);
            if (ms.Id != 0) m_Map.Pins.Add((goal, ViceMap.Mission, 8f));
        }
        m_Map.MarkDirtyRepaint();
    }
}
