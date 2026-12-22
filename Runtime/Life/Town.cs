using Unity.Entities;
using Unity.Mathematics;

namespace ViceLife
{
    /// The Vice town (TownLayout) as the Life layer sees it: N x N blocks on a 150 m pitch, buildings inside each block's
    /// lot square (half size House from the block centre), streets on the centre lines between blocks. Used for foot routes
    /// (MoveTo, Flee), case-file areas and districts. Pedestrian rings are Lanes (Vice); cars are the lane graph.
    /// All functions are static and Burst-safe.
    public static class Town
    {
        public const int N = TownLayout.Blocks;
        public const float Pitch = TownLayout.Pitch;
        public const float C0 = TownLayout.Origin + Pitch * 0.5f;                 // centre of block 0
        public const float House = TownLayout.BlockSize * 0.5f - TownLayout.LotMargin;   // lots: 60 m half size
        public const float Min = TownLayout.Origin - 30f, Extent = N * Pitch + 60f;  // case-file grid
        public const float WalkSpeed = 1.4f, RunSpeed = 3f, Cruise = 11f, Fast = 17f;

        public static float3 BlockCenter(int2 b) => new float3(C0 + b.x * Pitch, 0, C0 + b.y * Pitch);
        public static float StreetCoord(int i) => C0 + i * Pitch + Pitch * 0.5f;    // i in [-1, N-1] = TownLayout.Line(i + 1)

        /// District = town quarter (3 x 3 blocks): gossip spreads inside a district.
        public static byte District(float3 p)
        {
            var b = BlockOf(p, N);
            return (byte)((b.x >= N / 2 ? 1 : 0) + (b.y >= N / 2 ? 2 : 0));
        }

        public static int2 BlockOf(float3 p, int n) =>
            math.clamp(new int2((int)math.round((p.x - C0) / Pitch), (int)math.round((p.z - C0) / Pitch)), 0, n - 1);

        public static bool InBuilding(float3 p, int n, float margin = 0.5f)
        {
            var b = BlockOf(p, n); var l = p - BlockCenter(b);
            return math.abs(l.x) < House + margin && math.abs(l.z) < House + margin;
        }

        /// Does the segment a-b stay clear of every lot square (2D slab test against the blocks it can touch)?
        public static bool SegmentClear(float3 a, float3 b, int n)
        {
            int2 lo = math.clamp(new int2((int)math.floor((math.min(a.x, b.x) - C0) / Pitch), (int)math.floor((math.min(a.z, b.z) - C0) / Pitch)), 0, n - 1);
            int2 hi = math.clamp(new int2((int)math.ceil((math.max(a.x, b.x) - C0) / Pitch), (int)math.ceil((math.max(a.z, b.z) - C0) / Pitch)), 0, n - 1);
            for (int i = lo.x; i <= hi.x; i++)
                for (int j = lo.y; j <= hi.y; j++)
                {
                    var c = BlockCenter(new int2(i, j));
                    if (SegBox(a.xz - c.xz, b.xz - c.xz, House + 0.6f)) return false;
                }
            return true;
        }

        static bool SegBox(float2 a, float2 b, float h)
        {
            float2 d = b - a; float t0 = 0, t1 = 1;
            for (int k = 0; k < 2; k++)
            {
                if (math.abs(d[k]) < 1e-6f) { if (a[k] < -h || a[k] > h) return false; continue; }
                float u0 = (-h - a[k]) / d[k], u1 = (h - a[k]) / d[k];
                if (u0 > u1) { var s = u0; u0 = u1; u1 = s; }
                t0 = math.max(t0, u0); t1 = math.min(t1, u1);
                if (t0 > t1) return false;
            }
            return true;
        }

        /// Nearest sidewalk line next to a street centre line (kerb + 1.5 m, the side p is on): axis 0 = constant x, 1 = constant z.
        public static float3 SnapStreet(float3 p, int n, out int axis, out int line)
        {
            int ix = math.clamp((int)math.round((p.x - C0 - Pitch * 0.5f) / Pitch), -1, n - 1);
            int iz = math.clamp((int)math.round((p.z - C0 - Pitch * 0.5f) / Pitch), -1, n - 1);
            float dx = math.abs(p.x - StreetCoord(ix)), dz = math.abs(p.z - StreetCoord(iz));
            float lo = StreetCoord(-1), hi = StreetCoord(n - 1);
            const float side = TownLayout.Kerb + 1.5f;
            if (dx <= dz)
            {
                axis = 0; line = ix;
                float x = StreetCoord(ix) + (p.x >= StreetCoord(ix) ? side : -side);
                return new float3(math.clamp(x, lo, hi), 0, math.clamp(p.z, lo, hi));
            }
            axis = 1; line = iz;
            float z = StreetCoord(iz) + (p.z >= StreetCoord(iz) ? side : -side);
            return new float3(math.clamp(p.x, lo, hi), 0, math.clamp(z, lo, hi));
        }

        /// Foot route a -> b (at most 6 points): straight when clear, else along the streets (an L or a Z).
        public static void Plan(float3 a, float3 b, int n, ref DynamicBuffer<RoutePt> r)
        {
            var pts = new Unity.Collections.FixedList128Bytes<float3>();
            Plan(a, b, n, ref pts);
            r.Clear();
            for (int i = 0; i < pts.Length; i++) r.Add(new RoutePt { P = pts[i] });
        }

        /// Same route as points (also the HUD's GPS line).
        public static void Plan(float3 a, float3 b, int n, ref Unity.Collections.FixedList128Bytes<float3> r)
        {
            r.Clear();
            if (SegmentClear(a, b, n)) { r.Add(b); return; }
            var sa = SnapStreet(a, n, out int axA, out int lA);
            var sb = SnapStreet(b, n, out int axB, out int lB);
            r.Add(sa);
            if (axA == axB && lA == lB) { }
            else if (axA != axB)
                r.Add(axA == 0 ? new float3(sa.x, 0, sb.z) : new float3(sb.x, 0, sa.z));
            else
            {
                float3 m = (sa + sb) * 0.5f;
                if (axA == 0)
                {
                    int iz = math.clamp((int)math.round((m.z - C0 - Pitch * 0.5f) / Pitch), -1, n - 1); float z = StreetCoord(iz) + TownLayout.Kerb + 1.5f;
                    r.Add(new float3(sa.x, 0, z)); r.Add(new float3(sb.x, 0, z));
                }
                else
                {
                    int ix = math.clamp((int)math.round((m.x - C0 - Pitch * 0.5f) / Pitch), -1, n - 1); float x = StreetCoord(ix) + TownLayout.Kerb + 1.5f;
                    r.Add(new float3(x, 0, sa.z)); r.Add(new float3(x, 0, sb.z));
                }
            }
            r.Add(sb);
            r.Add(b);
        }

        /// A point about `dist` m from `from`, away from `threat`, off the lots (used by Flee).
        public static float3 FleePoint(float3 from, float3 threat, float dist, int n)
        {
            var away = from - threat; away.y = 0;
            if (math.lengthsq(away) < 1e-4f) away = new float3(1, 0, 0);
            away = math.normalize(away);
            float lo = StreetCoord(-1), hi = StreetCoord(n - 1);
            var best = from; float bestD = -1;
            for (int k = 0; k < 8; k++)
            {
                float ang = (k == 0 ? 0 : (k % 2 == 1 ? 1 : -1) * (k + 1) / 2 * 0.4f);
                var d = math.rotate(quaternion.RotateY(ang), away);
                var p = from + d * dist; p.x = math.clamp(p.x, lo, hi); p.z = math.clamp(p.z, lo, hi);
                if (InBuilding(p, n, 1f)) p = SnapStreet(p, n, out _, out _);
                float score = math.distance(p, threat) + (SegmentClear(from, p, n) ? 15 : 0);
                if (score > bestD) { bestD = score; best = p; }
            }
            return best;
        }
    }
}
