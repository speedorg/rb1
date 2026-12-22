using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Physics;

[assembly: InternalsVisibleTo("Vice.Tests")]

public static class WheelSurface
{
    public const byte Asphalt = 0, Concrete = 1, Grass = 2, Gravel = 3, WetAsphalt = 4, Sand = 5, Ice = 6, Metal = 7;
    public const byte ExplicitTag = 0x80;
    const byte SurfaceMask = 0x70;

    public readonly struct Properties
    {
        public readonly float LongGrip, LatGrip, Rolling, SlipStretch;
        public readonly byte Fx, Audio;

        public Properties(float longGrip, float latGrip, float rolling, float slipStretch, byte fx, byte audio)
        {
            LongGrip = longGrip;
            LatGrip = latGrip;
            Rolling = rolling;
            SlipStretch = slipStretch;
            Fx = fx;
            Audio = audio;
        }
    }

    // Burst embeds this private, statically initialized table in native read-only data.
    static readonly Properties[] Rows =
    {
        new Properties(1.00f, 1.00f, 1f, 1f, Asphalt, Asphalt),
        new Properties(0.95f, 0.95f, 1f, 1f, Concrete, Concrete),
        new Properties(0.65f, 0.65f, 3f, 1f, Grass, Grass),
        new Properties(0.60f, 0.60f, 1f, 1f, Gravel, Gravel),
        new Properties(0.70f, 0.70f, 1f, 1f, WetAsphalt, WetAsphalt),
        new Properties(0.50f, 0.50f, 6f, 1f, Sand, Sand),
        new Properties(0.15f, 0.15f, 1f, 1f, Ice, Ice),
        new Properties(0.80f, 0.80f, 1f, 1f, Metal, Metal),
    };

    public static Properties Get(byte surface) => Rows[surface];

    public static byte WithTag(byte tags, byte surface) =>
        (byte)((tags & ~(ExplicitTag | SurfaceMask)) | ExplicitTag | ((surface << 4) & SurfaceMask));

    public static bool TryDecode(byte tags, out byte surface)
    {
        surface = (byte)((tags & SurfaceMask) >> 4);
        return (tags & ExplicitTag) != 0;
    }

    public static unsafe byte Resolve(in RigidBody body, in RaycastHit hit)
    {
        if (TryDecode(hit.Material.CustomTags, out byte surface)) return surface;
        if (!body.Collider.Value.GetLeaf(hit.ColliderKey, out var leaf)) return Asphalt;
        var collider = leaf.Collider;
        uint layer = collider->GetCollisionFilter().BelongsTo;
        if (layer == VehicleLayers.Static && collider->Type == ColliderType.Box)
        {
            // The existing streamed city ground has one 200 x 1 x 200 box at each cell centre.
            var box = (BoxCollider*)collider;
            if (math.all(box->Size * body.Scale == new float3(CityLayout.CellSize, 1f, CityLayout.CellSize)))
            {
                float3 center = math.transform(body.WorldFromBody,
                    math.transform(leaf.TransformFromChild, box->Center) * body.Scale);
                float2 cellCenter = CityLayout.CellMin(CityLayout.CellOf(center)) + CityLayout.CellSize * 0.5f;
                if (center.y == -0.5f && math.all(center.xz == cellCenter))
                    return CityLayout.SurfaceAt(hit.Position.x, hit.Position.z);
            }
        }
        return (layer & (VehicleLayers.Car | VehicleLayers.Dummy)) != 0 ? Metal : Asphalt;
    }
}

/// Latest full tick's contacts, FL/FR/RL/RR. GroundedMask distinguishes an asphalt hit from a miss.
public struct WheelSurfaceState
{
    ushort m_Ids;
    public byte GroundedMask;

    public byte SurfaceAt(int wheel) => (byte)((m_Ids >> (wheel * 3)) & 7);

    internal void SetHit(int wheel, byte surface)
    {
        m_Ids |= (ushort)(surface << (wheel * 3));
        GroundedMask |= (byte)(1 << wheel);
    }
}

/// Wheel raycasts, support filtering and suspension loads shared by both tyre models.
internal struct WheelContact
{
    const float RayLift = 0.15f;
    const float DroopTravelFraction = 0.10f;

    public float3x4 Position, Normal;
    public float4 Compression, Load, ReferenceLoad;
    public WheelSurfaceState Surfaces;

    public static WheelContact Sample(in VehicleHandling h, in CollisionWorld world, int chassisIndex, RigidTransform xf,
        float3 up, float3 linear, float3 angular, float3 com, float mass, float gravity)
    {
        var contacts = new WheelContact();
        float rayLen = h.RestLength + h.WheelRadius;
        float castLen = rayLen + RayLift;
        float frontShare = math.saturate((h.CenterOfMass.z - h.WheelZRear) / math.max(0.01f, h.WheelZFront - h.WheelZRear));
        float leftShare = math.saturate(0.5f - h.CenterOfMass.x / math.max(0.01f, 2f * h.WheelX));
        contacts.ReferenceLoad = (gravity * mass) * new float4(frontShare, frontShare, 1f - frontShare, 1f - frontShare)
            * new float4(leftShare, 1f - leftShare, leftShare, 1f - leftShare);
        float4 forceMax = 5f * contacts.ReferenceLoad;
        var filter = new CollisionFilter { BelongsTo = VehicleLayers.Car, CollidesWith = VehicleLayers.WheelHits };
        var bodies = world.Bodies;
        for (int w = 0; w < 4; w++)
        {
            float3 mount = math.transform(xf, Mount(h, w));
            var ray = new RaycastInput { Start = mount + up * RayLift, End = mount - up * rayLen, Filter = filter };
            var collector = new WheelSupportHit(bodies, chassisIndex, world.NumDynamicBodies, up, filter);
            if (!world.CastRay(ray, ref collector)) continue;
            var hit = collector.Hit;
            // Measure from the unchanged ray end, with the original mount still defining full bump.
            float x = math.clamp((1f - hit.Fraction) * castLen, 0f, rayLen);
            float3 v = linear + math.cross(angular, hit.Position - com);
            float a = collector.Alignment;
            float rate = -math.dot(v, hit.SurfaceNormal) / a;
            contacts.Compression[w] = x;
            contacts.Position[w] = hit.Position;
            contacts.Normal[w] = hit.SurfaceNormal;
            contacts.Load[w] = math.clamp(AxialForce(h, x, rate) / a, 0f, forceMax[w]);
            contacts.Surfaces.SetHit(w, WheelSurface.Resolve(bodies[hit.RigidBodyIndex], hit));
        }

        contacts.ApplyAntiRoll(0, h.AntiRollFront, forceMax.xy);
        contacts.ApplyAntiRoll(2, h.AntiRollRear, forceMax.zw);
        return contacts;
    }

    internal static float DamperForce(in VehicleHandling h, float rate)
    {
        bool bump = rate >= 0f;
        float slow = bump ? h.BumpDamperSlow : h.ReboundDamperSlow;
        float fast = bump ? h.BumpDamperFast : h.ReboundDamperFast;
        float speed = math.abs(rate);
        float knee = math.max(0f, h.DamperKnee);
        return math.sign(rate) * (slow * math.min(speed, knee) + fast * math.max(0f, speed - knee));
    }

    internal static float AxialForce(in VehicleHandling h, float x, float rate)
    {
        float bump = math.max(0f, x - h.RestLength) / math.max(0.01f, h.WheelRadius);
        float droopTravel = h.RestLength * DroopTravelFraction;
        float droop = math.max(0f, droopTravel - x);
        // The progressive top-out spring opposes extension over the last part of travel.
        float spring = h.Spring * (x * (1f + h.BumpStop * bump) - droop * droop / math.max(0.01f, droopTravel));
        return spring + DamperForce(h, rate);
    }

    internal void ApplyAntiRoll(int left, float bar, float2 forceMax)
    {
        if ((Surfaces.GroundedMask & (3 << left)) != (3 << left)) return;
        int right = left + 1;
        float l = Load[left], r = Load[right];
        float transfer = math.clamp(bar * (Compression[left] - Compression[right]),
            -math.min(l, forceMax.y - r), math.min(r, forceMax.x - l));
        Load[left] = l + transfer;
        Load[right] = r - transfer;
    }

    public static float3 Mount(in VehicleHandling h, int w) =>
        new float3((w & 1) == 0 ? -h.WheelX : h.WheelX, h.WheelY, w < 2 ? h.WheelZFront : h.WheelZRear);

    struct WheelSupportHit : ICollector<RaycastHit>
    {
        readonly NativeArray<RigidBody> m_Bodies;
        readonly int m_ChassisIndex;
        readonly int m_FirstStatic;
        readonly float3 m_Up;
        readonly CollisionFilter m_Filter;
        public bool EarlyOutOnFirstHit => false;
        public float MaxFraction { get; private set; }
        public int NumHits { get; private set; }
        public RaycastHit Hit { get; private set; }
        public float Alignment { get; private set; }

        public WheelSupportHit(NativeArray<RigidBody> bodies, int chassisIndex, int firstStatic, float3 up, CollisionFilter filter)
        {
            m_Bodies = bodies;
            m_ChassisIndex = chassisIndex;
            m_FirstStatic = firstStatic;
            m_Up = up;
            m_Filter = filter;
            MaxFraction = 1f;
            NumHits = 0;
            Hit = default;
            Alignment = 0f;
        }

        public unsafe bool AddHit(RaycastHit hit)
        {
            if (hit.RigidBodyIndex == m_ChassisIndex || hit.RigidBodyIndex < m_FirstStatic ||
                hit.Material.CollisionResponse == CollisionResponsePolicy.RaiseTriggerEvents ||
                hit.Material.CollisionResponse == CollisionResponsePolicy.None)
                return false;

            // Convex inside hits report -ray direction. Recover the leaf's normal before treating one as full bump.
            if (hit.Fraction == 0f && math.dot(hit.SurfaceNormal, m_Up) > 0.9999f)
            {
                var body = m_Bodies[hit.RigidBodyIndex];
                if (body.Collider.Value.GetLeaf(hit.ColliderKey, out var leaf) && leaf.Collider->CollisionType == CollisionType.Convex)
                {
                    float3 bodyPoint = math.transform(math.inverse(body.WorldFromBody), hit.Position) / body.Scale;
                    var point = new PointDistanceInput
                    {
                        Position = math.transform(math.inverse(leaf.TransformFromChild), bodyPoint),
                        MaxDistance = 0.001f,
                        Filter = m_Filter,
                    };
                    if (!leaf.Collider->CalculateDistance(point, out DistanceHit surface)) return false;
                    hit.SurfaceNormal = math.rotate(math.mul(body.WorldFromBody.rot, leaf.TransformFromChild.rot), surface.SurfaceNormal * math.sign(body.Scale));
                }
            }

            float alignment = math.dot(hit.SurfaceNormal, m_Up);
            if (alignment < 0.5f || hit.SurfaceNormal.y < 0.2f) return false;
            MaxFraction = hit.Fraction;
            Hit = hit;
            Alignment = alignment;
            NumHits = 1;
            return true;
        }
    }
}
