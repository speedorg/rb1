using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;

public enum BlipIcon : byte { Dot, Square, Vehicle, Star, Diamond, Pin, Ring, Glyph }

/// Legend category of a blip (the pause map's legend lists the ones present; clicking one routes to the nearest).
public enum MapCat : byte { Other, Mission, Waypoint, Hospital, Police, Shop, Spray, Player, Cop, Gang, Cash }

/// One radar marker (the ViceMapLab Blip cut to what S1 feeds): world position, icon, colour, size, priority (higher draws
/// on top), long range (sticks to the rim when out of view) or short range (vanishes), heading for vehicle icons, a glyph
/// letter for badges.
public struct RadarBlip
{
    public float3 P; public Color C; public BlipIcon Icon; public float Scale; public int Priority; public bool LongRange;
    public float Yaw; public string Glyph; public bool HeightArrows; public MapCat Cat;
    public RadarBlip(float3 p, Color c, BlipIcon icon, float scale = 1f, int priority = 5, bool longRange = false, string glyph = null)
    { P = p; C = c; Icon = icon; Scale = scale; Priority = priority; LongRange = longRange; Yaw = 0; Glyph = glyph; HeightArrows = false; Cat = MapCat.Other; }
}

/// The HUD radar (GTA heading-up minimap), ported from ViceMapLab's MapView. Assembly Vice.Map (no Entities / NetCode: hot
/// reloadable, pure EditMode tests). Draws the atlas texture as one rotated quad, then
/// Painter2D overlays: the GPS line (dark outline + colour), blips in priority order (long range ones clamped to the rim,
/// height arrows), the player arrow and a north badge. Glyph letters come from a small Label pool placed in Refresh (labels
/// must not change during repaint). All state is on the instance: one per HUD. Put it in a container with overflow hidden.
/// Pause map mode (IsPauseMap): north up, nothing clamps to the rim, no north badge, a centre cross for the pad, pan and
/// zoom about a point (Pan, ZoomAt). Cut from the lab: 3D map camera, fog, areas, cones, district names, per-blip flash and fade.
public class MapView : VisualElement
{
    public Texture2D Atlas;
    public float2 AtlasMin = -1000f, AtlasMax = 1000f;   // world xz the atlas covers (MapAtlas.Min / Max)
    public float2 Center;                // world xz at the focus point
    public float Range = 140f;           // m from the focus point to the nearer edge
    public float Rotation;               // deg: the world heading that points up (0 = north up)
    public Vector2 FocusOffset;          // focus offset from the rect centre in fractions of half size (+y = lower)
    public bool IsPauseMap;
    public float MinRange = 40f, MaxRange = 1100f;   // pause map zoom limits (m to the nearer edge)
    public Vector2 ViewSize = new(240, 240);         // px, follows the layout (tests set it without a panel)
    public float3 Player; public float PlayerYaw; public bool ShowPlayer = true;
    public float RouteWidth = 4f, RimInset = 9f;
    public Color RouteColor = new(0.86f, 0.42f, 0.95f);
    public readonly List<RadarBlip> Blips = new();
    public readonly List<float3> Route = new();

    readonly List<Label> m_Labels = new(); int m_LabelUsed;
    Rect m_R; float m_K; Vector2 m_Focus; float m_Cos, m_Sin;

    public MapView()
    {
        pickingMode = PickingMode.Ignore;
        style.position = Position.Absolute; style.left = 0; style.top = 0; style.right = 0; style.bottom = 0;
        generateVisualContent += Draw;
        RegisterCallback<GeometryChangedEvent>(_ => { var r = contentRect; if (r.width >= 4) ViewSize = r.size; });
    }

    /// Drag by px on screen: the world under the cursor follows it.
    public void Pan(Vector2 px)
    {
        Setup();
        if (m_K <= 0) return;
        var a = ToWorld(m_Focus); var b = ToWorld(m_Focus - px);
        Center += (b - a).xz;
    }

    /// Zoom by factor (> 1 = in) about a view point: that world point stays under it.
    public void ZoomAt(Vector2 at, float factor)
    {
        Setup();
        var under = ToWorld(at);
        Range = math.clamp(Range / math.max(factor, 1e-3f), MinRange, MaxRange);
        Setup();
        var now = ToWorld(at);
        Center += (under - now).xz;
    }

    public float PixelsPerMetre => m_K;

    // ---- transforms ---------------------------------------------------------------------------------------------------
    /// Uses size (layout) when given, else the content rect (tests set it without a panel).
    public void Setup(Vector2? size = null)
    {
        m_R = size.HasValue ? new Rect(Vector2.zero, size.Value) : contentRect.width >= 4 ? contentRect : new Rect(Vector2.zero, ViewSize);
        m_K = math.max(0f, math.min(m_R.width, m_R.height)) * 0.5f / math.max(Range, 1f);
        if (float.IsNaN(m_K)) m_K = 0f;
        m_Focus = m_R.center + new Vector2(FocusOffset.x * m_R.width * 0.5f, FocusOffset.y * m_R.height * 0.5f);
        float a = math.radians(Rotation); m_Cos = math.cos(a); m_Sin = math.sin(a);
    }

    public Vector2 ToLocal(float3 w) => ToLocal(w.xz);
    public Vector2 ToLocal(float2 xz)
    {
        float2 d = xz - Center;
        var r = new Vector2(d.x * m_Cos - d.y * m_Sin, d.x * m_Sin + d.y * m_Cos);
        return m_Focus + new Vector2(r.x, -r.y) * m_K;
    }

    public float3 ToWorld(Vector2 local)
    {
        if (m_K <= 0 || float.IsNaN(m_K) || float.IsInfinity(m_K)) return new float3(Center.x, 0, Center.y);
        Vector2 r = (local - m_Focus) / m_K; r.y = -r.y;
        float c = m_Cos, s = -m_Sin;
        return new float3(Center.x + r.x * c - r.y * s, 0, Center.y + r.x * s + r.y * c);
    }

    // ---- draw ---------------------------------------------------------------------------------------------------------
    void Draw(MeshGenerationContext mgc)
    {
        Setup();
        if (m_R.width < 4) return;
        DrawAtlas(mgc);
        var g = mgc.painter2D;
        DrawRoute(g);
        foreach (var b in Blips)
        {
            if (!Place(b, out var at, out bool clamped)) continue;
            float s = IconSize(b, clamped);
            DrawIcon(g, b, at, s, b.C, b.Yaw - Rotation);
            if (b.HeightArrows && !clamped && math.abs(b.P.y - Player.y) > 3f) Arrow(g, at + new Vector2(s + 4f, 0), b.P.y > Player.y, b.C);
        }
        if (ShowPlayer)
        {
            var at = ToLocal(Player); float a = math.radians(PlayerYaw - Rotation); const float s = 9f;
            Vector2 D(float o, float len) => at + new Vector2(math.sin(a + o), -math.cos(a + o)) * len;
            g.fillColor = new Color(0, 0, 0, 0.55f);
            g.BeginPath(); g.MoveTo(D(0, s * 1.35f)); g.LineTo(D(2.45f, s * 1.05f)); g.LineTo(D(math.PI, s * 0.35f)); g.LineTo(D(-2.45f, s * 1.05f)); g.ClosePath(); g.Fill();
            g.fillColor = Color.white;
            g.BeginPath(); g.MoveTo(D(0, s)); g.LineTo(D(2.5f, s * 0.8f)); g.LineTo(D(math.PI, s * 0.2f)); g.LineTo(D(-2.5f, s * 0.8f)); g.ClosePath(); g.Fill();
        }
        if (!IsPauseMap) Circle(g, NorthAt(), 8.5f, new Color(0.08f, 0.08f, 0.1f, 0.85f));
        else
        {
            var mid = m_R.center;   // the pad cursor: a cross at the view centre (pad A clicks there)
            g.strokeColor = new Color(1f, 1f, 1f, 0.6f); g.lineWidth = 1.5f;
            g.BeginPath(); g.MoveTo(mid + new Vector2(-10, 0)); g.LineTo(mid + new Vector2(10, 0)); g.Stroke();
            g.BeginPath(); g.MoveTo(mid + new Vector2(0, -10)); g.LineTo(mid + new Vector2(0, 10)); g.Stroke();
        }
    }

    float IconSize(in RadarBlip b, bool clamped) => 7f * b.Scale * (clamped ? 0.8f : 1f);

    Vector2 NorthAt()
    {
        var dir = new Vector2(math.sin(math.radians(-Rotation)), -math.cos(math.radians(-Rotation)));
        var inner = new Rect(m_R.x + 11, m_R.y + 11, m_R.width - 22, m_R.height - 22);
        return ClampToRect(m_Focus + dir * 4000f, inner);
    }

    /// Where a blip lands: false = not drawn (short range and outside). Long range blips clamp to the rim (radar only).
    public bool Place(in RadarBlip b, out Vector2 at, out bool clamped)
    {
        clamped = false;
        at = ToLocal(b.P);
        var inner = new Rect(m_R.x + RimInset, m_R.y + RimInset, m_R.width - 2 * RimInset, m_R.height - 2 * RimInset);
        if (inner.Contains(at)) return true;
        if (!b.LongRange || IsPauseMap) return IsPauseMap && m_R.Contains(at);
        at = ClampRay(m_Focus, at, inner); clamped = true; return true;   // along the bearing from the player
    }

    /// Once per frame after the feed: sorts the blips, places the text overlays (north "N", glyph letters) and asks for a repaint.
    public void Refresh()
    {
        Blips.Sort((a, b) => a.Priority.CompareTo(b.Priority));   // low priority first: the important ones draw on top
        Setup();
        m_LabelUsed = 0;
        if (m_R.width >= 4)
        {
            if (!IsPauseMap) Text("N", NorthAt(), 11, Color.white);
            foreach (var b in Blips)
            {
                if (b.Icon != BlipIcon.Glyph || !Place(b, out var at, out bool clamped)) continue;
                Text(b.Glyph ?? "?", at, IconSize(b, clamped) * 1.45f, new Color(0.06f, 0.06f, 0.08f, 1f));
            }
        }
        for (int i = m_LabelUsed; i < m_Labels.Count; i++) m_Labels[i].style.display = DisplayStyle.None;
        MarkDirtyRepaint();
    }

    void DrawAtlas(MeshGenerationContext mgc)
    {
        if (Atlas == null) return;
        float2 mn = AtlasMin, mx = AtlasMax;
        var nw = ToLocal(new float2(mn.x, mx.y)); var ne = ToLocal(mx);
        var se = ToLocal(new float2(mx.x, mn.y)); var sw = ToLocal(mn);
        var md = mgc.Allocate(4, 6, Atlas);
        Color32 tint = Color.white;
        var reg = md.uvRegion;   // the texture may sit in a dynamic atlas: map 0..1 into uvRegion
        Vector2 UV(float u, float v) => new(reg.x + u * reg.width, reg.y + v * reg.height);
        md.SetNextVertex(new Vertex { position = new Vector3(nw.x, nw.y, Vertex.nearZ), tint = tint, uv = UV(0, 1) });
        md.SetNextVertex(new Vertex { position = new Vector3(ne.x, ne.y, Vertex.nearZ), tint = tint, uv = UV(1, 1) });
        md.SetNextVertex(new Vertex { position = new Vector3(se.x, se.y, Vertex.nearZ), tint = tint, uv = UV(1, 0) });
        md.SetNextVertex(new Vertex { position = new Vector3(sw.x, sw.y, Vertex.nearZ), tint = tint, uv = UV(0, 0) });
        md.SetNextIndex(0); md.SetNextIndex(1); md.SetNextIndex(2);
        md.SetNextIndex(0); md.SetNextIndex(2); md.SetNextIndex(3);
    }

    void DrawRoute(Painter2D g)
    {
        if (Route.Count < 2) return;
        g.lineJoin = LineJoin.Round; g.lineCap = LineCap.Round;
        for (int pass = 0; pass < 2; pass++)
        {
            g.strokeColor = pass == 0 ? new Color(0, 0, 0, 0.6f) : RouteColor;
            g.lineWidth = RouteWidth + (pass == 0 ? 3f : 0f);
            g.BeginPath(); g.MoveTo(ToLocal(Route[0]));
            for (int i = 1; i < Route.Count; i++) g.LineTo(ToLocal(Route[i]));
            g.Stroke();
        }
    }

    /// The point where the ray from o (inside r) towards p leaves r; p itself when inside.
    static Vector2 ClampRay(Vector2 o, Vector2 p, Rect r)
    {
        var d = p - o; float k = 1f;
        if (d.x > 1e-3f) k = math.min(k, (r.xMax - o.x) / d.x); else if (d.x < -1e-3f) k = math.min(k, (r.xMin - o.x) / d.x);
        if (d.y > 1e-3f) k = math.min(k, (r.yMax - o.y) / d.y); else if (d.y < -1e-3f) k = math.min(k, (r.yMin - o.y) / d.y);
        return o + d * math.max(0f, k);
    }

    static Vector2 ClampToRect(Vector2 p, Rect r)
    {
        var c = r.center; var d = p - c;
        float sx = math.abs(d.x) > 1e-3f ? (r.width * 0.5f) / math.abs(d.x) : float.MaxValue;
        float sy = math.abs(d.y) > 1e-3f ? (r.height * 0.5f) / math.abs(d.y) : float.MaxValue;
        float k = math.min(1f, math.min(sx, sy));
        return c + d * k;
    }

    static void DrawIcon(Painter2D g, in RadarBlip b, Vector2 at, float s, Color c, float headingDeg)
    {
        var dark = new Color(0.05f, 0.05f, 0.07f, 0.85f * c.a);
        switch (b.Icon)
        {
            case BlipIcon.Dot:
                Circle(g, at, s * 0.75f + 1.5f, dark); Circle(g, at, s * 0.75f, c); break;
            case BlipIcon.Ring:
                Circle(g, at, s + 1.5f, dark); g.strokeColor = c; g.lineWidth = 2.5f; g.BeginPath(); g.Arc(at, s - 1f, 0f, 360f); g.Stroke(); break;
            case BlipIcon.Square:
                Poly(g, dark, at, s + 1.5f, 4, 45f); Poly(g, c, at, s, 4, 45f); break;
            case BlipIcon.Diamond:
                Poly(g, dark, at, s * 1.15f + 1.5f, 4, 0f); Poly(g, c, at, s * 1.15f, 4, 0f); break;
            case BlipIcon.Star:
                Star(g, dark, at, s * 1.3f + 2f); Star(g, c, at, s * 1.3f); break;
            case BlipIcon.Vehicle:
            {
                float a = math.radians(headingDeg);
                Vector2 D(float o, float len) => at + new Vector2(math.sin(a + o), -math.cos(a + o)) * len;
                g.fillColor = dark; g.BeginPath(); g.MoveTo(D(0, s * 1.35f)); g.LineTo(D(2.3f, s * 1.1f)); g.LineTo(D(-2.3f, s * 1.1f)); g.ClosePath(); g.Fill();
                g.fillColor = c; g.BeginPath(); g.MoveTo(D(0, s * 1.1f)); g.LineTo(D(2.35f, s * 0.85f)); g.LineTo(D(-2.35f, s * 0.85f)); g.ClosePath(); g.Fill();
                break;
            }
            case BlipIcon.Pin:
            {
                var head = at + new Vector2(0, -s * 1.5f);   // a circle head with its point on the spot
                g.fillColor = dark; g.BeginPath(); g.MoveTo(at + new Vector2(0, 1.5f)); g.LineTo(head + new Vector2(-s * 0.85f, s * 0.4f)); g.LineTo(head + new Vector2(s * 0.85f, s * 0.4f)); g.ClosePath(); g.Fill();
                Circle(g, head, s + 1.5f, dark);
                g.fillColor = c; g.BeginPath(); g.MoveTo(at); g.LineTo(head + new Vector2(-s * 0.7f, s * 0.4f)); g.LineTo(head + new Vector2(s * 0.7f, s * 0.4f)); g.ClosePath(); g.Fill();
                Circle(g, head, s, c); Circle(g, head, s * 0.38f, dark);
                break;
            }
            case BlipIcon.Glyph:
                Circle(g, at, s * 1.25f + 1.5f, dark); Circle(g, at, s * 1.25f, c); break;
        }
    }

    static void Circle(Painter2D g, Vector2 at, float r, Color c) { g.fillColor = c; g.BeginPath(); g.Arc(at, r, 0f, 360f); g.Fill(); }

    static void Poly(Painter2D g, Color c, Vector2 at, float r, int n, float rotDeg)
    {
        g.fillColor = c; g.BeginPath();
        for (int i = 0; i < n; i++) { float a = math.radians(rotDeg + i * 360f / n); var p = at + new Vector2(math.sin(a), -math.cos(a)) * r; if (i == 0) g.MoveTo(p); else g.LineTo(p); }
        g.ClosePath(); g.Fill();
    }

    static void Star(Painter2D g, Color c, Vector2 at, float r)
    {
        g.fillColor = c; g.BeginPath();
        for (int i = 0; i < 10; i++) { float a = math.radians(i * 36f); float rr = (i & 1) == 0 ? r : r * 0.45f; var p = at + new Vector2(math.sin(a), -math.cos(a)) * rr; if (i == 0) g.MoveTo(p); else g.LineTo(p); }
        g.ClosePath(); g.Fill();
    }

    static void Arrow(Painter2D g, Vector2 at, bool up, Color c)
    {
        float k = up ? -1f : 1f;
        g.fillColor = new Color(0, 0, 0, 0.8f * c.a);
        g.BeginPath(); g.MoveTo(at + new Vector2(0, k * 6.5f)); g.LineTo(at + new Vector2(5.5f, -k * 3.5f)); g.LineTo(at + new Vector2(-5.5f, -k * 3.5f)); g.ClosePath(); g.Fill();
        g.fillColor = c;
        g.BeginPath(); g.MoveTo(at + new Vector2(0, k * 4.5f)); g.LineTo(at + new Vector2(3.8f, -k * 2.5f)); g.LineTo(at + new Vector2(-3.8f, -k * 2.5f)); g.ClosePath(); g.Fill();
    }

    void Text(string s, Vector2 at, float size, Color c)
    {
        Label l;
        if (m_LabelUsed < m_Labels.Count) l = m_Labels[m_LabelUsed];
        else
        {
            l = new Label { pickingMode = PickingMode.Ignore };
            l.style.position = Position.Absolute; l.style.unityTextAlign = TextAnchor.MiddleCenter;
            l.style.paddingLeft = 0; l.style.paddingRight = 0; l.style.paddingTop = 0; l.style.paddingBottom = 0;
            l.style.marginLeft = 0; l.style.marginRight = 0; l.style.marginTop = 0; l.style.marginBottom = 0;
            l.style.width = 40; l.style.height = 24; l.style.unityFontStyleAndWeight = FontStyle.Bold;
            m_Labels.Add(l); Add(l);
        }
        m_LabelUsed++;
        l.text = s; l.style.display = DisplayStyle.Flex;
        l.style.left = at.x - 20f; l.style.top = at.y - 12f;
        l.style.fontSize = size; l.style.color = c;
    }
}
