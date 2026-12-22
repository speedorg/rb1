using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// CharLab only (ViceArgs.Lab > 0): a low static wall on the spawn sidewalk to vault (slice 3) and two ledges (slice 8). Every world makes the same
/// static body, so prediction agrees; presentation worlds also get a plain cube to see it.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation | WorldSystemFilterFlags.LocalSimulation)]
public partial class LabPropsSystem : SystemBase
{
    public static readonly float3 VaultWall = new float3(10f, 0.25f, 55f);      // centre; top at y 1.0
    public static readonly float3 VaultWallSize = new float3(3f, 1.5f, 0.35f);
    // slice 8: two 2.6 m ledges with a 0.9 m gap across the street from the wall (x -12..-6; the block at x 17+ has a canopy) (jump-grab, shimmy, transfer, pull up, drop to hang)
    public static readonly float3 LedgeA = new float3(-10.5f, 1.3f, 56f), LedgeASize = new float3(3f, 2.6f, 1.5f);
    public static readonly float3 LedgeB = new float3(-7.05f, 1.3f, 56f), LedgeBSize = new float3(2.1f, 2.6f, 1.5f);
    // slice 10: a 5 m tower with a ladder on its street face (tagged CharAct.LadderTag)
    public static readonly float3 Tower = new float3(-14f, 2.5f, 60f), TowerSize = new float3(3f, 5f, 3f);
    public static readonly float3 LadderAt = new float3(-14f, 2.5f, 58.45f), LadderSize = new float3(0.6f, 5f, 0.1f);
    // slice 10 part 2: a raised pool (walls 3 m, 1 m thick walkable tops; water to 2.8 m) with a ladder up its south side
    public static readonly float3 PoolC = new float3(-6f, 0f, 32f);   // inner x -9..-3, z 29..35
    public const float PoolWater = 2.8f, PoolWall = 3f;
    // boat basin (ticket #3): the same raised walls and water level, north of the pool and sharing its north wall, long
    // enough for the 3.6 m lab boat to get way on and turn (the 6 m pool put its bow on the wall before the rudder bit)
    public static readonly float3 BasinC = new float3(-6f, 0f, 44f);   // inner x -9..-3, z 36..52
    public const float BasinHalfZ = 8f;
    // slice 11 part 2: health packs on the spawn sidewalk (F to take one when hurt; back after CharAct.PickupRespawn)
    // slice 12 part 3: a 5 m climbable wall (CharAct.ClimbTag) north of the ledges, its face toward -z
    public static readonly float3 ClimbWall = new float3(-9f, 2.5f, 64.6f), ClimbWallSize = new float3(4f, 5f, 1.2f);
    [AutoStaticsCleanup]
    public static GameObject[] HealthGo = new GameObject[2];
    // MiniCity (ViceLab.Mini): the course sits on the grass east of the town's north-east edge avenue (centre line x 450,
    // asphalt to x 462.5), z 355..395, local +x away from the road. Every move within ~35 m of the spawn.
    [AutoStaticsCleanup]
    public static bool Mini;
    public static readonly float3 MiniAt = new float3(470f, 0f, 375f);
    // slice 11 part 3: a 1 m crate on the open ground west of the spawn sidewalk (server ghost; F facing a side to push / pull)
    public static readonly float3 CrateAt = new float3(4f, 0.16f + CharAct.CrateHalf, 12f);
    bool m_Crate;
    [NoAutoStaticsCleanup]
    public static readonly float3[] Health = { new float3(7.5f, 0.16f, 17f), new float3(7.5f, 0.16f, 25f) };
    readonly System.Collections.Generic.List<BlobAssetReference<Unity.Physics.Collider>> m_Boxes = new();
    readonly System.Collections.Generic.List<GameObject> m_Gos = new();
    bool m_Done;

    protected override void OnUpdate()
    {
        if (ViceArgs.Lab > 0 && !m_Crate && World.IsServer() && SystemAPI.TryGetSingleton<GamePrefabs>(out var gp) && gp.Crate != Entity.Null)
        {
            m_Crate = true;
            var crate = EntityManager.Instantiate(gp.Crate);
            EntityManager.SetComponentData(crate, LocalTransform.FromPosition(Mini ? MiniAt + new float3(2f, CrateAt.y, -2f) : CrateAt));
        }
        if (m_Done || ViceArgs.Lab <= 0) return;   // ViceLab.Awake sets Lab after the worlds exist
        m_Done = true;
        if (Mini) { MiniCourse(); return; }
        Make("LabVaultWall", VaultWall, VaultWallSize);
        Make("LabLedgeA", LedgeA, LedgeASize);
        Make("LabLedgeB", LedgeB, LedgeBSize);
        Make("LabTower", Tower, TowerSize);
        Make("LabLadder", LadderAt, LadderSize, CharAct.LadderTag);
        Make("LabClimbWall", ClimbWall, ClimbWallSize, CharAct.ClimbTag);
        float h = PoolWall;
        Make("LabPoolN", PoolC + new float3(0, h / 2, 3.5f), new float3(8f, h, 1f));
        Make("LabPoolS", PoolC + new float3(0, h / 2, -3.5f), new float3(8f, h, 1f));
        Make("LabPoolW", PoolC + new float3(-3.5f, h / 2, 0), new float3(1f, h, 6f));
        Make("LabPoolE", PoolC + new float3(3.5f, h / 2, 0), new float3(1f, h, 6f));
        Make("LabPoolLadder", PoolC + new float3(0, h / 2, -4.05f), new float3(0.6f, h, 0.1f), CharAct.LadderTag);
        Make("LabBasinW", BasinC + new float3(-3.5f, h / 2, 0), new float3(1f, h, 2f * BasinHalfZ));
        Make("LabBasinE", BasinC + new float3(3.5f, h / 2, 0), new float3(1f, h, 2f * BasinHalfZ));
        Make("LabBasinN", BasinC + new float3(0, h / 2, BasinHalfZ + 0.5f), new float3(8f, h, 1f));
        for (int i = 0; i < Health.Length; i++) MakePickup(i, Health[i]);
        for (int i = 0; i < CharAct.ZipA.Length && World.IsClient(); i++)
        {   // the cable (looks only: riders follow the CharAct.Zip* data)
            float3 a = CharAct.ZipA[i], b = CharAct.ZipB[i];
            if (GameObject.Find("LabZip" + i) != null) continue;
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "LabZip" + i;
            Object.Destroy(go.GetComponent<UnityEngine.Collider>());
            go.transform.SetPositionAndRotation((Vector3)((a + b) / 2), Quaternion.LookRotation((Vector3)(b - a)));
            go.transform.localScale = new Vector3(0.04f, 0.04f, math.distance(a, b));
            go.GetComponent<MeshRenderer>().sharedMaterial = ViceMats.Lit(new Color(0.15f, 0.15f, 0.15f, 1f));
            m_Gos.Add(go);
        }
        Make("LabPoolWater", PoolC + new float3(0, PoolWater / 2, 0), new float3(6f, PoolWater, 6f), CharAct.WaterTag, true);
        Make("LabBasinWater", BasinC + new float3(0, PoolWater / 2, 0), new float3(6f, PoolWater, 2f * BasinHalfZ), CharAct.WaterTag, true);
        MakeSuspensionCourse();
    }

    void MakeSuspensionCourse()
    {
        byte concrete = WheelSurface.WithTag(0, WheelSurface.Concrete);
        Make("LabSuspensionRamp", new float3(0f, 0.24f, -82f), new float3(6f, 0.4f, 4f), concrete,
            rotation: quaternion.RotateZ(-math.atan(0.15f)));
        Make("LabSuspensionBank", new float3(0f, 0.19f, -65f), new float3(6f, 0.4f, 5f), concrete,
            rotation: quaternion.RotateX(math.atan(0.10f)));
        Make("LabSuspensionKerb", new float3(0f, 0.075f, -53f), new float3(6f, 0.15f, 0.7f), concrete);
    }

    /// MiniCity: one compact course (local coords from MiniAt; spawn at local x -3, z -20..7, cars on the shoulder at x -10).
    /// Two-tier block (2.6 m, then 5.2 m: jump-grab, pull up, run, jump-grab the higher edge, pull up), a 15 m tower with
    /// a ladder (drop = fall damage, jump = parachute, the pool is in gliding reach), the deep pool with the CnD cave water,
    /// a vault wall and a free-climb wall, the sprint-slide strip is the open grass between spawn and course.
    void MiniCourse()
    {
        float3 o = MiniAt;
        Make("MiniVaultWall", o + new float3(4f, 0.25f, -10f), new float3(3f, 1.5f, 0.35f));
        Make("MiniTier1", o + new float3(10f, 1.3f, 3f), new float3(6f, 2.6f, 4f));          // x 7..13, z 1..5, top 2.6
        Make("MiniTier2", o + new float3(10f, 2.6f, 7.5f), new float3(6f, 5.2f, 5f));        // z 5..10, top 5.2
        Make("MiniClimbWall", o + new float3(3f, 2.5f, 8.6f), new float3(4f, 5f, 1.2f), CharAct.ClimbTag);   // face -z
        Make("MiniTower", o + new float3(17.5f, 7.5f, 7.5f), new float3(3f, 15f, 3f));      // x 16..19, z 6..9
        Make("MiniTowerLadder", o + new float3(17.5f, 7.5f, 5.95f), new float3(0.6f, 15f, 0.1f), CharAct.LadderTag);
        float3 pc = o + new float3(27f, 0f, 7.5f); float h = PoolWall;                        // inner x 23..31, z 3.5..11.5
        Make("MiniPoolN", pc + new float3(0, h / 2, 4.5f), new float3(10f, h, 1f));
        Make("MiniPoolS", pc + new float3(0, h / 2, -4.5f), new float3(10f, h, 1f));
        Make("MiniPoolW", pc + new float3(-4.5f, h / 2, 0), new float3(1f, h, 8f));
        Make("MiniPoolE", pc + new float3(4.5f, h / 2, 0), new float3(1f, h, 8f));
        Make("MiniPoolLadder", pc + new float3(0, h / 2, -5.05f), new float3(0.6f, h, 0.1f), CharAct.LadderTag);
        Make("MiniPoolWater", pc + new float3(0, PoolWater / 2, 0), new float3(8f, PoolWater, 8f), CharAct.WaterTag, true);
        MakePickup(0, o + new float3(-1f, 0.16f, -16f));
        MakePickup(1, o + new float3(-1f, 0.16f, -12f));
    }

    void MakePickup(int i, float3 at)
    {
        var em = EntityManager;
        var e = em.CreateEntity(typeof(LocalTransform), typeof(Pickup));
        em.SetName(e, "LabHealth" + i);
        em.SetComponentData(e, LocalTransform.FromPosition(at));
        em.SetComponentData(e, new Pickup { Kind = Pickup.HealthPack, Index = (byte)i });
        if (World.IsClient() && HealthGo[i] == null)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "LabHealth" + i;
            Object.Destroy(go.GetComponent<UnityEngine.Collider>());
            go.transform.position = (Vector3)(at + new float3(0, 0.15f, 0));
            go.transform.localScale = new Vector3(0.4f, 0.3f, 0.3f);
            go.GetComponent<MeshRenderer>().sharedMaterial = ViceMats.Lit(new Color(0.85f, 0.1f, 0.1f, 1f));
            m_Gos.Add(go); HealthGo[i] = go;
        }
    }

    void Make(string name, float3 at, float3 size, byte tags = 0, bool water = false, quaternion? rotation = null)
    {
        quaternion rot = rotation ?? quaternion.identity;
        var mat = Unity.Physics.Material.Default; mat.CustomTags = tags;
        if (water) mat.CollisionResponse = CollisionResponsePolicy.RaiseTriggerEvents;   // walk / swim through it, queries still see it
        var box = Unity.Physics.BoxCollider.Create(new BoxGeometry { Center = 0, Orientation = quaternion.identity, Size = size, BevelRadius = 0.02f },
            new CollisionFilter { BelongsTo = Layers.Static, CollidesWith = ~0u }, mat);
        m_Boxes.Add(box);
        var em = EntityManager;
        var e = em.CreateEntity(typeof(LocalTransform), typeof(LocalToWorld), typeof(PhysicsCollider));
        em.SetName(e, name);
        em.SetComponentData(e, LocalTransform.FromPositionRotation(at, rot));
        em.SetComponentData(e, new LocalToWorld { Value = new float4x4(rot, at) });
        em.SetComponentData(e, new PhysicsCollider { Value = box });
        em.AddSharedComponent(e, new PhysicsWorldIndex(0));
        if (World.IsClient() && GameObject.Find(name) == null)   // clients and the single-world host
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            Object.Destroy(go.GetComponent<UnityEngine.Collider>());
            go.transform.SetPositionAndRotation(at, rot);
            go.transform.localScale = size;
            var wm = water && Mini ? Resources.Load<UnityEngine.Material>("MiniWater") : null;   // MiniCity: the CnD cave water (UCC Swimming demo shader)
            if (wm != null) { go.GetComponent<MeshRenderer>().sharedMaterial = wm; go.transform.localScale = new Vector3(size.x, 0.02f, size.z); go.transform.position = (Vector3)(at + new float3(0, size.y / 2, 0)); }
            else if (water) { var r = go.GetComponent<MeshRenderer>(); r.sharedMaterial = ViceMats.Lit(new Color(0.2f, 0.45f, 0.8f, 1f)); go.transform.localScale = new Vector3(size.x, 0.02f, size.z); go.transform.position = (Vector3)(at + new float3(0, size.y / 2, 0)); }
            else go.GetComponent<MeshRenderer>().sharedMaterial = ViceMats.Lit(new Color(0.6f, 0.6f, 0.6f, 1f));   // the primitive's default material is magenta in a build
            m_Gos.Add(go);
        }
    }

    protected override void OnDestroy()
    {
        foreach (var b in m_Boxes) if (b.IsCreated) b.Dispose();
        foreach (var go in m_Gos) if (go != null) Object.Destroy(go);
    }
}

/// A thing to take with F (slice 11 part 2). TakenUntil: server truth; clients infer it from the taker's replicated act.
public struct Pickup : IComponentData
{
    public const byte HealthPack = 1;
    public byte Kind, Index;
    public uint TakenUntil;
    public Entity By;      // server: who reserved it (released if their act ends before the grab)
    public byte Done;      // server: the grab happened
}

/// Clients: a pickup a replicated player is taking (Act Pickup at its spot) is hidden until it respawns.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation | WorldSystemFilterFlags.LocalSimulation)]
public partial class PickupViewSystem : SystemBase
{
    protected override void OnUpdate()
    {
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt) || !nt.ServerTick.IsValid) return;
        uint now = nt.ServerTick.TickIndexForValidTick;
        foreach (var ctl in SystemAPI.Query<RefRO<ThirdPersonCharacterControl>>().WithAll<PlayerTag>())
        {
            var c = ctl.ValueRO;
            if (c.Act != CharAct.Pickup || c.ActLen != 1) continue;          // hidden once the server confirmed the grab (Sol slice-13)
            foreach (var (pk, xf) in SystemAPI.Query<RefRW<Pickup>, RefRO<LocalTransform>>())
                if (math.distancesq(xf.ValueRO.Position.xz, c.ActPos.xz) < 0.05f)
                    pk.ValueRW.TakenUntil = math.max(pk.ValueRO.TakenUntil, c.ActTick + CharAct.PickupRespawn);
        }
        foreach (var pk in SystemAPI.Query<RefRO<Pickup>>())
        {
            var go = pk.ValueRO.Index < LabPropsSystem.HealthGo.Length ? LabPropsSystem.HealthGo[pk.ValueRO.Index] : null;
            if (go != null) go.SetActive(now >= pk.ValueRO.TakenUntil || pk.ValueRO.TakenUntil == 0);
        }
    }
}

/// Clients: a plain brown cube on each crate ghost.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation | WorldSystemFilterFlags.LocalSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class CrateViewSystem : SystemBase
{
    readonly System.Collections.Generic.Dictionary<Entity, GameObject> m_Gos = new();
    readonly System.Collections.Generic.List<Entity> m_Gone = new();

    protected override void OnUpdate()
    {
        foreach (var (xf, e) in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<PushCrate>().WithEntityAccess())
        {
            if (!m_Gos.TryGetValue(e, out var go) || go == null)
            {
                go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                go.name = "Crate";
                Object.Destroy(go.GetComponent<UnityEngine.Collider>());
                go.transform.localScale = Vector3.one * (CharAct.CrateHalf * 2f);
                go.GetComponent<MeshRenderer>().sharedMaterial = ViceMats.Lit(new Color(0.55f, 0.38f, 0.2f, 1f));
                m_Gos[e] = go;
            }
            go.transform.SetPositionAndRotation(xf.ValueRO.Position, xf.ValueRO.Rotation);
        }
        m_Gone.Clear();
        foreach (var kv in m_Gos) if (!EntityManager.Exists(kv.Key)) m_Gone.Add(kv.Key);
        foreach (var e in m_Gone) { if (m_Gos[e] != null) Object.Destroy(m_Gos[e]); m_Gos.Remove(e); }
    }

    protected override void OnDestroy() { foreach (var go in m_Gos.Values) if (go != null) Object.Destroy(go); }
}
