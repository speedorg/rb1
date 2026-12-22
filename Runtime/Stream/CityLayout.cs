using Unity.Mathematics;
using Unity.Scripting.LifecycleManagement;

/// Shared city constants (edit-time generator and runtime streaming).
/// World is 2 km x 2 km centred on the origin; a grid of Cells x Cells SubScenes.
public static partial class CityLayout
{
    public const float Size = 2000f;
    public const float Half = Size * 0.5f;
    public const int Cells = 10;                 // 10 x 10 SubScenes
    public const float CellSize = Size / Cells;  // 200 m

    // Section indices inside every cell SubScene. Section 0 stays empty (always present, must load first).
    public const int SectionCollision = 1, SectionDetail = 2, SectionFar = 3;
    public const int KindCollision = 0, KindDetail = 1, KindFar = 2, KindCount = 3;

    public static int2 CellOf(float3 p)
    {
        var c = (int2)math.floor((p.xz + Half) / CellSize);
        return math.clamp(c, 0, Cells - 1);
    }

    public static int CellIndex(int2 c) => c.y * Cells + c.x;

    public static float2 CellMin(int2 c) => new float2(c.x, c.y) * CellSize - Half;

    public static byte SurfaceAt(float x, float z) =>
        x >= TownLayout.AsphaltMin && x <= TownLayout.AsphaltMax && z >= TownLayout.AsphaltMin && z <= TownLayout.AsphaltMax
            ? WheelSurface.Asphalt : WheelSurface.Grass;

    /// Lab centre (ViceLab sets it: CharLab the origin, MiniCity the town's north-east edge).
    [AutoStaticsCleanup]
    public static float2 LabAt;

    /// Lab mode (ViceArgs.Lab > 0): the cell's nearest point is inside the lab radius around LabAt.
    public static bool InLab(int2 c)
    {
        if (ViceArgs.Lab <= 0) return true;
        float2 mn = CellMin(c), mx = mn + CellSize;
        return math.length(math.clamp(LabAt, mn, mx) - LabAt) < ViceArgs.Lab;
    }

    public static bool InLab(float3 p) => ViceArgs.Lab <= 0 || math.length(p.xz - LabAt) < ViceArgs.Lab;
}

/// The town (authored with DOTS City in EcsTrafficSpike, converted to our lane graph): 6 x 6 blocks of 150 m between
/// road centre lines, centred on the origin. Avenues (lines 0, 3, 6) have 2 lanes per direction (lane centres 2 m and 6 m
/// from the line), streets 1 per direction. Kerb slabs sit Kerb from every centre line, corners cut by CornerCut so
/// turning lanes keep 2 m clear (measured on the lane graph).
public static class TownLayout
{
    public const int Blocks = 6;
    public const float Pitch = 150f;
    public const float Origin = -450f;                 // centre line 0
    public const float Kerb = 8.5f;                    // road centre line -> kerb
    public const float AsphaltMin = Origin - Kerb - 4f;
    public const float AsphaltMax = Origin + Blocks * Pitch + Kerb + 4f;
    public const float BlockSize = Pitch - 2 * Kerb;   // 133 m kerb slab
    public const float CornerCut = 6f;                 // slab corner squares removed
    public const float Sidewalk = 3f;
    public const float LotMargin = 6.5f;               // kerb -> first lot
    public static readonly float3 GraphOffset = new float3(Origin, 0, Origin); // the converted graph has line 0 at 0
    public static float Line(int k) => Origin + k * Pitch;
}

