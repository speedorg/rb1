using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using Unity.CharacterController;
using Unity.Burst;
using Unity.Jobs;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Client presentation: car models (render components on the ghost itself), traffic rows (analytic pose at the
// interpolation tick), Rukhanka pedestrians for characters (with the ragdoll hand-off) and for pedestrian rows.
// =====================================================================================

/// On a ghost (client): its visual entity, destroyed with the ghost.
public struct VisualOf : ICleanupComponentData { public Entity Visual; }

/// Per-instance tint of a character's skinned mesh (the shader declares _BaseColor hybrid per-instance): who is who.
[MaterialProperty("_BaseColor")]
public struct PedTint : IComponentData { public float4 Value; }

public static class Tints
{
    /// Only a shared look is tinted: gang members (street clothes civilians wear too) get the one gang red. Cops and the
    /// detective wear their own Synty look (PedLooks.Pick) untinted; civilians and players keep the texture.
    public static float4 For(ViceLife.ActorKind k) => k switch
    {
        ViceLife.ActorKind.Gang => new float4(1.4f, 0.35f, 0.35f, 1),
        _ => new float4(1, 1, 1, 1),
    };

    /// Sets the tint on every rendered part of a visual (the prefab root or its linked children).
    public static void Apply(EntityManager em, Entity visual, float4 c)
    {
        if (em.HasBuffer<LinkedEntityGroup>(visual))
        {
            var g = em.GetBuffer<LinkedEntityGroup>(visual).ToNativeArray(Allocator.Temp);
            foreach (var l in g) Set(em, l.Value, c);
        }
        else Set(em, visual, c);
    }
    static void Set(EntityManager em, Entity e, float4 c)
    {
        if (!em.HasComponent<MaterialMeshInfo>(e)) return;
        if (em.HasComponent<PedTint>(e)) em.SetComponentData(e, new PedTint { Value = c });
        else em.AddComponentData(e, new PedTint { Value = c });
    }
}

public static partial class VisualAssets
{
    [NoAutoStaticsCleanup]   // retained render host (materials, mesh): one per Editor session, reused by every Play
    static RenderMeshArray s_Array;
    [NoAutoStaticsCleanup]
    public static readonly Color[] Colors =
    {
        new Color(0.15f, 0.35f, 0.85f), new Color(0.85f, 0.2f, 0.15f), new Color(0.95f, 0.8f, 0.2f), new Color(0.2f, 0.7f, 0.3f),
        new Color(0.85f, 0.85f, 0.88f), new Color(0.12f, 0.12f, 0.14f),
        new Color(0.06f, 0.09f, 0.3f),   // 6: police (GameLoopRules.PoliceColor; car ghosts use Color % 6 otherwise)
        // flat colours: the CarBox stand-in and the dark wreck; Synty cars use Paints
    };

    public static RenderMeshArray Array
    {
        get
        {
            if (s_Array != null && s_Array.MaterialReferences != null) return s_Array; // host survives play sessions unless freed
            var shader = ViceMats.LitShader;
            var mats = new UnityEngine.Material[Colors.Length + 2 + Paints.Length - 1];
            for (int i = 0; i < Colors.Length; i++) { mats[i] = new UnityEngine.Material(shader) { color = Colors[i], name = "Car" + i }; mats[i].SetFloat("_Smoothness", 0.6f); }
            var atlas = Resources.Load<Texture2D>("Vehicles/PolygonPalmCity_01_A");   // Synty Palm City atlas (bike, boat)
            mats[Colors.Length] = new UnityEngine.Material(shader) { name = "VehicleAtlas", mainTexture = atlas };
            if (atlas != null && mats[Colors.Length].HasProperty("_BaseMap")) mats[Colors.Length].SetTexture("_BaseMap", atlas);
            mats[Colors.Length].SetFloat("_Smoothness", 0.3f);
            var city = Resources.Load<Texture2D>("Vehicles/PolygonCity_01_A");   // Synty POLYGON City atlas (cars)
            mats[Colors.Length + 1] = new UnityEngine.Material(shader) { name = "CityCarAtlas", mainTexture = city };
            if (city != null && mats[Colors.Length + 1].HasProperty("_BaseMap")) mats[Colors.Length + 1].SetTexture("_BaseMap", city);
            mats[Colors.Length + 1].SetFloat("_Smoothness", 0.45f);
            for (int p = 1; p < Paints.Length; p++)
            {   // the same atlas with its car-body swatch repainted (one material per paint)
                var tex = PaintAtlas(city, Paints[p]);
                var pm = mats[Colors.Length + 1 + p] = new UnityEngine.Material(mats[Colors.Length + 1]) { name = "CityCarPaint" + p, mainTexture = tex };
                if (pm.HasProperty("_BaseMap")) pm.SetTexture("_BaseMap", tex);
            }
            var bike = VehicleRows.Bike; var boat = VehicleRows.Boat;
            var meshes = new System.Collections.Generic.List<Mesh> { CarMesh(VehicleHandling.ArcadeSedan.HalfExtents),
                ModelMesh("Vehicles/SM_Veh_Motorbike_01", bike.HalfExtents, -bike.WheelY + bike.RestLength + bike.WheelRadius - 0.1f),
                ModelMesh("Vehicles/SM_Veh_Power_Boat_01", boat.HalfExtents, boat.HalfExtents.y) };
            var car = VehicleHandling.ArcadeSedan.HalfExtents;
            foreach (var name in CarModels) meshes.Add(ModelMesh("Vehicles/" + name, car, Lanes.CarRide, fit: true));
            PoliceBar = RoofBar(meshes[CarMeshBase + GameLoopRules.PoliceColor]);
            s_Array = new RenderMeshArray(mats, meshes.ToArray());
            s_Array.Retain(); // the host is freed when its ref count hits 0 (no car rendered yet); keep it for the session
            return s_Array;
        }
    }

    /// Car model ids (= TrafficRow.Color / ViceCar.Color, set once per row on the server and kept through row -> dummy ->
    /// promoted -> demoted): Synty POLYGON City cars; 6 = the patrol car (GameLoopRules.PoliceColor).
    [NoAutoStaticsCleanup]
    public static readonly string[] CarModels =
    {
        "SM_Veh_Car_Sedan_01", "SM_Veh_Car_Small_01", "SM_Veh_Car_Medium_01", "SM_Veh_Car_Muscle_01",
        "SM_Veh_Car_Van_01", "SM_Veh_Car_Taxi_01", "SM_Veh_Car_Police_01",
    };
    const int CarMeshBase = 3;   // mesh array: 0 box, 1 bike, 2 boat, 3.. car models

    /// The model id a car colour byte draws: 6 = police, else colour % 6 (player cars 0..3, traffic rows CarColor(Id)).
    public static int ModelOf(byte color) => color == GameLoopRules.PoliceColor ? GameLoopRules.PoliceColor : color % 6;

    /// Car paints: 0 = the pack's blue; the rest repaint the atlas swatch the civilian car bodies use (taxi and police keep
    /// their own body colours). Paint of a colour byte = (color / 6) % Paints.Length.
    [NoAutoStaticsCleanup]
    public static readonly Color[] Paints =
    {
        new Color(0.21f, 0.31f, 0.52f), new Color(0.62f, 0.1f, 0.1f), new Color(0.1f, 0.1f, 0.11f), new Color(0.86f, 0.86f, 0.84f),
        new Color(0.55f, 0.57f, 0.6f), new Color(0.16f, 0.36f, 0.2f), new Color(0.85f, 0.65f, 0.15f), new Color(0.38f, 0.12f, 0.2f),
    };

    /// The paint a colour byte shows (0 for taxi and police).
    public static int PaintOf(byte color) { int m = ModelOf(color); return m == 5 || m == GameLoopRules.PoliceColor ? 0 : (color / 6) % Paints.Length; }

    /// A car colour byte for a traffic row / spawned car: 6 models x 8 paints, never the police byte (6).
    public static byte CarColor(int id) { int b = (int)((uint)id % (uint)(6 * Paints.Length)); return (byte)(b == GameLoopRules.PoliceColor ? 6 * Paints.Length : b); }

    /// The car-body swatch of PolygonCity_01_A (pixels, bottom-up) and its colour.
    static readonly RectInt k_Swatch = new RectInt(410, 60, 60, 50);

    /// A copy of the city atlas whose body swatch is repainted (shading kept as a brightness ratio).
    public static Texture2D PaintAtlas(Texture2D src, Color paint, bool keepReadable = false)
    {
        if (src == null || !src.isReadable) { Debug.LogWarning("[Vice] car atlas not readable: one paint"); return src; }
        var px = src.GetPixels32();
        var b = Paints[0]; float lb = b.r * 0.3f + b.g * 0.59f + b.b * 0.11f;
        int n = 0;
        for (int y = k_Swatch.yMin; y < k_Swatch.yMax; y++)
            for (int x = k_Swatch.xMin; x < k_Swatch.xMax; x++)
            {
                int i = y * src.width + x; Color c = px[i];
                if (c.b < c.r + 0.2f || c.b < c.g + 0.12f) continue;   // the swatch's blues (a gradient), not its grey / white neighbours
                float k = (c.r * 0.3f + c.g * 0.59f + c.b * 0.11f) / lb;
                px[i] = new Color(Mathf.Clamp01(paint.r * k), Mathf.Clamp01(paint.g * k), Mathf.Clamp01(paint.b * k), 1f); n++;
            }
        var t = new Texture2D(src.width, src.height, TextureFormat.RGBA32, true) { name = "CityCarPaint", wrapMode = src.wrapMode, filterMode = src.filterMode };
        t.SetPixels32(px); t.Apply(true, !keepReadable);
        if (n == 0) Debug.LogWarning("[Vice] car atlas: body swatch not found");
        return t;
    }

    /// Render indices of a car: its model with the city atlas in its paint.
    public static MaterialMeshInfo CarInfo(byte color) => MaterialMeshInfo.FromRenderMeshArrayIndices(Colors.Length + 1 + PaintOf(color), CarMeshBase + ModelOf(color));

    /// The mesh a car with this colour byte draws (tests, the car_model beat).
    public static Mesh CarModelMesh(byte color) => Array.MeshReferences[MeshIndex(CarInfo(color))].Value;

    /// Index in the render mesh array (-1: a runtime-registered mesh, not the array).
    public static int MeshIndex(in MaterialMeshInfo mmi) => mmi.Mesh < 0 ? MaterialMeshInfo.StaticIndexToArrayIndex(mmi.Mesh) : -1;

    /// The model id a rendered car shows (-1: not a car model), from its MaterialMeshInfo.
    public static int ShownModel(in MaterialMeshInfo mmi)
    {
        int m = MeshIndex(mmi) - CarMeshBase;
        return m >= 0 && m < CarModels.Length ? m : -1;
    }

    /// Patrol car light bar on the police model's roof (chassis space): centre and size.
    [NoAutoStaticsCleanup]
    public static (Vector3 center, Vector3 size) PoliceBar = (new Vector3(0, 0.85f, -0.2f), new Vector3(1.2f, 0.12f, 0.25f));

    /// The top 12 cm of a model (the light bar on the police car's roof).
    static (Vector3, Vector3) RoofBar(Mesh m)
    {
        float top = m.bounds.max.y;
        var lo = new Vector3(float.MaxValue, top - 0.12f, float.MaxValue); var hi = new Vector3(float.MinValue, top, float.MinValue);
        foreach (var p in m.vertices) if (p.y >= top - 0.12f) { lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
        if (hi.x < lo.x) return PoliceBar;
        return ((lo + hi) * 0.5f, hi - lo + new Vector3(0.04f, 0.04f, 0.04f));   // a little over the model's bar so the flash shows
    }

    /// Body box + cabin box, centred on the chassis box centre.
    static Mesh CarMesh(float3 h)
    {
        var v = new System.Collections.Generic.List<Vector3>();
        var n = new System.Collections.Generic.List<Vector3>();
        var t = new System.Collections.Generic.List<int>();
        void Box(Vector3 c, Vector3 e)
        {
            Vector3[] dirs = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
            foreach (var d in dirs)
            {
                Vector3 a = d.x != 0 ? Vector3.up : Vector3.right;
                Vector3 b = Vector3.Cross(d, a);
                int i0 = v.Count;
                Vector3 center = c + Vector3.Scale(d, e);
                Vector3 ea = Vector3.Scale(a, e), eb = Vector3.Scale(b, e);
                v.Add(center - ea - eb); v.Add(center + ea - eb); v.Add(center + ea + eb); v.Add(center - ea + eb);
                for (int k = 0; k < 4; k++) n.Add(d);
                t.AddRange(new[] { i0, i0 + 2, i0 + 1, i0, i0 + 3, i0 + 2 });
            }
        }
        Box(new Vector3(0, -0.1f, 0), new Vector3(h.x, h.y - 0.1f, h.z));
        Box(new Vector3(0, h.y + 0.2f, -0.3f), new Vector3(h.x * 0.85f, 0.35f, h.z * 0.5f));
        var m = new Mesh { name = "CarBox" };
        m.SetVertices(v); m.SetNormals(n); m.SetTriangles(t, 0);
        // winding check: flip if a face points inward
        m.RecalculateBounds();
        return m;
    }

    /// A pack model (all its mesh parts in one mesh, one atlas material), centred on the chassis box: x / z on the box
    /// centre, the model's lowest point groundBelow under it (bike: wheels on the ground; boat: keel at the box bottom).
    /// No model: a plain box of the chassis. fit (cars): one uniform scale that makes the model as long as the chassis box,
    /// wheels on the ground (the pack's proportions kept: a sedan stays ~1.4 m tall over the 0.9 m collider box; the earlier
    /// per-axis fit squashed every car to ~1 m, DECISIONS "Synty cars keep their proportions").
    static Mesh ModelMesh(string res, float3 half, float groundBelow, bool fit = false)
    {
        var go = Resources.Load<GameObject>(res);
        var parts = go != null ? go.GetComponentsInChildren<MeshFilter>(true) : System.Array.Empty<MeshFilter>();
        var combine = new System.Collections.Generic.List<CombineInstance>();
        foreach (var mf in parts)
        {
            if (mf.sharedMesh == null || !mf.sharedMesh.isReadable) continue;
            var toRoot = go.transform.worldToLocalMatrix * mf.transform.localToWorldMatrix;
            for (int sm = 0; sm < mf.sharedMesh.subMeshCount; sm++) combine.Add(new CombineInstance { mesh = mf.sharedMesh, subMeshIndex = sm, transform = toRoot });
        }
        if (combine.Count == 0) { Debug.LogWarning($"[Vice] vehicle model {res} missing or unreadable: box stand-in"); return CarMesh(half); }
        var m = new Mesh { name = res, indexFormat = IndexFormat.UInt32 };
        m.CombineMeshes(combine.ToArray(), true, true);
        var b = m.bounds;
        var v = m.vertices;
        float k = b.size.z > 2.7f * half.z ? 2.3f * half.z / b.size.z : 1f;   // a model much longer than the hull: shrink to ~1.15x the box
        if (fit) k = 2f * half.z / b.size.z;   // as long as the chassis box
        var s = new Vector3(k, k, k);
        var shift = new Vector3(-b.center.x * s.x, -groundBelow - b.min.y * s.y, -b.center.z * s.z);
        for (int i = 0; i < v.Length; i++) v[i] = Vector3.Scale(v[i], s) + shift;
        m.vertices = v;
        m.RecalculateBounds();
        Debug.Log($"[Vice] vehicle model {res}: {combine.Count} parts, size {b.size}, scale {s}, box {2f * half}");
        return m;
    }

    /// Bike / boat ghosts: their pack model with the atlas material (last material).
    public static void AddTypeRender(EntityManager em, Entity e, byte type)
    {
        if (!CanRender) return;
        var desc = new RenderMeshDescription(ShadowCastingMode.On, true);
        RenderMeshUtility.AddComponents(e, em, desc, Array, MaterialMeshInfo.FromRenderMeshArrayIndices(Colors.Length, type == VehicleType.Boat ? 2 : 1));
    }

    /// False in -nographics players (headless server, bots, replay check): no shaders load there, so nothing renders.
    public static bool CanRender => SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null;

    /// A car (player car, promoted traffic, traffic row / dummy): the model of its colour byte (ModelOf).
    public static void AddCarRender(EntityManager em, Entity e, byte color)
    {
        if (!CanRender) return;
        var desc = new RenderMeshDescription(ShadowCastingMode.On, true);
        RenderMeshUtility.AddComponents(e, em, desc, Array, CarInfo(color));
    }
}

/// Client: render components on car ghosts and traffic rows; rows follow their lane at the interpolation tick.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup), OrderFirst = true)]
public partial class VehicleVisualSystem : SystemBase
{
    protected override void OnUpdate()
    {
        var em = EntityManager;
        var cars = SystemAPI.QueryBuilder().WithAll<ViceCar, LocalTransform>().WithNone<MaterialMeshInfo>().Build().ToEntityArray(Allocator.Temp);
        foreach (var e in cars)
        {
            byte type = em.HasComponent<VehicleKind>(e) ? em.GetComponentData<VehicleKind>(e).Type : VehicleType.Car;
            if (type != VehicleType.Car) VisualAssets.AddTypeRender(em, e, type);
            else VisualAssets.AddCarRender(em, e, em.GetComponentData<ViceCar>(e).Color);
        }
        var rows = SystemAPI.QueryBuilder().WithAll<TrafficRow>().WithNone<MaterialMeshInfo>().Build().ToEntityArray(Allocator.Temp);
        foreach (var e in rows)
        {
            if (!em.HasComponent<LocalTransform>(e)) em.AddComponentData(e, LocalTransform.Identity);
            if (!em.HasComponent<LocalToWorld>(e)) em.AddComponentData(e, new LocalToWorld { Value = float4x4.identity });
            VisualAssets.AddCarRender(em, e, em.GetComponentData<TrafficRow>(e).Color);   // same model as its promoted car
        }
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt)) return;
        bool host = World.IsServer();
        var tick = host ? nt.ServerTick : nt.InterpolationTick;
        if (!tick.IsValid) return;
        float ft = tick.TickIndexForValidTick + (host ? nt.ServerTickFraction : nt.InterpolationTickFraction) - 1f;
        if (!SystemAPI.TryGetSingleton<LaneGraphRef>(out var graph)) return;
        Dependency = new CarRowPoseJob { G = graph.Value, Ft = ft }.ScheduleParallel(Dependency);   // every row, off the main thread
    }

    [BurstCompile]
    [WithNone(typeof(LaneBody))]
    partial struct CarRowPoseJob : IJobEntity
    {
        public BlobAssetReference<LaneGraph> G;
        public float Ft;
        void Execute(in TrafficRow r, ref LocalTransform xf, ref LocalToWorld ltw)
        {
            TrafficGraph.CarPose(ref G.Value, r, Ft, out var p, out var q, out _);
            xf = LocalTransform.FromPositionRotation(p, q);
            ltw.Value = float4x4.TRS(p, q, 1);
        }
    }
}

/// Client: one Rukhanka pedestrian per character ghost (players, full pedestrians) and per pedestrian row.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(RagdollTickGroup))]
[UpdateBefore(typeof(Rukhanka.RukhankaAnimationSystemGroup))]
public partial class CharacterVisualSystem : SystemBase
{
    /// Pedestrian rows farther than this from every viewer have no visual (agent default 2026-12-08: GTA-like ped draw
    /// distance; rows drop theirs past RowVisualRadius * 1.15 so a row on the edge does not flicker).
    public const float RowVisualRadius = 150f;
    const int RowSpawnsPerFrame = 48;   // structural changes per frame when a crowd comes into range (no spike on teleports)
    EntityQuery m_RowsBare, m_RowsShown;

    protected override void OnCreate()
    {
        RequireForUpdate<PedSpawner>();
        m_RowsBare = SystemAPI.QueryBuilder().WithAll<PedRow>().WithNone<VisualOf>().Build();
        m_RowsShown = SystemAPI.QueryBuilder().WithAll<PedRow, VisualOf>().Build();
    }

    static float3 RowPos(in PedRow rr, float ft)
    {
        float s = rr.S0 + rr.Speed * (ft - rr.Tick0) / Lanes.TickRate;
        Lanes.PedPose(rr.Block, s, out var p, out _);
        return p;
    }

    static bool Near(NativeArray<float3> viewers, float3 p, float r)
    {
        for (int i = 0; i < viewers.Length; i++) if (math.distancesq(viewers[i].xz, p.xz) < r * r) return true;
        return false;
    }

    [BurstCompile]
    [WithNone(typeof(VisualOf))]
    partial struct RowVisualPickJob : IJobEntity
    {
        [ReadOnly] public NativeArray<float3> Viewers;
        public float Ft;
        public NativeQueue<Entity>.ParallelWriter Add;
        void Execute(Entity e, in PedRow r) { if (Near(Viewers, RowPos(r, Ft), RowVisualRadius)) Add.Enqueue(e); }
    }

    [BurstCompile]
    partial struct RowVisualDropJob : IJobEntity
    {
        [ReadOnly] public NativeArray<float3> Viewers;
        public float Ft;
        public NativeQueue<Entity>.ParallelWriter Drop;
        void Execute(Entity e, in PedRow r, in VisualOf v) { if (!Near(Viewers, RowPos(r, Ft), RowVisualRadius * 1.15f)) Drop.Enqueue(e); }
    }

    [BurstCompile]
    partial struct RowPoseJob : IJobEntity
    {
        public float Ft;
        [NativeDisableParallelForRestriction] public ComponentLookup<LocalTransform> Xf;
        [NativeDisableParallelForRestriction] public ComponentLookup<PedAnim> Anim;
        void Execute(in PedRow rr, in VisualOf vis)
        {
            if (!Xf.HasComponent(vis.Visual)) return;
            float s = rr.S0 + rr.Speed * (Ft - rr.Tick0) / Lanes.TickRate;
            Lanes.PedPose(rr.Block, s, out var p, out var f);
            Xf[vis.Visual] = LocalTransform.FromPositionRotation(p, quaternion.LookRotationSafe(rr.Speed < 0 ? -f : f, math.up()));
            var a = Anim[vis.Visual];
            a.Speed = math.abs(rr.Speed) / 1.4f;
            Anim[vis.Visual] = a;
        }
    }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        var sp = SystemAPI.GetSingleton<PedSpawner>();

        // cleanup: ghost gone -> guns gone
        var gunsGone = SystemAPI.QueryBuilder().WithAll<GunVisuals>().WithNone<RagdollCharacter>().Build().ToEntityArray(Allocator.Temp);
        foreach (var e in gunsGone)
        {
            var g = em.GetComponentData<GunVisuals>(e);
            foreach (var x in new[] { g.Pistol, g.Rifle, g.Launcher }) if (x != Entity.Null && em.Exists(x)) em.DestroyEntity(x);
            em.RemoveComponent<GunVisuals>(e);
        }
        // cleanup: ghost gone -> visual gone
        var gone = SystemAPI.QueryBuilder().WithAll<VisualOf>().WithNone<RagdollCharacter, PedRow>().Build().ToEntityArray(Allocator.Temp);
        foreach (var e in gone)
        {
            var v = em.GetComponentData<VisualOf>(e).Visual;
            if (em.Exists(v)) em.DestroyEntity(v);
            em.RemoveComponent<VisualOf>(e);
        }

        // new characters: a near pedestrian (CPU skinning, so the ragdoll hand-off can write bones)
        var chars = SystemAPI.QueryBuilder().WithAll<RagdollCharacter, LocalTransform, ThirdPersonCharacterControl>().WithNone<VisualOf>().Build().ToEntityArray(Allocator.Temp);
        using var looks = PedLooks.Table(em);   // Synty ped looks (Art/Looks): the look follows the ped's Look byte, row or full
        foreach (var ch in chars)
        {
            bool player = em.HasComponent<PlayerTag>(ch) && sp.Player != Entity.Null;
            var ped = em.Instantiate(player ? sp.Player : PedLooks.Prefab(em, looks, ch, sp.Ped));
            em.SetComponentData(ped, new PedAnim { ClipA = PedClip.Idle, Mode = 0, Speed = 1, Lod = PedLod.Near, Time = 0.1f });
            if (player)
            {
                em.AddComponentData(ped, new PlayerAnim { Active = 1, Grounded = 1 });
                Entity Gun(Entity prefab) => prefab != Entity.Null ? em.Instantiate(prefab) : Entity.Null;
                em.AddComponentData(ch, new GunVisuals { Pistol = Gun(sp.GunPistol), Rifle = Gun(sp.GunRifle), Launcher = Gun(sp.GunLauncher), Owner = ch });
            }
            if (em.HasComponent<Rukhanka.GPUAnimationEngineTag>(ped)) em.SetComponentEnabled<Rukhanka.GPUAnimationEngineTag>(ped, false);
            em.AddComponentData(ch, new VisualOf { Visual = ped });
            em.AddComponentData(ch, new HandoffLink { Ped = ped });
            Tints.Apply(em, ped, Tints.For(PedLooks.KindOf(em, ch)));
            if (!em.HasBuffer<AnimBodyTarget>(ch)) em.AddBuffer<AnimBodyTarget>(ch);
            if (!em.HasComponent<HandoffDisplay>(ch)) em.AddComponentData(ch, new HandoffDisplay());
        }
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt)) return;
        bool host = World.IsServer();
        var tick = host ? nt.ServerTick : nt.InterpolationTick;
        if (tick.IsValid)
        {
            float ft = tick.TickIndexForValidTick + (host ? nt.ServerTickFraction : nt.InterpolationTickFraction) - 1f;
            // pedestrian rows: a Rukhanka visual only within RowVisualRadius of a viewer (the city's far rows are not
            // animated or posed at all; the main thread cost grew with the city's total rows before, Deck 2026-12-08)
            // local views only (a host's StreamViewer buffer holds every remote player too): own players / their cars,
            // plus a split-screen second view
            var viewers = new NativeList<float3>(4, Allocator.TempJob);
            foreach (var (pxf, seat, pe) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<PlayerSeat>>().WithAll<PlayerTag>().WithEntityAccess())
            {
                if (!SystemAPI.HasComponent<GhostOwnerIsLocal>(pe) || !SystemAPI.IsComponentEnabled<GhostOwnerIsLocal>(pe)) continue;
                var car = seat.ValueRO.Car;
                viewers.Add(car != Entity.Null && SystemAPI.HasComponent<LocalTransform>(car) ? SystemAPI.GetComponent<LocalTransform>(car).Position : pxf.ValueRO.Position);
            }
            if (StreamViewerSystem.Extra.w > 0) viewers.Add(StreamViewerSystem.Extra.xyz);
            var add = new NativeQueue<Entity>(Allocator.TempJob);
            var drop = new NativeQueue<Entity>(Allocator.TempJob);
            new RowVisualPickJob { Viewers = viewers.AsArray(), Ft = ft, Add = add.AsParallelWriter() }.ScheduleParallel(m_RowsBare, Dependency).Complete();
            new RowVisualDropJob { Viewers = viewers.AsArray(), Ft = ft, Drop = drop.AsParallelWriter() }.ScheduleParallel(m_RowsShown, Dependency).Complete();
            for (int n = 0; n < RowSpawnsPerFrame && add.TryDequeue(out var r); n++)
            {
                var ped = em.Instantiate(PedLooks.Prefab(em, looks, r, sp.Ped));
                em.SetComponentData(ped, new PedAnim { ClipA = PedClip.Walk, Mode = 0, Speed = 1, Lod = PedLod.Mid, Time = (r.Index % 17) / 17f });
                em.AddComponentData(r, new VisualOf { Visual = ped });
            }
            while (drop.TryDequeue(out var r))
            {
                var v = em.GetComponentData<VisualOf>(r).Visual;
                if (em.Exists(v)) em.DestroyEntity(v);
                em.RemoveComponent<VisualOf>(r);
            }
            add.Dispose(); drop.Dispose(); viewers.Dispose();
        }

        // characters: root on the capsule, clip by speed; get-up clip aligned to the lying ragdoll
        float pnow = 0, inow = 0;
        if (nt.ServerTick.IsValid) pnow = nt.ServerTick.TickIndexForValidTick + nt.ServerTickFraction - 1f;
        if (host) inow = pnow;
        else if (nt.InterpolationTick.IsValid) inow = nt.InterpolationTick.TickIndexForValidTick + nt.InterpolationTickFraction - 1f;
        SystemAPI.TryGetSingleton<MeleeConfig>(out var melee);
        var q2 = SystemAPI.QueryBuilder().WithAll<RagdollCharacter, HandoffLink, LocalTransform, HandoffDisplay>().Build().ToEntityArray(Allocator.Temp);
        s_Dt = SystemAPI.Time.DeltaTime;
        foreach (var ch in q2) Drive(em, ch, melee, pnow, inow);
        SweepChutes(em);
        // row visuals last: the job runs after every main-thread EntityManager access above
        if (tick.IsValid)
        {
            float ft = tick.TickIndexForValidTick + (host ? nt.ServerTickFraction : nt.InterpolationTickFraction) - 1f;
            Dependency = new RowPoseJob { Ft = ft, Xf = SystemAPI.GetComponentLookup<LocalTransform>(), Anim = SystemAPI.GetComponentLookup<PedAnim>() }.ScheduleParallel(m_RowsShown, Dependency);
        }
    }

    /// Melee clip for the character's attack / dodge / stun / block state; false = normal locomotion.
    static bool MeleeClip(EntityManager em, Entity ch, ref MeleeBlob m, float now, ref PedAnim a)
    {
        if (!em.HasComponent<PlayerTag>(ch) && em.HasComponent<ThirdPersonCharacterControl>(ch) && em.GetComponentData<ThirdPersonCharacterControl>(ch).Act == CharAct.TakenDown) { Loop(ref a, PedClip.Stun); return true; }   // ped takedown victim (no paired ped clip yet)
        if (em.HasComponent<MeleeActor>(ch))
        {
            var act = em.GetComponentData<MeleeActor>(ch);
            if (act.Move != 0)
            {
                ref var d = ref m.Attacks[act.Move];
                float el = now - act.Start;
                if (el >= -1f && el < d.Total)
                {
                    el = math.max(el, 0f);
                    float t = el < d.Startup ? el / d.Startup * d.ClipHit : d.ClipHit + (el - d.Startup) / (d.Active + d.Recovery) * (1f - d.ClipHit);
                    a = new PedAnim { ClipA = d.Clip, Mode = 1, Time = t, Speed = 0, Lod = PedLod.Near };
                    return true;
                }
            }
            if (act.Stance == MeleeStance.Dodge)
            {
                float el = now - act.StanceStart;
                if (el >= 0 && el < m.DodgeTicks) { a = new PedAnim { ClipA = PedClip.Dodge, Mode = 1, Time = el / m.DodgeTicks, Speed = 0, Lod = PedLod.Near }; return true; }
            }
        }
        if (em.HasComponent<MeleeBody>(ch))
        {
            var b = em.GetComponentData<MeleeBody>(ch);
            if (now < b.StunUntil && b.StunTier == 255) { Loop(ref a, PedClip.BlockHit); return true; }
            if (now < b.StunUntil && b.StunTier == HitTier.Stagger) { Loop(ref a, PedClip.Stun); return true; }
        }
        if (em.HasComponent<MeleeActor>(ch) && em.GetComponentData<MeleeActor>(ch).Stance == MeleeStance.Block) { Loop(ref a, PedClip.Block); return true; }
        return false;
    }

    [AutoStaticsCleanup]
    static readonly System.Collections.Generic.Dictionary<Entity, UnityEngine.GameObject> s_Chutes = new();

    [AutoStaticsCleanup]
    static readonly System.Collections.Generic.List<Entity> s_Gone = new();
    static void SweepChutes(EntityManager em)
    {   // characters that despawned under an open canopy (Sol slice-13)
        s_Gone.Clear();
        foreach (var kv in s_Chutes) if (!em.Exists(kv.Key) || kv.Value == null) s_Gone.Add(kv.Key);
        foreach (var e in s_Gone) { if (s_Chutes[e] != null) UnityEngine.Object.Destroy(s_Chutes[e]); s_Chutes.Remove(e); }
    }

    /// A plain canopy above a player under an open parachute (slice 12; placeholder for the Invector vParachute model).
    static void Chute(Entity ch, bool open, LocalTransform root)
    {
        s_Chutes.TryGetValue(ch, out var go);
        if (!open) { if (go != null) { UnityEngine.Object.Destroy(go); s_Chutes.Remove(ch); } return; }
        if (go == null)
        {
            go = UnityEngine.GameObject.CreatePrimitive(UnityEngine.PrimitiveType.Cube);
            go.name = "Parachute";
            UnityEngine.Object.Destroy(go.GetComponent<UnityEngine.Collider>());
            go.transform.localScale = new UnityEngine.Vector3(4.2f, 0.25f, 1.8f);
            go.GetComponent<UnityEngine.MeshRenderer>().sharedMaterial = ViceMats.Lit(new UnityEngine.Color(0.9f, 0.35f, 0.1f, 1f));
            s_Chutes[ch] = go;
        }
        go.transform.SetPositionAndRotation(root.Position + math.rotate(root.Rotation, new float3(0, 4.2f, -0.2f)), root.Rotation);
    }

    static void Loop(ref PedAnim a, byte clip)
    {
        if (a.ClipA != clip || a.Mode != 0) a = new PedAnim { ClipA = clip, Mode = 0, Speed = 1, Lod = PedLod.Near, Time = 0 };
    }

    [AutoStaticsCleanup]
    static float s_Dt;

    static void Drive(EntityManager em, Entity ch, MeleeConfig melee, float pnow, float inow)
    {
        {
            var pe = em.GetComponentData<HandoffLink>(ch).Ped;
            if (em.Exists(pe) && em.HasComponent<PlayerAnim>(pe)) { var pa0 = em.GetComponentData<PlayerAnim>(pe); pa0.Active = 0; em.SetComponentData(pe, pa0); }
        }
        var rc = em.GetComponentData<RagdollCharacter>(ch);
        var cap = em.GetComponentData<LocalTransform>(ch);
        var pedE = em.GetComponentData<HandoffLink>(ch).Ped;
        if (!em.Exists(pedE)) return;
        var a = em.GetComponentData<PedAnim>(pedE);
        var disp = em.GetComponentData<HandoffDisplay>(ch);
        var root = LocalTransform.FromPositionRotation(cap.Position, cap.Rotation);
        bool seated = em.HasComponent<ThirdPersonCharacterControl>(ch) && em.GetComponentData<ThirdPersonCharacterControl>(ch).Seated != 0;
        if (seated)
        {
            root.Position = new float3(0, -1000, 0); // in a car: not shown
        }
        else if (rc.State == RagdollState.GetUp && rc.Rig != Entity.Null)
        {
            bool prone = rc.Prone != 0;
            byte clip = (byte)(prone ? PedClip.GetUpProne : PedClip.GetUpSupine);
            if (a.ClipA != clip || a.Mode != 1) { a = new PedAnim { ClipA = clip, Mode = 1, Time = 0, Speed = 0, Lod = PedLod.Near }; disp.RootAligned = 0; disp.HipsRig0 = 0; }
            if (disp.RootAligned == 0 && disp.HipsRig0.y != 0)
            {
                var bodies = em.GetBuffer<RigBody>(rc.Rig);
                var px = em.GetComponentData<LocalTransform>(bodies[RigDef.Pelvis].Body);
                var hx = em.GetComponentData<LocalTransform>(bodies[RigDef.Head].Body);
                float3 headRag = hx.Position - px.Position; headRag.y = 0;
                float3 headClip = disp.HeadRig0 - disp.HipsRig0; headClip.y = 0;
                float yaw = math.atan2(headRag.x, headRag.z) - math.atan2(headClip.x, headClip.z);
                var rot = quaternion.RotateY(yaw);
                var hips0 = disp.HipsRig0;
                var pos = px.Position - math.rotate(rot, new float3(hips0.x, 0, hips0.z));
                pos.y = cap.Position.y;
                disp.Root = new RigidTransform(rot, pos);
                disp.RootAligned = 1;
                a.Speed = 1;
            }
            root = disp.RootAligned != 0 ? LocalTransform.FromPositionRotation(disp.Root.pos, disp.Root.rot) : em.GetComponentData<LocalTransform>(pedE);
        }
        else
        {
            if (melee.Blob.IsCreated && MeleeClip(em, ch, ref melee.Blob.Value, em.HasComponent<PredictedGhost>(ch) ? pnow : inow, ref a))
            {
                disp.RootAligned = 0;
                em.SetComponentData(pedE, a);
                em.SetComponentData(pedE, root);
                em.SetComponentData(ch, disp);
                return;
            }
            float3 v = em.HasComponent<KinematicCharacterBody>(ch) ? em.GetComponentData<KinematicCharacterBody>(ch).RelativeVelocity : 0;
            float sp = math.length(v.xz);
            if (em.HasComponent<PlayerAnim>(pedE) && em.HasComponent<Gun>(ch))
            {
                // player: locomotion blend + gun layer (PlayerAnimSystem); PedAnim stays on idle underneath
                var pa = em.GetComponentData<PlayerAnim>(pedE);
                var g = em.GetComponentData<Gun>(ch);
                float dtv = s_Dt;
                float now = em.HasComponent<PredictedGhost>(ch) ? pnow : inow;
                var inv = math.inverse(cap.Rotation);
                float3 lv = math.rotate(inv, new float3(v.x, 0, v.z));
                pa.Vel = math.lerp(pa.Vel, lv.xz, 1f - math.exp(-12f * dtv));
                byte gr = (byte)(em.GetComponentData<KinematicCharacterBody>(ch).IsGrounded ? 1 : 0);
                if (pa.Grounded != 0 && gr == 0) pa.Phase = 0;   // take-off: the jump / fall clip starts at its beginning
                pa.Grounded = gr;
                pa.Slot = g.Slot;
                var ctl0 = em.GetComponentData<ThirdPersonCharacterControl>(ch);
                bool ledge = ctl0.Hang != 0 || ctl0.Act == CharAct.PullUp || ctl0.Ladder != 0 || ctl0.Act == CharAct.LadderOn || ctl0.Act == CharAct.LadderOff || ctl0.Swim != 0 || ctl0.Para == 1 || ctl0.Zip != 0 || ctl0.Climb != 0 || ctl0.Push != 0;
                bool armed = g.Slot != GunSlot.Fists && !ledge;              // both hands on the ledge: no gun layer
                // layered moves (AbilityTable layer rows): the throw, else a reload, over the upper body
                uint tt = AbilityDefs.Layer(LayerAct.Throw).Ticks;
                pa.LayerClip = 0;
                if (g.ThrowTick != 0 && now >= g.ThrowTick && now - g.ThrowTick < tt && !ledge) { pa.LayerClip = PlayerClip.Throw; pa.LayerT = (now - g.ThrowTick) / tt; }
                else if (g.ReloadUntil != 0 && armed && now < g.ReloadUntil)
                {
                    byte la = g.Slot == GunSlot.Pistol ? LayerAct.ReloadPistol : g.Slot == GunSlot.Rifle ? LayerAct.ReloadRifle : LayerAct.ReloadLauncher;
                    float rt = math.max(1f, AbilityDefs.Layer(la).Ticks);
                    pa.LayerClip = g.Slot == GunSlot.Pistol ? PlayerClip.ReloadPistol : g.Slot == GunSlot.Rifle ? PlayerClip.ReloadRifle : PlayerClip.ReloadLauncher;
                    pa.LayerT = 1f - (g.ReloadUntil - now) / rt;
                }
                bool aimPose = armed && pa.LayerClip == 0 && (g.Aiming != 0 || now - g.LastShotTick < 40f || g.View != ViewMode.Third);
                pa.UpperW = math.lerp(pa.UpperW, armed ? 1f : 0f, 1f - math.exp(-10f * dtv));
                pa.AimW = math.lerp(pa.AimW, aimPose ? 1f : 0f, 1f - math.exp(-14f * dtv));
                pa.Pitch = math.lerp(pa.Pitch, aimPose ? g.AimPitch : 0f, 1f - math.exp(-14f * dtv));
                var ctl = em.GetComponentData<ThirdPersonCharacterControl>(ch);
                bool crouched = ctl.Crouched != 0;
                pa.VelY = v.y;
                byte ac = ctl.Act == CharAct.Roll ? PlayerClip.Roll : ctl.Act == CharAct.LandRoll ? PlayerClip.RollFall : ctl.Act == CharAct.HardLand ? PlayerClip.CrouchIdle : ctl.Act == CharAct.Vault ? PlayerClip.Vault
                    : ctl.Act == CharAct.CarOut ? (ctl.SeatSide == 1 ? PlayerClip.CarExitR : PlayerClip.CarExit) : ctl.Act == CharAct.PullUp ? (ctl.ActLen == 1 ? PlayerClip.ClimbFromWater : PlayerClip.PullUp)
                    : ctl.Act == CharAct.HangIn ? (ctl.ActLen == 1 ? PlayerClip.DropStart : PlayerClip.HangStart)
                    : ctl.Act == CharAct.LadderOn ? (ctl.ActLen == 1 ? PlayerClip.LadderTopOn : PlayerClip.LadderOn)
                    : ctl.Act == CharAct.LadderOff ? PlayerClip.LadderOff
                    : ctl.Act == CharAct.Takedown ? PlayerClip.TakedownA : ctl.Act == CharAct.TakenDown ? PlayerClip.TakedownV
                    : ctl.Act == CharAct.Pickup ? PlayerClip.Pickup : ctl.Act == CharAct.Slide ? PlayerClip.CrouchIdle
                    : ctl.Act == CharAct.HangShift ? (ctl.ActLen == 2 ? PlayerClip.TransferLeft : ctl.ActLen == 3 ? PlayerClip.TransferRight : PlayerClip.TransferUp) : (byte)0;
                float k = now - ctl.ActTick;
                pa.ActT = ac != 0 ? k / math.max(1f, CharAct.TicksOf(ctl)) : 0f;
                pa.ActDur = CharAct.TicksOf(ctl) / 60f;
                uint jk = ctl.Act == CharAct.CarIn && ctl.ActLen >= 1 ? CharAct.JackTicks : 0u;
                if (ctl.Act == CharAct.CarIn && k >= CharAct.CarAlignTicks + jk)
                {   // the door walk shows as locomotion; (the kick-out;) then the enter clip over the rest
                    ac = ctl.SeatSide == 1 ? PlayerClip.CarEnterR : PlayerClip.CarEnter;
                    pa.ActT = (k - CharAct.CarAlignTicks - jk) / (float)(CharAct.CarInTicks - CharAct.CarAlignTicks);
                    pa.ActDur = (CharAct.CarInTicks - CharAct.CarAlignTicks) / 60f;
                }
                else if (ctl.Ladder != 0 && ac == 0)
                {   // climbing: the hand-over-hand clip by height (one rung step per clip, alternating hands), no timer
                    float rung = cap.Position.y / CharAct.LadderRung;
                    int ri = (int)math.floor(rung);
                    ac = (ri & 1) == 0 ? PlayerClip.LadderL : PlayerClip.LadderR;
                    pa.ActT = rung - ri;
                    pa.ActDur = 0.42f;
                }
                else if ((ctl.Act == CharAct.CarIn && jk != 0 && k >= CharAct.CarAlignTicks) || ctl.Act == CharAct.Jacked)
                {   // car jack (slice 9): the kick-out pair over JackTicks from the door
                    ac = ctl.Act == CharAct.Jacked ? PlayerClip.GetKickedOut : PlayerClip.KickOut;
                    pa.ActT = math.max(0f, k - CharAct.CarAlignTicks) / CharAct.JackTicks;
                    pa.ActDur = CharAct.JackTicks / 60f;
                }
                pa.ActClip = ac;
                bool inCover = ctl.Cover != 0 || (ctl.Act == CharAct.CoverIn && k > 4);
                bool coverLow = ctl.Cover == 1 || (ctl.Cover == 0 && ctl.ActLen == 1);
                bool popped = coverLow ? !crouched : (g.Aiming != 0 || now - g.LastShotTick < 40f);
                if (inCover && !popped)
                {
                    bool left = ctl.CoverSide == 1;
                    pa.WalkSpeed = CharAct.CoverSpeed;
                    pa.CoverIdle = coverLow ? (left ? PlayerClip.CoverCrouchL : PlayerClip.CoverCrouchR) : (left ? PlayerClip.CoverStandL : PlayerClip.CoverStandR);
                    pa.CoverWalk = coverLow ? (left ? PlayerClip.CoverCrouchWalkL : PlayerClip.CoverCrouchWalkR) : (left ? PlayerClip.CoverWalkL : PlayerClip.CoverWalkR);
                    ClipCheck.Seen |= 1ul << pa.CoverIdle;
                }
                else if (ctl.Climb != 0 && ac == 0)
                {   // on the wall: braced idle <-> climbing up / down / shimmying (left = the shimmy backwards)
                    float3 r = new float3(-ctl.CoverN.z, 0, ctl.CoverN.x);
                    float side = math.dot(v, r);
                    pa.CoverIdle = PlayerClip.ClimbIdle;
                    pa.CoverWalk = math.abs(v.y) >= math.abs(side) ? (v.y >= 0 ? PlayerClip.ClimbUp : PlayerClip.ClimbDown) : PlayerClip.ClimbSide;
                    pa.WalkSpeed = CharAct.ClimbSpeed; pa.HangLeft = (byte)(pa.CoverWalk == PlayerClip.ClimbSide && side < 0 ? 1 : 0);
                }
                else if (ctl.Push != 0 && ac == 0)
                {   // pushing / pulling a crate: hands on it, idle <-> push forward / pull back by the speed along the axis
                    float along = math.dot(v, ctl.ActDir);
                    pa.CoverIdle = PlayerClip.PushIdle; pa.CoverWalk = along >= 0 ? PlayerClip.PushFwd : PlayerClip.PushBack;
                    pa.WalkSpeed = CharAct.PushSpeed; pa.HangLeft = 0;
                }
                else if (ctl.Zip != 0 && ac == 0)
                {   // riding a zipline: both hands on the handle
                    pa.CoverIdle = pa.CoverWalk = PlayerClip.Zip; pa.WalkSpeed = CharAct.ZipMax; pa.HangLeft = 0;
                }
                else if (ctl.Para == 1 && ac == 0)
                {   // under the canopy: hanging idle <-> leaning forward
                    pa.CoverIdle = PlayerClip.ParaIdle; pa.CoverWalk = PlayerClip.ParaFwd;
                    pa.WalkSpeed = CharAct.ParaDive; pa.HangLeft = 0;
                }
                else if (ctl.Swim != 0 && ac == 0)
                {   // swimming: surface idle <-> crawl, or under water idle <-> stroke
                    pa.CoverIdle = ctl.Swim == 2 ? PlayerClip.DiveIdle : PlayerClip.SwimIdle;
                    pa.CoverWalk = ctl.Swim == 2 ? PlayerClip.DiveFwd : PlayerClip.SwimFwd;
                    pa.WalkSpeed = CharAct.SwimSpeed; pa.HangLeft = 0;
                }
                else if (ctl.Hang != 0 && ac == 0)
                {   // hanging: idle <-> shimmy (one clip, played backwards to the left)
                    pa.CoverIdle = PlayerClip.HangIdle; pa.CoverWalk = PlayerClip.HangMove; pa.WalkSpeed = CharAct.HangSpeed;
                    float3 r = new float3(-ctl.CoverN.z, 0, ctl.CoverN.x);
                    pa.HangLeft = (byte)(math.dot(v, r) < 0 ? 1 : 0);
                    ClipCheck.Seen |= 1ul << PlayerClip.HangIdle;
                }
                else pa.CoverIdle = pa.CoverWalk = 0;
                if (ac != 0) { ClipCheck.Seen |= 1ul << ac; ClipCheck.MaxT = math.max(ClipCheck.MaxT, pa.ActT); }
                pa.CrouchW = math.lerp(pa.CrouchW, crouched ? 1f : 0f, 1f - math.exp(-10f * dtv));
                pa.Active = 1;
                Chute(ch, ctl.Para == 1, root);
                em.SetComponentData(pedE, pa);
                if (a.ClipA != PedClip.Idle || a.Mode != 0) a = new PedAnim { ClipA = PedClip.Idle, Mode = 0, Speed = 1, Lod = PedLod.Near };
                disp.RootAligned = 0;
                em.SetComponentData(pedE, a);
                em.SetComponentData(pedE, root);
                em.SetComponentData(ch, disp);
                return;
            }
            byte clip = sp < 0.3f ? (byte)PedClip.Idle : sp < 3.6f ? (byte)PedClip.Walk : (byte)PedClip.Run;
            if (a.ClipA != clip || a.Mode != 0) a = new PedAnim { ClipA = clip, Mode = 0, Speed = 1, Lod = PedLod.Near, Time = a.Time };
            a.Speed = clip == PedClip.Idle ? 1f : clip == PedClip.Walk ? math.max(0.5f, sp / 1.4f) : math.max(0.7f, sp / 5f);
            disp.RootAligned = 0;
        }
        em.SetComponentData(pedE, a);
        em.SetComponentData(pedE, root);
        em.SetComponentData(ch, disp);
    }
}
