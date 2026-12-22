using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using Unity.Scripting.LifecycleManagement;

/// Ability trace readers (ledger 11): "why did / didn't this start" from a log.
///   CLI:     unity command --project-path . script eval "return AbilityDebug.Dump(40);"
///   console: ability.trace [n]
///   overlay: F3 (or `ability.overlay`) shows the local player's mode / act and its last trace lines.
public static partial class AbilityDebug
{
    [AutoStaticsCleanup]
    public static bool Overlay;

    /// The last n entries of every player's ring in every server / client world, oldest first.
    public static string Dump(int n = 40)
    {
        var sb = new StringBuilder();
        foreach (var w in World.All)
        {
            if (!w.IsCreated || (!w.IsServer() && !w.IsClient())) continue;
            var em = w.EntityManager;
            using var q = em.CreateEntityQuery(ComponentType.ReadOnly<AbilityTrace>(), ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<ThirdPersonCharacterControl>());
            using var es = q.ToEntityArray(Allocator.Temp);
            foreach (var e in es)
            {
                var c = em.GetComponentData<ThirdPersonCharacterControl>(e);
                string air = em.HasComponent<RagdollAuthorityState>(e) ? $" air {AbilityDefs.Modes.Breath.Seconds - em.GetComponentData<RagdollAuthorityState>(e).AirUsed:0.0}s" : "";
                string hp = em.HasComponent<MeleeBody>(e) ? $" hp {em.GetComponentData<MeleeBody>(e).Health:0}" : "";
                sb.Append($"[{w.Name} {e.Index}:{e.Version}] mode {CharMode.Names[c.Mode % CharMode.Count]}/{c.ModeV} act {TraceKind.ActName(c.Act)} knocked {c.Knocked} seated {c.Seated}{air}{hp}\n");
                Lines(sb, em.GetBuffer<AbilityTrace>(e, true), n, "  ");
            }
        }
        return sb.Length == 0 ? "no traced characters (not playing?)" : sb.ToString();
    }

    public static void Lines(StringBuilder sb, DynamicBuffer<AbilityTrace> buf, int n, string indent)
    {
        var arr = buf.ToNativeArray(Allocator.Temp);
        arr.Sort(new BySeq());
        for (int i = Mathf.Max(0, arr.Length - n); i < arr.Length; i++)
        {
            var t = arr[i];
            sb.Append(indent).Append(t.Tick).Append(' ').Append(TraceKind.Names[t.Kind % TraceKind.Names.Length]).Append(' ').Append(TraceKind.IdName(t.Id));
            string why = TraceKind.WhyName(t.Kind, t.Why);
            if (why.Length > 0) sb.Append(t.Kind == TraceKind.Start ? " " : " by ").Append(why);
            sb.Append("  [mode ").Append(CharMode.Names[t.Mode % CharMode.Count]).Append(" act ").Append(TraceKind.ActName(t.Act)).Append("]\n");
        }
        arr.Dispose();
    }

    struct BySeq : System.Collections.Generic.IComparer<AbilityTrace> { public int Compare(AbilityTrace a, AbilityTrace b) => a.Seq.CompareTo(b.Seq); }

    /// The local player's state + last lines (client world), for the overlay.
    public static string Local(int n)
    {
        var w = ViceCamera.ClientWorld();
        if (w == null) return "";
        var em = w.EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<AbilityTrace>(), ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<GhostOwnerIsLocal>(), ComponentType.ReadOnly<ThirdPersonCharacterControl>());
        using var es = q.ToEntityArray(Allocator.Temp);
        if (es.Length == 0) return "";
        var c = em.GetComponentData<ThirdPersonCharacterControl>(es[0]);
        var sb = new StringBuilder();
        sb.Append($"mode {CharMode.Names[c.Mode % CharMode.Count]}/{c.ModeV}  act {TraceKind.ActName(c.Act)}  crouch {c.Crouched}  knocked {c.Knocked}  seated {c.Seated}\n");
        Lines(sb, em.GetBuffer<AbilityTrace>(es[0], true), n, "");
        return sb.ToString();
    }
}

public partial class ViceUI
{
    GUIStyle m_AbStyle;
    void OnGUI()
    {
        var k = Keyboard.current;
        if (Event.current.type == EventType.Layout && k != null && k.f3Key.wasPressedThisFrame) AbilityDebug.Overlay = !AbilityDebug.Overlay;
        if (!AbilityDebug.Overlay) return;
        m_AbStyle ??= new GUIStyle(GUI.skin.box) { alignment = TextAnchor.UpperLeft, fontSize = 12, wordWrap = false };
        GUI.Box(new Rect(10, 120, 560, 330), "ABILITY (F3)\n" + AbilityDebug.Local(20), m_AbStyle);
    }
}
