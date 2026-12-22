using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Netcode;
using Unity.Transforms;

// =====================================================================================
// Crumple: per-vehicle deformation as a small offset grid (GTA's damage-texture idea), driven by impact point and
// impulse; detachable parts (bumpers, hood, doors) as separate bodies from a capped recycle pool.
// The server (or the solo game) turns a contact into one compact DamageHit (8 bytes) and applies the DECODED hit,
// so every receiver that applies the same 8 bytes gets a bit-identical grid and the same detached parts.
// =====================================================================================

public static class DeformGrid
{
    public const int NX = 4, NY = 2, NZ = 6, Count = NX * NY * NZ; // 48 nodes
    public const float MaxDent = 0.35f;        // m
    public const float FullDentImpulse = 60000f; // N·s for a full-depth dent
    public const float MinHitImpulse = 2500f;  // below: no damage (parking bumps)

    public static sbyte Quantize(float offset) => (sbyte)math.clamp(math.round(offset * (127f / MaxDent)), -127f, 127f);
    public static float Dequantize(sbyte offset) => offset * (MaxDent / 127f);
    public static float3 DentDirection(float3 normal, bool bodyA) => bodyA ? normal : -normal;

    public static void QuantizeGrid(DynamicBuffer<DeformNode> grid)
    {
        for (int i = 0; i < grid.Length; i++)
        {
            float3 o = grid[i].Offset;
            grid[i] = new DeformNode { Offset = new float3(Dequantize(Quantize(o.x)), Dequantize(Quantize(o.y)), Dequantize(Quantize(o.z))) };
        }
    }

    public static float3 NodeLocal(int i, float3 half)
    {
        int x = i % NX, y = (i / NX) % NY, z = i / (NX * NY);
        return new float3(math.lerp(-half.x, half.x, x / (float)(NX - 1)), math.lerp(-half.y, half.y, y / (float)(NY - 1)), math.lerp(-half.z, half.z, z / (float)(NZ - 1)));
    }

    /// Deterministic: same decoded hit + same grid → same result on every machine (no randomness, fixed order).
    public static void Apply(DynamicBuffer<DeformNode> grid, float3 half, float3 pointLocal, float3 dirLocal, float impulse)
    {
        float t = math.saturate((impulse - MinHitImpulse) / (FullDentImpulse - MinHitImpulse));
        float depth = MaxDent * math.sqrt(t);
        float radius = 0.7f + 1.3f * t;
        for (int i = 0; i < grid.Length; i++)
        {
            float3 n = NodeLocal(i, half);
            float d = math.length(n - pointLocal);
            if (d >= radius) continue;
            float w = 1f - d / radius; w *= w;
            float3 o = grid[i].Offset + dirLocal * depth * w;
            float len = math.length(o);
            if (len > MaxDent) o *= MaxDent / len;
            grid[i] = new DeformNode { Offset = o };
        }
    }

    /// Free-form deformation of one presentation vertex: trilinear blend of the 8 surrounding node offsets.
    public static float3 Deform(DynamicBuffer<DeformNode> grid, float3 half, float3 v)
    {
        float3 u = math.saturate((v + half) / (2f * half)) * new float3(NX - 1, NY - 1, NZ - 1);
        int3 i0 = math.min((int3)math.floor(u), new int3(NX - 2, NY - 2, NZ - 2));
        float3 f = u - i0;
        float3 acc = 0;
        for (int c = 0; c < 8; c++)
        {
            int3 o = new int3(c & 1, (c >> 1) & 1, (c >> 2) & 1);
            int3 ii = i0 + o;
            float w = (o.x == 1 ? f.x : 1 - f.x) * (o.y == 1 ? f.y : 1 - f.y) * (o.z == 1 ? f.z : 1 - f.z);
            acc += grid[ii.x + ii.y * NX + ii.z * NX * NY].Offset * w;
        }
        return v + acc;
    }
}

[InternalBufferCapacity(DeformGrid.Count)]
public struct DeformNode : IBufferElementData { public float3 Offset; }

public enum CarPart : byte { FrontBumper = 0, RearBumper = 1, Hood = 2, DoorL = 3, DoorR = 4, Count = 5 }

/// Damage state of one car. Health per part 0..1; DetachedMask bit per CarPart.
public struct DamageState : IComponentData
{
    public byte HitSeq;
    public byte DetachedMask;
    public float BodyHealth;
    public float FrontBumper, RearBumper, Hood, DoorL, DoorR;
    public int CooldownTicks;
    public float Get(int p) => p == 0 ? FrontBumper : p == 1 ? RearBumper : p == 2 ? Hood : p == 3 ? DoorL : DoorR;
    public void Set(int p, float v) { if (p == 0) FrontBumper = v; else if (p == 1) RearBumper = v; else if (p == 2) Hood = v; else if (p == 3) DoorL = v; else DoorR = v; }
    public static DamageState New => new DamageState { BodyHealth = 1, FrontBumper = 1, RearBumper = 1, Hood = 1, DoorL = 1, DoorR = 1 };
}

/// One hit on the wire: 8 bytes, sent once per hit (reliable event / ghost buffer). Everything is derived from it.
public struct DamageHit : IBufferElementData
{
    public byte Seq;
    public byte Px, Py, Pz;      // impact point in the car's box, -1..1 per axis → 0..255
    public byte DirU, DirV;      // impact direction (into the car), octahedral 2×8 bit
    public byte Mag;             // impulse, log scale
    public byte Detached;        // parts that come off with this hit (bit per CarPart)
    public const int WireBytes = 8;

    public static float DecodeImpulse(byte m) => 1000f * math.exp2(m / 24f);           // 1 kN·s .. ~1.6 MN·s
    public static byte EncodeImpulse(float j) => (byte)math.clamp(math.round(24f * math.log2(math.max(j, 1000f) / 1000f)), 0, 255);

    public static float2 OctEncode(float3 n)
    {
        n /= math.csum(math.abs(n));
        float2 e = n.z >= 0 ? n.xy : (1f - math.abs(n.yx)) * math.select(new float2(-1), new float2(1), n.xy >= 0);
        return e * 0.5f + 0.5f;
    }
    public static float3 OctDecode(float2 e)
    {
        e = e * 2f - 1f;
        float3 n = new float3(e.x, e.y, 1f - math.abs(e.x) - math.abs(e.y));
        float t = math.saturate(-n.z);
        n.xy += math.select(new float2(t), new float2(-t), n.xy >= 0);
        return math.normalize(n);
    }

    public static DamageHit Encode(byte seq, float3 pointLocal, float3 half, float3 dirLocal, float impulse)
    {
        float3 p = math.clamp(pointLocal / half, -1f, 1f) * 0.5f + 0.5f;
        float2 o = OctEncode(math.normalizesafe(dirLocal, new float3(0, 0, -1)));
        return new DamageHit
        {
            Seq = seq,
            Px = (byte)math.round(p.x * 255f), Py = (byte)math.round(p.y * 255f), Pz = (byte)math.round(p.z * 255f),
            DirU = (byte)math.round(o.x * 255f), DirV = (byte)math.round(o.y * 255f),
            Mag = EncodeImpulse(impulse),
        };
    }

    public void Decode(float3 half, out float3 pointLocal, out float3 dirLocal, out float impulse)
    {
        pointLocal = (new float3(Px, Py, Pz) / 255f * 2f - 1f) * half;
        dirLocal = OctDecode(new float2(DirU, DirV) / 255f);
        impulse = DecodeImpulse(Mag);
    }
}

public static class CarParts
{
    public static float3 Anchor(CarPart p, float3 half) => p switch
    {
        CarPart.FrontBumper => new float3(0, -half.y * 0.4f, half.z),
        CarPart.RearBumper => new float3(0, -half.y * 0.4f, -half.z),
        CarPart.Hood => new float3(0, half.y, half.z * 0.6f),
        CarPart.DoorL => new float3(-half.x, 0, 0.1f),
        _ => new float3(half.x, 0, 0.1f),
    };
    public static float3 Size(CarPart p) => p switch
    {
        CarPart.FrontBumper or CarPart.RearBumper => new float3(0.9f, 0.14f, 0.12f),
        CarPart.Hood => new float3(0.75f, 0.03f, 0.6f),
        _ => new float3(0.04f, 0.45f, 0.6f),
    };
    public static float Mass(CarPart p) => p switch { CarPart.Hood => 18f, CarPart.DoorL or CarPart.DoorR => 25f, _ => 14f };
    public const float Strength = 30000f; // N·s at the anchor to take a part from full health to 0
    public const float Reach = 1.2f;      // m falloff around the anchor

    /// Deterministic part damage from a decoded hit; returns the parts that detach now.
    public static byte ApplyHit(ref DamageState d, float3 half, float3 pointLocal, float impulse)
    {
        byte now = 0;
        for (int p = 0; p < (int)CarPart.Count; p++)
        {
            if ((d.DetachedMask & (1 << p)) != 0) continue;
            float dist = math.length(Anchor((CarPart)p, half) - pointLocal);
            if (dist >= Reach) continue;
            float w = 1f - dist / Reach;
            float hp = d.Get(p) - impulse * w / Strength;
            d.Set(p, hp);
            if (hp <= 0f) { d.DetachedMask |= (byte)(1 << p); now |= (byte)(1 << p); }
        }
        d.BodyHealth = math.max(0f, d.BodyHealth - impulse / 400000f);
        return now;
    }
}

/// Part pool config and state (one singleton). Parts beyond the cap recycle the oldest active one.
public struct PartPool : IComponentData
{
    public int Cap;
    public float Lifetime;     // s
    public int Active, Spawned, Recycled;
}
public struct PartPoolEntry : IBufferElementData { public Entity Part; }
public struct DetachedPart : IComponentData { public float Age; public byte Active; public CarPart Kind; public uint SpawnOrder; }

/// Server/solo side: collision events → DamageHit (encode, then apply the decoded hit) → grid + parts.
/// Clients apply the same DamageHit bytes with DamageApply.ApplyEncoded.
[BurstCompile]
[UpdateInGroup(typeof(AfterPhysicsSystemGroup))]
public partial struct DamageImpactSystem : ISystem
{
    public struct Impact
    {
        public float Impulse;
        public Entity Other;
        public float3 Point, Direction;
    }

    public static bool Stronger(in Impact a, in Impact b)
    {
        if (a.Impulse != b.Impulse) return a.Impulse > b.Impulse;
        if (a.Other.Index != b.Other.Index) return a.Other.Index < b.Other.Index;
        if (a.Other.Version != b.Other.Version) return a.Other.Version < b.Other.Version;
        for (int i = 0; i < 3; i++) if (a.Point[i] != b.Point[i]) return a.Point[i] < b.Point[i];
        for (int i = 0; i < 3; i++) if (a.Direction[i] != b.Direction[i]) return a.Direction[i] < b.Direction[i];
        return false;
    }

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<SimulationSingleton>();
        state.RequireForUpdate<PhysicsWorldSingleton>();
    }

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pwGuard) || pwGuard.PhysicsWorldIndex.Value != 0) return; // not in the ragdoll world clone
        if (state.WorldUnmanaged.IsClient() && !state.WorldUnmanaged.IsServer()) return; // clients apply the server hits (DamageNet)
        state.CompleteDependency();
        var sim = SystemAPI.GetSingleton<SimulationSingleton>().AsSimulation();
        var pw = SystemAPI.GetSingleton<PhysicsWorldSingleton>().PhysicsWorld;
        var damage = SystemAPI.GetComponentLookup<DamageState>();
        var xfs = SystemAPI.GetComponentLookup<LocalTransform>(true);
        var hands = SystemAPI.GetComponentLookup<VehicleHandling>(true);
        var grids = SystemAPI.GetBufferLookup<DeformNode>();
        var hits = SystemAPI.GetBufferLookup<DamageHit>();
        var strongest = new NativeHashMap<Entity, Impact>(math.max(1, pw.NumDynamicBodies), Allocator.Temp);

        foreach (var d in SystemAPI.Query<RefRW<DamageState>>()) if (d.ValueRO.CooldownTicks > 0) d.ValueRW.CooldownTicks--;

        foreach (var ev in sim.CollisionEvents)
        {
            bool a = damage.HasComponent(ev.EntityA) && hands.HasComponent(ev.EntityA) && damage[ev.EntityA].CooldownTicks == 0;
            bool b = damage.HasComponent(ev.EntityB) && hands.HasComponent(ev.EntityB) && damage[ev.EntityB].CooldownTicks == 0;
            if (!a && !b) continue;
            var det = ev.CalculateDetails(ref pw);
            float j = det.EstimatedImpulse;
            if (j < DeformGrid.MinHitImpulse) continue;
            for (int side = 0; side < 2; side++)
            {
                if (side == 0 ? !a : !b) continue;
                Entity car = side == 0 ? ev.EntityA : ev.EntityB;
                var xf = xfs[car];
                float3 pLocal = math.rotate(math.inverse(xf.Rotation), det.AverageContactPointPosition - xf.Position);
                // Physics normal points B to A: dent A along +normal and B along -normal.
                float3 dirLocal = math.rotate(math.inverse(xf.Rotation), DeformGrid.DentDirection(ev.Normal, side == 0));
                var impact = new Impact { Impulse = j, Other = side == 0 ? ev.EntityB : ev.EntityA, Point = pLocal, Direction = dirLocal };
                if (!strongest.TryGetValue(car, out var previous) || Stronger(impact, previous)) strongest[car] = impact;
            }
        }
        foreach (var pair in strongest)
        {
            Entity car = pair.Key;
            var ds = damage[car];
            var h = hands[car];
            var impact = pair.Value;
            ds.HitSeq++;
            var hit = DamageHit.Encode(ds.HitSeq, impact.Point, h.HalfExtents, impact.Direction, impact.Impulse);
            DamageApply.ApplyDecoded(ref ds, grids[car], h.HalfExtents, ref hit);
            ds.CooldownTicks = 6;
            damage[car] = ds;
            hits[car].Add(hit);
        }
        strongest.Dispose();
    }
}

public static class DamageApply
{
    public static byte MergeDetached(byte local, byte authoritative) => (byte)(local | authoritative);

    /// Server calculates detachments; receivers preserve the server's bits and emit only new debris.
    public static void ApplyDecoded(ref DamageState ds, DynamicBuffer<DeformNode> grid, float3 half, ref DamageHit hit, bool fromServer = false)
    {
        hit.Decode(half, out var p, out var dir, out var j);
        DeformGrid.Apply(grid, half, p, dir, j);
        DeformGrid.QuantizeGrid(grid);
        byte was = ds.DetachedMask;
        byte detached = CarParts.ApplyHit(ref ds, half, p, j);
        if (fromServer)
        {
            ds.DetachedMask = MergeDetached(was, hit.Detached);
            hit.Detached = (byte)(hit.Detached & ~was);
        }
        else hit.Detached = detached;
    }
}

/// Spawns detached parts as bodies from the pool (cap + recycle oldest), ages and retires them. Cosmetic: in
/// multiplayer each client spawns its own from the same DamageHit; part bodies are never replicated.
[UpdateInGroup(typeof(AfterPhysicsSystemGroup))]
[UpdateAfter(typeof(DamageImpactSystem))]
public partial struct PartSpawnSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<PartPool>();

    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pwGuard) || pwGuard.PhysicsWorldIndex.Value != 0) return; // not in the ragdoll world clone
        float dt = SystemAPI.Time.DeltaTime;
        var em = state.EntityManager;
        var poolE = SystemAPI.GetSingletonEntity<PartPool>();
        var pool = SystemAPI.GetSingleton<PartPool>();

        // age and retire
        foreach (var (dp, xf, vel, gf) in SystemAPI.Query<RefRW<DetachedPart>, RefRW<LocalTransform>, RefRW<PhysicsVelocity>, RefRW<PhysicsGravityFactor>>())
        {
            if (dp.ValueRO.Active == 0) { vel.ValueRW = default; continue; }
            dp.ValueRW.Age += dt;
            if (dp.ValueRO.Age > pool.Lifetime) { Park(ref dp.ValueRW, ref xf.ValueRW, ref vel.ValueRW, ref pool); gf.ValueRW.Value = 0f; }
        }

        var spawns = new NativeList<(Entity car, CarPart kind)>(Allocator.Temp);
        foreach (var (hits, e) in SystemAPI.Query<DynamicBuffer<DamageHit>>().WithEntityAccess())
        {
            foreach (var h in hits)
                for (int p = 0; p < (int)CarPart.Count; p++)
                    if ((h.Detached & (1 << p)) != 0) spawns.Add((e, (CarPart)p));
            hits.Clear(); // consumed this tick (netcode: the sender keeps its own copy for replication)
        }

        foreach (var (car, kind) in spawns)
        {
            var cxf = em.GetComponentData<LocalTransform>(car);
            var cv = em.GetComponentData<PhysicsVelocity>(car);
            var h = em.GetComponentData<VehicleHandling>(car);
            var entries = em.GetBuffer<PartPoolEntry>(poolE);
            // pick a free entry of this kind, else recycle the oldest active one of this kind
            Entity pick = Entity.Null; uint oldest = uint.MaxValue; Entity oldestE = Entity.Null;
            for (int i = 0; i < entries.Length; i++)
            {
                var dp = em.GetComponentData<DetachedPart>(entries[i].Part);
                if (dp.Kind != PoolKind(kind)) continue;
                if (dp.Active == 0) { pick = entries[i].Part; break; }
                if (dp.SpawnOrder < oldest) { oldest = dp.SpawnOrder; oldestE = entries[i].Part; }
            }
            if (pick == Entity.Null) { pick = oldestE; pool.Recycled++; pool.Active--; }
            if (pick == Entity.Null) continue;
            float3 anchor = CarParts.Anchor(kind, h.HalfExtents);
            float3 pos = cxf.Position + math.rotate(cxf.Rotation, anchor * 1.1f);
            float3 outward = math.normalizesafe(math.rotate(cxf.Rotation, anchor), math.up());
            em.SetComponentData(pick, LocalTransform.FromPositionRotation(pos, cxf.Rotation));
            em.SetComponentData(pick, new PhysicsVelocity { Linear = cv.Linear * 0.7f + outward * 2.5f + math.up() * 1.5f, Angular = new float3(1.5f, 0.5f, -1f) });
            em.SetComponentData(pick, new DetachedPart { Active = 1, Age = 0, Kind = PoolKind(kind), SpawnOrder = (uint)pool.Spawned });
            em.SetComponentData(pick, new PhysicsGravityFactor { Value = 1f });
            pool.Spawned++; pool.Active++;
        }
        SystemAPI.SetSingleton(pool);
    }

    static void Park(ref DetachedPart dp, ref LocalTransform xf, ref PhysicsVelocity v, ref PartPool pool)
    {
        dp.Active = 0; dp.Age = 0;
        xf.Position = new float3(0, -500f - (dp.SpawnOrder % 64) * 3f, 0);
        v = default;
        pool.Active--;
    }

    public static Entity CreatePool(EntityManager em, int capPerKind, float lifetime)
    {
        var e = em.CreateEntity();
        em.AddComponentData(e, new PartPool { Cap = capPerKind * 3, Lifetime = lifetime });
        var buf = em.AddBuffer<PartPoolEntry>(e);
        var tmp = new NativeList<Entity>(Allocator.Temp);
        var owner = em.World.GetOrCreateSystemManaged<VehicleBlobOwner>();
        foreach (var kind in new[] { CarPart.FrontBumper, CarPart.Hood, CarPart.DoorL })
        {
            var mat = Material.Default; mat.Friction = 0.6f; mat.Restitution = 0.1f;
            var col = BoxCollider.Create(new BoxGeometry { Center = 0, Orientation = quaternion.identity, Size = CarParts.Size(kind) * 2f, BevelRadius = 0.01f },
                new CollisionFilter { BelongsTo = VehicleLayers.Part, CollidesWith = VehicleLayers.Static | VehicleLayers.Car | VehicleLayers.Part }, mat);
            owner.Colliders.Add(col);
            for (int i = 0; i < capPerKind; i++)
            {
                var p = em.CreateEntity();
                float3 park = new float3(i * 3f, -500f - (int)kind * 10f, 0);
                em.AddComponentData(p, LocalTransform.FromPosition(park));
                em.AddComponentData(p, new LocalToWorld { Value = float4x4.Translate(park) });
                em.AddComponentData(p, new PhysicsCollider { Value = col });
                em.AddComponentData(p, new PhysicsVelocity());
                em.AddComponentData(p, PhysicsMass.CreateDynamic(col.Value.MassProperties, CarParts.Mass(kind)));
                em.AddComponentData(p, new PhysicsGravityFactor { Value = 0f }); // parked: no gravity, zero velocity
                em.AddComponentData(p, new PhysicsDamping { Linear = 0.05f, Angular = 0.2f });
                em.AddSharedComponent(p, new PhysicsWorldIndex(1)); // cosmetic: the ragdoll world (statics shared); netcode forbids non-ghost dynamics in world 0
                // the three pool kinds serve the five parts: bumper serves both bumpers, door serves both doors
                em.AddComponentData(p, new DetachedPart { Kind = kind, SpawnOrder = 0 });
                tmp.Add(p);
            }
        }
        buf = em.GetBuffer<PartPoolEntry>(e);
        foreach (var p in tmp) buf.Add(new PartPoolEntry { Part = p });
        return e;
    }

    public static CarPart PoolKind(CarPart p) => p == CarPart.RearBumper ? CarPart.FrontBumper : p == CarPart.DoorR ? CarPart.DoorL : p;
}
