using System;
using System.Collections.Generic;
using System.IO;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;
using Unity.Scripting.LifecycleManagement;

/// The full-screen map (M / pad View, ViceUI): the radar's town drawing (ViceRadar.DrawTown) north up, pan (drag, WASD /
/// left stick) and zoom (wheel / triggers, about the cursor), pins (player, mission markers, hospitals, police stations,
/// shops and spray garages from gameloop.json), and the GPS waypoint: a click (or pad A at the centre cross) sets
/// GameLoopHud.Waypoint on the nearest street centre line, a second click clears it.
public partial class ViceMap : VisualElement
{
    public const float MinZoom = 0.25f, MaxZoom = 8f;        // px per m
    public float2 Center;                                    // world xz at the view centre
    public float Zoom = 1f;                                  // px per m
    public Vector2 ViewSize = new(1920, 1080);               // px, follows the layout
    public float3 Player; public float Heading; public bool HavePlayer;
    public readonly List<(float3 p, Color c, float size)> Pins = new();
    public readonly List<float3> Route = new();

    static readonly Color WaypointColor = new(0.85f, 0.3f, 0.85f, 1f);
    bool m_Down, m_Dragged; Vector2 m_DownAt, m_Last;

    public ViceMap()
    {
        pickingMode = PickingMode.Position;
        style.position = Position.Absolute; style.left = 0; style.top = 0; style.right = 0; style.bottom = 0;
        generateVisualContent += Draw;
        RegisterCallback<GeometryChangedEvent>(_ => { var r = contentRect; if (r.width > 4) ViewSize = r.size; });
        RegisterCallback<PointerDownEvent>(e => { if (e.button != 0) return; m_Down = true; m_Dragged = false; m_DownAt = m_Last = e.localPosition; this.CapturePointer(e.pointerId); });
        RegisterCallback<PointerMoveEvent>(e =>
        {
            if (!m_Down) return;
            Vector2 at = e.localPosition;
            if (!m_Dragged && (at - m_DownAt).sqrMagnitude > 36f) m_Dragged = true;
            if (m_Dragged) { Pan(at - m_Last); MarkDirtyRepaint(); }
            m_Last = at;
        });
        RegisterCallback<PointerUpEvent>(e =>
        {
            if (!m_Down || e.button != 0) return;
            m_Down = false; this.ReleasePointer(e.pointerId);
            if (!m_Dragged) Click(e.localPosition);
        });
        RegisterCallback<WheelEvent>(e => { ZoomAt(e.localMousePosition, e.delta.y < 0 ? 1.25f : 0.8f); e.StopPropagation(); });
    }

    // ---- screen <-> world (the radar's mapping: x right = +x, y down = -z) ----
    public Vector2 WorldToMap(float3 p) => ViceRadar.Map(p, ViewSize, Center, Zoom);
    public float3 MapToWorld(Vector2 s) =>
        new(Center.x + (s.x - ViewSize.x * 0.5f) / Zoom, 0, Center.y - (s.y - ViewSize.y * 0.5f) / Zoom);

    public void Recenter(float3 p) { Center = p.xz; Zoom = DefaultZoom; }
    public float DefaultZoom => math.clamp(ViewSize.y * 0.9f / (TownLayout.Blocks * TownLayout.Pitch), MinZoom, MaxZoom);

    /// Drag by px on screen: the world under the cursor follows it.
    public void Pan(Vector2 px) => Center -= new float2(px.x, -px.y) / Zoom;

    /// Zoom by factor about a screen point (that world point stays under it).
    public void ZoomAt(Vector2 at, float factor)
    {
        var under = MapToWorld(at);
        Zoom = math.clamp(Zoom * factor, MinZoom, MaxZoom);
        var now = MapToWorld(at);
        Center += under.xz - now.xz;
    }

    /// A click on the map: sets the waypoint on the nearest street, or clears the one that is set.
    public void Click(Vector2 at)
    {
        if (GameLoopHud.HasWaypoint) { GameLoopHud.HasWaypoint = false; return; }
        GameLoopHud.Waypoint = SnapToStreet(MapToWorld(at));
        GameLoopHud.HasWaypoint = true;
    }

    /// Nearest street centre line point (TownLayout lines 0..Blocks), clamped to the town.
    public static float3 SnapToStreet(float3 p)
    {
        float lo = TownLayout.Line(0), hi = TownLayout.Line(TownLayout.Blocks);
        float x = math.clamp(p.x, lo, hi), z = math.clamp(p.z, lo, hi);
        float lx = TownLayout.Line(math.clamp((int)math.round((x - lo) / TownLayout.Pitch), 0, TownLayout.Blocks));
        float lz = TownLayout.Line(math.clamp((int)math.round((z - lo) / TownLayout.Pitch), 0, TownLayout.Blocks));
        return math.abs(x - lx) <= math.abs(z - lz) ? new float3(lx, 0, z) : new float3(x, 0, lz);
    }

    // ---- pins from gameloop.json (shops / spray garages are optional arrays there) ----
    [Serializable] class PinFile { public GameLoopData.XZ[] shops = new GameLoopData.XZ[0], sprayGarages = new GameLoopData.XZ[0]; }
    [AutoStaticsCleanup]
    static PinFile s_Extra;
    public static readonly Color Mission = new(1f, 0.85f, 0.1f), Hospital = new(0.95f, 0.25f, 0.3f), Police = new(0.3f, 0.5f, 1f),
        Shop = new(0.3f, 0.9f, 0.4f), Spray = new(1f, 0.55f, 0.15f);

    /// The fixed pins: hospitals, police stations, shops, spray garages (gameloop.json).
    public static void AddPlaces(List<(float3, Color, float)> pins, GameLoopData d)
    {
        foreach (var h in d.hospitals) pins.Add((h.P, Hospital, 7f));
        foreach (var s in d.policeStations) pins.Add((s.P, Police, 7f));
        if (s_Extra == null)
        {
            try { s_Extra = JsonUtility.FromJson<PinFile>(File.ReadAllText(Path.Combine(Application.streamingAssetsPath, "gameloop.json"))) ?? new PinFile(); }
            catch (Exception) { s_Extra = new PinFile(); }
        }
        foreach (var s in s_Extra.shops ?? Array.Empty<GameLoopData.XZ>()) pins.Add((s.P, Shop, 6f));
        foreach (var s in s_Extra.sprayGarages ?? Array.Empty<GameLoopData.XZ>()) pins.Add((s.P, Spray, 6f));
    }

    void Draw(MeshGenerationContext mgc)
    {
        var r = contentRect; if (r.width < 4) return;
        ViewSize = r.size;
        var g = mgc.painter2D;
        ViceRadar.DrawTown(g, ViewSize, Center, Zoom, new Color(0.08f, 0.1f, 0.1f, 0.96f));
        if (Route.Count > 0 && HavePlayer)
        {
            g.strokeColor = WaypointColor; g.lineWidth = 4f; g.lineJoin = LineJoin.Round;
            g.BeginPath(); g.MoveTo(WorldToMap(Player));
            foreach (var p in Route) g.LineTo(WorldToMap(p));
            g.Stroke();
        }
        foreach (var (p, c, size) in Pins)
        {
            var at = WorldToMap(p);
            g.fillColor = Color.black; g.BeginPath(); g.Arc(at, size + 1.5f, Angle.Degrees(0f), Angle.Degrees(360f)); g.Fill();
            g.fillColor = c; g.BeginPath(); g.Arc(at, size, Angle.Degrees(0f), Angle.Degrees(360f)); g.Fill();
        }
        if (GameLoopHud.HasWaypoint)
        {
            var at = WorldToMap(GameLoopHud.Waypoint);
            g.fillColor = WaypointColor;
            g.BeginPath(); g.MoveTo(at); g.LineTo(at + new Vector2(-7, -16)); g.LineTo(at + new Vector2(7, -16)); g.ClosePath(); g.Fill();
            g.BeginPath(); g.Arc(at + new Vector2(0, -18), 7f, Angle.Degrees(0f), Angle.Degrees(360f)); g.Fill();
        }
        if (HavePlayer)
        {
            var c0 = WorldToMap(Player); float h = math.radians(Heading);
            Vector2 Dir(float a, float len) => c0 + new Vector2(math.sin(h + a), -math.cos(h + a)) * len;
            g.fillColor = Color.white;
            g.BeginPath(); g.MoveTo(Dir(0, 12)); g.LineTo(Dir(2.5f, 9)); g.LineTo(Dir(math.PI, 3)); g.LineTo(Dir(-2.5f, 9)); g.ClosePath(); g.Fill();
        }
        // the pad cursor: a cross at the view centre (pad A sets the waypoint there)
        var mid = ViewSize * 0.5f;
        g.strokeColor = new Color(1f, 1f, 1f, 0.6f); g.lineWidth = 1.5f;
        g.BeginPath(); g.MoveTo(mid + new Vector2(-10, 0)); g.LineTo(mid + new Vector2(10, 0)); g.Stroke();
        g.BeginPath(); g.MoveTo(mid + new Vector2(0, -10)); g.LineTo(mid + new Vector2(0, 10)); g.Stroke();
    }
}
