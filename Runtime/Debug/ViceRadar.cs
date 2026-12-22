using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;

/// The HUD minimap (GTA radar, north up): the town's street grid (TownLayout), the player arrow, blips, and the GPS line
/// (Town.Plan street route to the goal). UI Toolkit vector drawing (Painter2D); the parent clips it.
public class ViceRadar : VisualElement
{
    public float3 Center;
    public float Range = 140f;          // m from the centre to the edge
    public float Heading;               // deg, 0 = +z (north)
    public bool Show;
    public readonly List<(float3 p, Color c, float size, bool edge)> Blips = new();
    public readonly List<float3> Route = new();

    static readonly Color Ground = new(0.1f, 0.13f, 0.12f, 0.9f), Road = new(0.42f, 0.44f, 0.47f, 1f), Gps = new(0.85f, 0.3f, 0.85f, 1f);

    public ViceRadar()
    {
        pickingMode = PickingMode.Ignore;
        style.position = Position.Absolute; style.left = 0; style.top = 0; style.right = 0; style.bottom = 0;
        generateVisualContent += Draw;
    }

    Vector2 Map(float3 p, Rect r, float k) => Map(p, r.size, Center.xz, k);

    /// World -> view px (north up, x right): the radar and the full-screen map (ViceMap) share it.
    public static Vector2 Map(float3 p, Vector2 size, float2 center, float k) => new(size.x * 0.5f + (p.x - center.x) * k, size.y * 0.5f - (p.z - center.y) * k);

    /// Ground and the street grid (centre lines every Pitch m; avenues, every third line, are wider) at k px per m.
    public static void DrawTown(Painter2D g, Vector2 size, float2 center, float k, Color ground)
    {
        g.fillColor = ground;
        g.BeginPath(); g.MoveTo(Vector2.zero); g.LineTo(new Vector2(size.x, 0)); g.LineTo(size); g.LineTo(new Vector2(0, size.y)); g.ClosePath(); g.Fill();
        g.strokeColor = Road; g.lineCap = LineCap.Butt;
        float lo = TownLayout.Origin, hi = TownLayout.Origin + TownLayout.Blocks * TownLayout.Pitch;
        for (int i = 0; i <= TownLayout.Blocks; i++)
        {
            float c = TownLayout.Origin + i * TownLayout.Pitch;
            g.lineWidth = math.max(1.5f, (i % 3 == 0 ? 16f : 9f) * k);
            g.BeginPath(); g.MoveTo(Map(new float3(c, 0, lo), size, center, k)); g.LineTo(Map(new float3(c, 0, hi), size, center, k)); g.Stroke();
            g.BeginPath(); g.MoveTo(Map(new float3(lo, 0, c), size, center, k)); g.LineTo(Map(new float3(hi, 0, c), size, center, k)); g.Stroke();
        }
    }

    void Draw(MeshGenerationContext mgc)
    {
        if (!Show) return;
        var r = contentRect; if (r.width < 4) return;
        float k = r.width * 0.5f / Range;
        var g = mgc.painter2D;
        DrawTown(g, r.size, Center.xz, k, Ground);
        // GPS
        if (Route.Count > 0)
        {
            g.strokeColor = Gps; g.lineWidth = 3f; g.lineJoin = LineJoin.Round;
            g.BeginPath(); g.MoveTo(Map(Center, r, k));
            foreach (var p in Route) g.LineTo(Map(p, r, k));
            g.Stroke();
        }
        // blips (mission and waypoint blips stick to the edge when out of range)
        var half = new Vector2(r.width * 0.5f, r.height * 0.5f);
        foreach (var (p, c, size, edge) in Blips)
        {
            var at = Map(p, r, k);
            var d = at - half;
            float lim = half.x - size;
            if (math.max(math.abs(d.x), math.abs(d.y)) > lim)
            {
                if (!edge) continue;
                d *= lim / math.max(math.abs(d.x), math.abs(d.y)); at = half + d;
            }
            g.fillColor = c;
            g.BeginPath(); g.Arc(at, size, Angle.Degrees(0f), Angle.Degrees(360f)); g.Fill();
        }
        // the player: an arrow along the heading
        float h = math.radians(Heading);
        Vector2 Dir(float a, float len) => half + new Vector2(math.sin(h + a), -math.cos(h + a)) * len;
        g.fillColor = Color.white;
        g.BeginPath(); g.MoveTo(Dir(0, 8)); g.LineTo(Dir(2.5f, 6)); g.LineTo(Dir(math.PI, 2)); g.LineTo(Dir(-2.5f, 6)); g.ClosePath(); g.Fill();
    }
}
