using Unity.Mathematics;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// The map's ground picture (radar and pause map), painted in code: grass outside the town, asphalt streets, kerb slabs with
/// cut corners from TownLayout, lot ground, and the city's real buildings from Resources/map-buildings (written by CityGen /
/// MapFootprints from the authoring scene: xz bounds and height per building) with a short south-east shadow; a block with
/// no building is a park (green). Avenue centre lines. Not PhysX, not the Cell assets: no scene or SubScene is loaded.
/// Without the footprint file it falls back to CityGen's lot grid rule (every lot built).
/// Covers MapAtlas.Min..Max (the 2 km world, north up: texture row 0 = south).
public static class MapAtlas
{
    public const int Px = 2048;
    public const string FootprintsResource = "map-buildings";

    /// One building's xz bounds (world) and roof height.
    public struct Building { public float MinX, MinZ, MaxX, MaxZ, Height; }

    public static byte[] ToBytes(System.Collections.Generic.List<Building> list)
    {
        using var ms = new System.IO.MemoryStream(); using var w = new System.IO.BinaryWriter(ms);
        w.Write(0x4D415042); w.Write(list.Count);
        foreach (var b in list) { w.Write(b.MinX); w.Write(b.MinZ); w.Write(b.MaxX); w.Write(b.MaxZ); w.Write(b.Height); }
        return ms.ToArray();
    }

    public static System.Collections.Generic.List<Building> FromBytes(byte[] bytes)
    {
        var list = new System.Collections.Generic.List<Building>();
        using var r = new System.IO.BinaryReader(new System.IO.MemoryStream(bytes));
        if (r.ReadInt32() != 0x4D415042) return list;
        int n = r.ReadInt32();
        for (int i = 0; i < n; i++) list.Add(new Building { MinX = r.ReadSingle(), MinZ = r.ReadSingle(), MaxX = r.ReadSingle(), MaxZ = r.ReadSingle(), Height = r.ReadSingle() });
        return list;
    }

    /// The committed footprints (null when the file is missing).
    public static System.Collections.Generic.List<Building> LoadFootprints()
    {
        var ta = Resources.Load<TextAsset>(FootprintsResource);
        return ta != null ? FromBytes(ta.bytes) : null;
    }
    public const float Min = -CityLayout.Half, Max = CityLayout.Half, Size = CityLayout.Size;

    public static readonly Color32 Grass = new(30, 44, 34, 255), Asphalt = new(128, 134, 142, 255), Sidewalk = new(84, 90, 98, 255),
        Lot = new(46, 54, 60, 255), Shadow = new(26, 30, 36, 255), Avenue = new(206, 176, 92, 255), Park = new(40, 78, 46, 255);
    static readonly Color32[] Buildings = { new(64, 74, 104, 255), new(58, 68, 94, 255), new(54, 64, 86, 255) };   // by zone: slate blue, darker than the sidewalk

    [NoAutoStaticsCleanup]   // immutable, shared by every HUD; rebuilt if Unity destroyed it
    static Texture2D s_Tex;

    public static Texture2D Texture
    {
        get
        {
            if (s_Tex == null) { s_Tex = Paint(Px, false); s_Tex.name = "MapAtlas"; s_Tex.hideFlags = HideFlags.DontSave; }
            return s_Tex;
        }
    }

    /// World xz -> atlas uv (0..1, v = north).
    public static float2 ToUV(float3 w) => (w.xz - Min) / Size;

    /// CityGen's zone of a block: downtown (0) within 160 m of the origin, midtown (1) within 330 m, else the edge (2).
    public static int Zone(float2 blockCenter) { float r = math.length(blockCenter); return r < 160 ? 0 : r < 330 ? 1 : 2; }

    /// Building footprints of one block as (centre xz, half size), CityGen's lot grid (density 1): n x n lots with 4 m alleys
    /// inside the lot margin; zone 0 one tower at 85 % of the lot, zones 1 / 2 four buildings at 88 % of a quarter lot.
    public static void Footprints(int block, System.Collections.Generic.List<(float2 c, float h)> outList)
    {
        var bc = Lanes.BlockCenter(block);
        int zone = Zone(bc);
        float inner = TownLayout.BlockSize - 2 * TownLayout.LotMargin;
        int n = zone == 0 ? 4 : 3;
        float gap = 4f, ls = (inner - gap * (n - 1)) / n;
        for (int qz = 0; qz < n; qz++)
            for (int qx = 0; qx < n; qx++)
            {
                var lc = bc + new float2(-inner / 2 + ls / 2 + qx * (ls + gap), -inner / 2 + ls / 2 + qz * (ls + gap));
                if (zone == 0) { outList.Add((lc, ls * 0.85f * 0.5f)); continue; }
                float sub = (ls - 4f) / 2f;
                for (int q = 0; q < 4; q++)
                    outList.Add((lc + new float2(((q & 1) - 0.5f) * (sub + 4f), ((q >> 1) - 0.5f) * (sub + 4f)), sub * 0.88f * 0.5f));
            }
    }

    /// Paints the atlas at px x px (tests use a small readable one; the HUD drops the CPU copy).
    public static Texture2D Paint(int px, bool readable = true) => Paint(px, LoadFootprints(), readable);

    /// Paints with the given buildings (null: CityGen's lot grid rule).
    public static Texture2D Paint(int px, System.Collections.Generic.List<Building> real, bool readable)
    {
        var buf = new Color32[px * px];
        float k = px / Size;
        void Rect(float x0, float z0, float x1, float z1, Color32 c)
        {
            int i0 = math.max(0, (int)math.floor((x0 - Min) * k)), i1 = math.min(px, (int)math.ceil((x1 - Min) * k));
            int j0 = math.max(0, (int)math.floor((z0 - Min) * k)), j1 = math.min(px, (int)math.ceil((z1 - Min) * k));
            for (int j = j0; j < j1; j++) { int row = j * px; for (int i = i0; i < i1; i++) buf[row + i] = c; }
        }
        Rect(Min, Min, Max, Max, Grass);
        Rect(TownLayout.AsphaltMin, TownLayout.AsphaltMin, TownLayout.AsphaltMax, TownLayout.AsphaltMax, Asphalt);
        // avenue centre lines (lines 0, 3, 6), skipping the junction boxes
        for (int a = 0; a <= TownLayout.Blocks; a += 3)
            for (int s = 0; s < TownLayout.Blocks; s++)
            {
                float c = TownLayout.Line(a), lo = TownLayout.Line(s) + TownLayout.Kerb + 2f, hi = TownLayout.Line(s + 1) - TownLayout.Kerb - 2f;
                Rect(c - 0.5f, lo, c + 0.5f, hi, Avenue);
                Rect(lo, c - 0.5f, hi, c + 0.5f, Avenue);
            }
        var fp = new System.Collections.Generic.List<(float2 c, float h)>();
        float bs = TownLayout.BlockSize * 0.5f, cut = TownLayout.CornerCut, inner = bs - TownLayout.LotMargin;
        for (int b = 0; b < Lanes.BlockCount; b++)
        {
            var bc = Lanes.BlockCenter(b);
            Rect(bc.x - bs, bc.y - bs + cut, bc.x + bs, bc.y + bs - cut, Sidewalk);   // kerb slab: two crossed boxes (cut corners)
            Rect(bc.x - bs + cut, bc.y - bs, bc.x + bs - cut, bc.y + bs, Sidewalk);
            if (real != null)
            {
                bool built = false;
                foreach (var r in real) { float cx = (r.MinX + r.MaxX) * 0.5f, cz = (r.MinZ + r.MaxZ) * 0.5f; if (math.abs(cx - bc.x) < inner && math.abs(cz - bc.y) < inner) { built = true; break; } }
                Rect(bc.x - inner, bc.y - inner, bc.x + inner, bc.y + inner, built ? Lot : Park);
                continue;
            }
            Rect(bc.x - inner, bc.y - inner, bc.x + inner, bc.y + inner, Lot);
            fp.Clear(); Footprints(b, fp);
            var col = Buildings[Zone(bc)];
            foreach (var (c, h) in fp) Rect(c.x - h + 1.5f, c.y - h - 1.5f, c.x + h + 1.5f, c.y + h - 1.5f, Shadow);
            int n = 0;
            foreach (var (c, h) in fp)
            {
                int v = ((b * 31 + n++ * 17) % 9) - 4;   // small per-building shade so neighbours read apart
                Rect(c.x - h, c.y - h, c.x + h, c.y + h, new Color32((byte)(col.r + v), (byte)(col.g + v), (byte)(col.b + v), 255));
            }
        }
        if (real != null)
        {
            foreach (var r in real) Rect(r.MinX + 1.5f, r.MinZ - 1.5f, r.MaxX + 1.5f, r.MaxZ - 1.5f, Shadow);
            int n = 0;
            foreach (var r in real)
            {
                var col = Buildings[Zone(new float2((r.MinX + r.MaxX) * 0.5f, (r.MinZ + r.MaxZ) * 0.5f))];
                int v = (n++ * 17 % 9) - 4 + (int)math.min(8f, r.Height / 15f);   // taller reads a little lighter
                Rect(r.MinX, r.MinZ, r.MaxX, r.MaxZ, new Color32((byte)(col.r + v), (byte)(col.g + v), (byte)(col.b + v), 255));
            }
        }
        var tex = new Texture2D(px, px, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, anisoLevel = 2 };
        tex.SetPixels32(buf);
        tex.Apply(true, !readable);
        return tex;
    }
}
