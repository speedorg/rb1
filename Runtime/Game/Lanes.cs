using Unity.Mathematics;

/// Pedestrian lanes: clockwise loops on the sidewalk around each town block (TownLayout). Pose is analytic from
/// (block, s), so the server, every client and the replay compute the same position for the same tick with no per-tick
/// data. Cars use the lane graph (TrafficGraph).
public static class Lanes
{
    public const int BlocksPerSide = TownLayout.Blocks;
    public const int BlockCount = BlocksPerSide * BlocksPerSide;
    public const float PedOffset = TownLayout.BlockSize * 0.5f - 1.5f;  // middle of the 3 m sidewalk
    public const float PedCorner = 16f;                                 // corner arcs stay clear of the cut slab corners
    public const float CarRide = 0.86f;   // chassis centre height on flat ground (VehicleHandling.ArcadeSedan)
    public const float TickRate = 60f;

    public static float2 BlockCenter(int block)
    {
        int bx = block % BlocksPerSide, bz = block / BlocksPerSide;
        return new float2(TownLayout.Origin + (bx + 0.5f) * TownLayout.Pitch, TownLayout.Origin + (bz + 0.5f) * TownLayout.Pitch);
    }

    public static int BlockOf(float3 p)
    {
        int2 b = (int2)math.floor((p.xz - TownLayout.Origin) / TownLayout.Pitch);
        b = math.clamp(b, 0, BlocksPerSide - 1);
        return b.y * BlocksPerSide + b.x;
    }

    public static float Perimeter(float off, float r) => 4f * (2f * (off - r) + 0.5f * math.PI * r);

    /// Clockwise loop: north side heading +x, then east side heading -z, south heading -x, west heading +z.
    public static void Pose(int block, float s, float off, float r, out float2 pos, out float2 dir)
    {
        float L = 2f * (off - r), A = 0.5f * math.PI * r, piece = L + A;
        float P = 4f * piece;
        s = s - math.floor(s / P) * P;
        int k = math.min(3, (int)(s / piece));
        float u = s - k * piece;
        float2 p, d;
        if (u < L) { p = new float2(-(off - r) + u, off); d = new float2(1, 0); }
        else
        {
            float th = (u - L) / r;
            p = new float2(off - r, off - r) + r * new float2(math.sin(th), math.cos(th));
            d = new float2(math.cos(th), -math.sin(th));
        }
        for (int i = 0; i < k; i++) { p = new float2(p.y, -p.x); d = new float2(d.y, -d.x); } // clockwise quarter turns
        pos = BlockCenter(block) + p;
        dir = d;
    }

    public static void PedPose(int block, float s, out float3 pos, out float3 fwd)
    {
        Pose(block, s, PedOffset, PedCorner, out var p, out var d);
        pos = new float3(p.x, 0.15f, p.y);
        fwd = new float3(d.x, 0, d.y);
    }

    /// Arc length of the loop point nearest p (coarse search + refine; used on demotion only).
    public static float Project(int block, float3 p, float off, float r)
    {
        float P = Perimeter(off, r);
        float best = 0, bestD = float.MaxValue;
        const int N = 64;
        for (int i = 0; i < N; i++)
        {
            float s = P * i / N;
            Pose(block, s, off, r, out var q, out _);
            float d = math.distancesq(q, p.xz);
            if (d < bestD) { bestD = d; best = s; }
        }
        float step = P / N;
        for (int it = 0; it < 12; it++)
        {
            step *= 0.5f;
            foreach (float c in new[] { best - step, best + step })
            {
                Pose(block, c, off, r, out var q, out _);
                float d = math.distancesq(q, p.xz);
                if (d < bestD) { bestD = d; best = c; }
            }
        }
        return best;
    }

    public static float S(float s0, uint tick0, float speed, uint tick) => s0 + speed * ((int)(tick - tick0)) / TickRate;
}
