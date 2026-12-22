using System;
using System.Collections.Generic;
using System.IO;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================================================
// The rough GTA loop (2026-12-08): money, cash pickups, wasted / busted respawns with a fee, save/load, one mission.
// Rules and numbers are data (StreamingAssets/gameloop.json, sources named in it); police response is Life/Police.cs.
// Server decides everything; the player ghost carries Cash, MissionState and PlayerFate for the HUD.
// =====================================================================================================================

/// Money on the player (server truth, replicated).
public struct Cash : IComponentData { [GhostField] public int Value; }

/// The player's mission: Id = mission index + 1 (0 = none), Step = current step; Result 1 passed / 2 failed with Seq bumped
/// on every result (the HUD shows a banner when it changes); Passed = bit mask of passed missions (saved).
public struct MissionState : IComponentData
{
    [GhostField] public byte Id, Step, Result, Seq;
    [GhostField] public int Passed, Reward;
}

/// Kind 2 = busted (the police station respawn comes after bustTicks); the HUD shows it.
public struct PlayerFate : IComponentData { [GhostField] public byte Kind; public uint Tick; }

/// A cash pickup ghost.
public struct CashPickup : IComponentData { [GhostField] public short Amount; }

/// Server: this dead pedestrian already dropped its cash / this player was set up (save loaded or carried over).
public struct CashDropped : IComponentData { }
public struct GameLoopInit : IComponentData { }

[Serializable]
public partial class GameLoopData
{
    [Serializable] public class Row { public int stars, footCops, policeCars; }
    [Serializable] public class XZ { public float x, z; public float3 P => new float3(x, 0.45f, z); }
    [Serializable] public class CashSpot { public float x, z; public int amount; }
    [Serializable] public class Step { public string kind, text; public XZ at; public float radius; }
    [Serializable] public class Mission { public string title; public XZ start; public int reward; public Step[] steps; }

    public string source;
    public Row[] wanted = new Row[0];
    public float copSpawnMin = 45, copSpawnMax = 80, copDespawn = 220, carPickMin = 25, carPickMax = 170, dispatchEvery = 4, bailOutDist = 14;
    public int bustTicks = 180, hospitalFee = 1000, startCash, pedCashMin = 5, pedCashMax = 40;
    public int[] bustFine = { 100 };
    public XZ[] hospitals = new XZ[0], policeStations = new XZ[0];
    public CashSpot[] cash = new CashSpot[0];
    public Mission[] missions = new Mission[0];

    [AutoStaticsCleanup]
    static GameLoopData s_Data;

    public static GameLoopData Get
    {
        get
        {
            if (s_Data != null) return s_Data;
            var path = Path.Combine(Application.streamingAssetsPath, "gameloop.json");
            try { s_Data = JsonUtility.FromJson<GameLoopData>(File.ReadAllText(path)); }
            catch (Exception ex) { Debug.LogWarning($"[Vice] gameloop.json not read ({ex.Message}): defaults"); s_Data = new GameLoopData(); }
            return s_Data;
        }
    }

    public Row WantedRow(int stars)
    {
        Row best = null;
        foreach (var r in wanted) if (r.stars <= stars && (best == null || r.stars > best.stars)) best = r;
        return best ?? new Row();
    }
}

public static partial class GameLoopRules
{
    public const byte PoliceColor = 6;   // ViceCar.Color of a police car (car model id 6: SM_Veh_Car_Police_01, VisualAssets.CarModels)
    [AutoStaticsCleanup]
    public static int Busts, CashTaken, CashDrops, MissionsPassed, MissionsFailed, Saves, Loads;

    /// A police melee hit landed on `vic`: a wanted player on foot is busted (re3 CCopPed arrests a wanted player in reach).
    public static void PoliceHit(EntityManager em, Entity vic, uint tick)
    {
        if (!em.HasComponent<PlayerTag>(vic) || !em.HasComponent<PlayerFate>(vic)) return;
        if (em.GetComponentData<Wanted>(vic).Stars == 0 || em.GetComponentData<PlayerSeat>(vic).Car != Entity.Null) return;
        if (em.GetComponentData<MeleeBody>(vic).Dead != 0 || em.GetComponentData<PlayerFate>(vic).Kind == 2) return;
        em.SetComponentData(vic, new PlayerFate { Kind = 2, Tick = tick });
        Busts++;
        Debug.Log($"[Vice] BUSTED {vic} at {em.GetComponentData<LocalTransform>(vic).Position}");
    }

    /// Nearest hospital (wasted) or police station (busted) that streams in here (CharLab crops the city).
    public static float3 RespawnAt(float3 from, bool busted, float3 fallback)
    {
        var d = GameLoopData.Get;
        var list = busted ? d.policeStations : d.hospitals;
        float best = float.MaxValue; float3 at = fallback;
        foreach (var s in list)
        {
            var p = s.P;
            if (!CityLayout.InLab(p)) continue;
            float k = math.distance(p.xz, from.xz);
            if (k < best) { best = k; at = p; }
        }
        return at;
    }

    public static int Fee(bool busted, int stars)
    {
        var d = GameLoopData.Get;
        if (!busted) return d.hospitalFee;
        return d.bustFine.Length == 0 ? 0 : d.bustFine[math.clamp(stars, 0, d.bustFine.Length - 1)];
    }

    /// Old player entity -> respawned one: cash minus the fee, passed missions; an active mission fails.
    public static void CarryOver(EntityManager em, Entity old, Entity p, bool busted)
    {
        if (!em.HasComponent<Cash>(old)) return;
        int stars = em.GetComponentData<Wanted>(old).Stars;
        var cash = em.GetComponentData<Cash>(old);
        cash.Value = math.max(0, cash.Value - Fee(busted, stars));
        em.SetComponentData(p, cash);
        var ms = em.GetComponentData<MissionState>(old);
        if (ms.Id != 0) { ms.Id = 0; ms.Step = 0; ms.Result = 2; ms.Seq++; MissionsFailed++; }
        em.SetComponentData(p, ms);
        em.SetComponentData(p, em.GetComponentData<PackageState>(old));   // packages stay collected (per character)
        if (em.HasComponent<Gun>(old) && em.HasComponent<Gun>(p)) { var g = em.GetComponentData<Gun>(p); AmmoRules.CarryOver(em.GetComponentData<Gun>(old), ref g); em.SetComponentData(p, g); }   // guns and rounds too (#16)
        em.AddComponent<GameLoopInit>(p);
    }
}

/// Save file per connection slot (no accounts yet): money, passed missions, collected package ids, the guns owned and their
/// reserves (#16). JsonUtility, persistentDataPath. A write without a part keeps that part from the file.
public static class GameLoopSave
{
    [Serializable] class File { public int cash, passed; public int[] packages = new int[0]; public bool guns; public int owned; public int[] reserve = new int[0]; }
    public static bool Enabled => string.IsNullOrEmpty(ViceArgs.Test);
    public static string PathFor(int nid) => Path.Combine(Application.persistentDataPath, $"vice-save-{nid}.json");

    static File Load(int nid)
    {
        var path = PathFor(nid);
        return System.IO.File.Exists(path) ? JsonUtility.FromJson<File>(System.IO.File.ReadAllText(path)) : null;
    }

    static void Save(int nid, File f)
    {
        System.IO.File.WriteAllText(PathFor(nid), JsonUtility.ToJson(f));
        GameLoopRules.Saves++;
    }

    /// Without packages and guns: keeps the ones already in the file.
    public static void Write(int nid, Cash c, MissionState m)
    {
        var f = Load(nid) ?? new File();
        f.cash = c.Value; f.passed = m.Passed;
        Save(nid, f);
    }

    /// Without guns: keeps the ones already in the file.
    public static void Write(int nid, Cash c, MissionState m, PackageState p)
    {
        var f = Load(nid) ?? new File();
        f.cash = c.Value; f.passed = m.Passed; f.packages = PackageRules.Ids(p);
        Save(nid, f);
    }

    public static void Write(int nid, Cash c, MissionState m, PackageState p, in Gun g)
        => Save(nid, new File { cash = c.Value, passed = m.Passed, packages = PackageRules.Ids(p), guns = true, owned = g.Owned, reserve = AmmoRules.Reserves(g) });

    public static bool Read(int nid, ref Cash c, ref MissionState m)
    {
        var p = new PackageState();
        return Read(nid, ref c, ref m, ref p);
    }

    public static bool Read(int nid, ref Cash c, ref MissionState m, ref PackageState p)
    {
        var g = new Gun();
        return Read(nid, ref c, ref m, ref p, ref g);
    }

    /// The guns only when the file has them (an older save leaves `g` as given).
    public static bool Read(int nid, ref Cash c, ref MissionState m, ref PackageState p, ref Gun g)
    {
        var f = Load(nid);
        if (f == null) return false;
        p = PackageRules.FromIds(f.packages);
        c.Value = f.cash; m.Passed = f.passed;
        if (f.guns) AmmoRules.FromSave(ref g, f.owned, f.reserve);
        GameLoopRules.Loads++;
        return true;
    }
}

/// Server: cash pickups (placed from data, dropped by dead pedestrians), taking them, missions, save on pass, load on join.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(PlayerRespawnSystem))]
public partial class GameLoopServerSystem : SystemBase
{
    bool m_Placed;

    protected override void OnCreate() { RequireForUpdate<GameReady>(); RequireForUpdate<GamePrefabs>(); RequireForUpdate<NetworkTime>(); }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        var data = GameLoopData.Get;
        var prefabs = SystemAPI.GetSingleton<GamePrefabs>();
        uint tick = SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick;
        if (!m_Placed)
        {
            m_Placed = true;
            foreach (var s in data.cash) if (CityLayout.InLab(new float3(s.x, 0, s.z))) Spawn(em, prefabs.CashPickup, new float3(s.x, 0.6f, s.z), s.amount);
        }

        // new players: the save (normal play) or the start cash
        var fresh = SystemAPI.QueryBuilder().WithAll<PlayerTag, Cash, GhostOwner, Gun>().WithNone<GameLoopInit>().Build().ToEntityArray(Allocator.Temp);
        foreach (var p in fresh)
        {
            var c = new Cash { Value = data.startCash }; var m = em.GetComponentData<MissionState>(p);
            var pk = em.GetComponentData<PackageState>(p);
            var g = em.GetComponentData<Gun>(p);
            AmmoRules.Loadout(ref g, !GameLoopSave.Enabled, data.startPistolAmmo);   // fists + pistol + 36 rounds; test runs: everything (#16)
            if (GameLoopSave.Enabled) GameLoopSave.Read(em.GetComponentData<GhostOwner>(p).NetworkId, ref c, ref m, ref pk, ref g);
            em.SetComponentData(p, c); em.SetComponentData(p, m); em.SetComponentData(p, pk); em.SetComponentData(p, g);
            em.AddComponent<GameLoopInit>(p);
        }

        // dead pedestrians drop cash (GTA)
        var dead = SystemAPI.QueryBuilder().WithAll<MeleeBody, PedWalker, LocalTransform>().WithNone<PlayerTag, CashDropped>().Build().ToEntityArray(Allocator.Temp);
        foreach (var e in dead)
        {
            if (em.GetComponentData<MeleeBody>(e).Dead == 0) continue;
            em.AddComponent<CashDropped>(e);
            var rng = new Unity.Mathematics.Random((uint)(e.Index * 7919 + tick) | 1u);
            var p = em.GetComponentData<LocalTransform>(e).Position;
            Spawn(em, prefabs.CashPickup, new float3(p.x + rng.NextFloat(-0.6f, 0.6f), p.y + 0.4f, p.z + rng.NextFloat(-0.6f, 0.6f)), rng.NextInt(data.pedCashMin, data.pedCashMax + 1));
            GameLoopRules.CashDrops++;
        }

        // players: where they are (their car when seated)
        var players = new List<(Entity e, float3 pos, bool car)>();
        foreach (var (xf, seat, e) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<PlayerSeat>>().WithAll<PlayerTag, Cash>().WithEntityAccess())
        {
            var car = seat.ValueRO.Car; bool inCar = car != Entity.Null && em.Exists(car) && em.HasComponent<LocalTransform>(car);
            players.Add((e, inCar ? em.GetComponentData<LocalTransform>(car).Position : xf.ValueRO.Position, inCar));
        }

        // take pickups: walk or drive over them
        var picks = SystemAPI.QueryBuilder().WithAll<CashPickup, LocalTransform>().Build().ToEntityArray(Allocator.Temp);
        foreach (var k in picks)
        {
            var kp = em.GetComponentData<LocalTransform>(k).Position;
            foreach (var (e, pos, inCar) in players)
            {
                if (em.GetComponentData<MeleeBody>(e).Dead != 0) continue;
                if (math.distance(kp.xz, pos.xz) > (inCar ? 3f : 1.3f) || math.abs(kp.y - pos.y) > 2.5f) continue;
                var c = em.GetComponentData<Cash>(e); c.Value += em.GetComponentData<CashPickup>(k).Amount; em.SetComponentData(e, c);
                em.DestroyEntity(k); GameLoopRules.CashTaken++;
                break;
            }
        }

        // missions (re3 mission flow, scripted as data steps)
        foreach (var (e, pos, inCar) in players)
        {
            if (data.missions.Length == 0 || em.GetComponentData<MeleeBody>(e).Dead != 0 || em.GetComponentData<PlayerFate>(e).Kind != 0) continue;
            var ms = em.GetComponentData<MissionState>(e);
            if (ms.Id == 0)
            {
                for (int i = 0; i < data.missions.Length; i++)
                    if (!inCar && math.distance(pos.xz, data.missions[i].start.P.xz) < 2.5f)
                    {
                        ms.Id = (byte)(i + 1); ms.Step = 0; ms.Reward = data.missions[i].reward;
                        em.SetComponentData(e, ms);
                        Debug.Log($"[Vice] MISSION start {data.missions[i].title} by {e}");
                        break;
                    }
                continue;
            }
            var mis = data.missions[ms.Id - 1];
            var st = mis.steps[ms.Step];
            var seatCar = em.GetComponentData<PlayerSeat>(e).Car;
            bool driver = inCar && em.HasComponent<ViceCar>(seatCar) && em.GetComponentData<ViceCar>(seatCar).Driver == e;
            bool done = st.kind switch
            {
                "incar" => driver,
                "drive" => driver && math.distance(pos.xz, st.at.P.xz) < st.radius,
                "goto" => math.distance(pos.xz, st.at.P.xz) < st.radius,
                "nowanted" => em.GetComponentData<Wanted>(e).Stars == 0,
                _ => true,
            };
            if (!done) continue;
            ms.Step++;
            if (ms.Step >= mis.steps.Length)
            {
                ms.Passed |= 1 << (ms.Id - 1); ms.Id = 0; ms.Step = 0; ms.Result = 1; ms.Seq++;
                var c = em.GetComponentData<Cash>(e); c.Value += mis.reward; em.SetComponentData(e, c);
                GameLoopRules.MissionsPassed++;
                Debug.Log($"[Vice] MISSION passed {mis.title} by {e}: +{mis.reward}");
                em.SetComponentData(e, ms);
                if (GameLoopSave.Enabled) GameLoopSave.Write(em.GetComponentData<GhostOwner>(e).NetworkId, c, ms, em.GetComponentData<PackageState>(e), em.GetComponentData<Gun>(e));
            }
            else em.SetComponentData(e, ms);
        }
    }

    public static Entity Spawn(EntityManager em, Entity prefab, float3 at, int amount)
    {
        var e = em.Instantiate(prefab);
        em.SetComponentData(e, LocalTransform.FromPosition(at));
        em.SetComponentData(e, new CashPickup { Amount = (short)math.clamp(amount, 1, short.MaxValue) });
        return e;
    }
}

/// Clients: green spinning cash, yellow mission markers, the patrol car model and its flashing light bar.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class GameLoopViewSystem : SystemBase
{
    readonly Dictionary<Entity, GameObject> m_Cash = new(), m_Bars = new();
    readonly Dictionary<Entity, byte> m_Paint = new();
    readonly List<GameObject> m_Markers = new();
    readonly List<Entity> m_Gone = new();

    protected override void OnUpdate()
    {
        var em = EntityManager;
        float t = (float)SystemAPI.Time.ElapsedTime;
        foreach (var (xf, e) in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<CashPickup>().WithEntityAccess())
        {
            if (!m_Cash.TryGetValue(e, out var go) || go == null) { go = Prim(PrimitiveType.Cube, "Cash", new Color(0.2f, 0.85f, 0.3f), new Vector3(0.35f, 0.2f, 0.35f)); m_Cash[e] = go; }
            go.transform.SetPositionAndRotation((Vector3)xf.ValueRO.Position + Vector3.up * (0.1f * Mathf.Sin(t * 3f)), Quaternion.Euler(0, t * 120f, 0));
        }
        Prune(m_Cash);

        // car model (a car turned patrol car and back: the police model) + flashing light bar on the patrol car's roof
        foreach (var (car, xf, e) in SystemAPI.Query<RefRO<ViceCar>, RefRO<LocalTransform>>().WithAll<MaterialMeshInfo>().WithEntityAccess())
        {
            byte paint = car.ValueRO.Color;   // model and paint
            if (!m_Paint.TryGetValue(e, out var had) || had != paint)
            {
                if (m_Paint.ContainsKey(e) || paint == GameLoopRules.PoliceColor) em.SetComponentData(e, VisualAssets.CarInfo(paint));
                m_Paint[e] = paint;
            }
            bool police = VisualAssets.ModelOf(paint) == GameLoopRules.PoliceColor;
            m_Bars.TryGetValue(e, out var bar);
            if (police && bar == null) { bar = Prim(PrimitiveType.Cube, "LightBar", Color.red, VisualAssets.PoliceBar.size); m_Bars[e] = bar; }
            if (!police && bar != null) { UnityEngine.Object.Destroy(bar); m_Bars.Remove(e); bar = null; }
            if (bar != null)
            {
                bar.transform.SetPositionAndRotation((Vector3)(xf.ValueRO.Position + math.rotate(xf.ValueRO.Rotation, (float3)VisualAssets.PoliceBar.center)), xf.ValueRO.Rotation);
                bar.GetComponent<MeshRenderer>().sharedMaterial = ViceMats.Lit(((int)(t * 4f) & 1) == 0 ? new Color(1f, 0.1f, 0.1f) : new Color(0.1f, 0.3f, 1f));
            }
        }
        Prune(m_Bars);
        m_Gone.Clear();
        foreach (var kv in m_Paint) if (!em.Exists(kv.Key)) m_Gone.Add(kv.Key);
        foreach (var e in m_Gone) m_Paint.Remove(e);

        // mission markers: every start while idle, the active step's target while on a mission
        var data = GameLoopData.Get;
        var want = new List<float3>();
        var ms = GameLoopHud.LocalMission(em);
        if (ms.Id == 0) foreach (var m in data.missions) want.Add(m.start.P);
        else if (ms.Id <= data.missions.Length)
        {
            var st = data.missions[ms.Id - 1].steps;
            if (ms.Step < st.Length && st[ms.Step].radius > 0) want.Add(st[ms.Step].at.P);
        }
        while (m_Markers.Count < want.Count)
        {
            var go = Prim(PrimitiveType.Cylinder, "MissionMarker", new Color(1f, 0.85f, 0.1f, 0.5f), new Vector3(2.4f, 0.6f, 2.4f));
            m_Markers.Add(go);
        }
        for (int i = 0; i < m_Markers.Count; i++)
        {
            bool on = i < want.Count;
            m_Markers[i].SetActive(on);
            if (on) m_Markers[i].transform.position = (Vector3)want[i] + Vector3.up * (0.2f + 0.15f * Mathf.Sin(t * 2f));
        }
    }

    static GameObject Prim(PrimitiveType type, string name, Color c, Vector3 scale)
    {
        var go = GameObject.CreatePrimitive(type);
        go.name = name;
        UnityEngine.Object.Destroy(go.GetComponent<UnityEngine.Collider>());
        go.transform.localScale = scale;
        go.GetComponent<MeshRenderer>().sharedMaterial = ViceMats.Lit(c);
        return go;
    }

    void Prune(Dictionary<Entity, GameObject> map)
    {
        m_Gone.Clear();
        foreach (var kv in map) if (!EntityManager.Exists(kv.Key) || !EntityManager.HasComponent<LocalTransform>(kv.Key)) m_Gone.Add(kv.Key);
        foreach (var e in m_Gone) { if (map[e] != null) UnityEngine.Object.Destroy(map[e]); map.Remove(e); }
    }

    protected override void OnDestroy()
    {
        foreach (var go in m_Cash.Values) if (go != null) UnityEngine.Object.Destroy(go);
        foreach (var go in m_Bars.Values) if (go != null) UnityEngine.Object.Destroy(go);
        foreach (var go in m_Markers) if (go != null) UnityEngine.Object.Destroy(go);
    }
}

/// Client reads for the HUD (local player).
public static partial class GameLoopHud
{
    [AutoStaticsCleanup]
    public static float3 Waypoint;
    [AutoStaticsCleanup]
    public static bool HasWaypoint;

    public static MissionState LocalMission(EntityManager em)
    {
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<MissionState>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var a = q.ToComponentDataArray<MissionState>(Allocator.Temp);
        return a.Length > 0 ? a[0] : default;
    }

    public static bool Local(World w, out Cash cash, out MissionState ms, out PlayerFate fate, out bool dead)
    {
        cash = default; ms = default; fate = default; dead = false;
        if (w == null) return false;
        using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Cash>(), ComponentType.ReadOnly<MissionState>(), ComponentType.ReadOnly<PlayerFate>(), ComponentType.ReadOnly<MeleeBody>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var e = q.ToEntityArray(Allocator.Temp);
        if (e.Length == 0) return false;
        var em = w.EntityManager;
        cash = em.GetComponentData<Cash>(e[0]); ms = em.GetComponentData<MissionState>(e[0]); fate = em.GetComponentData<PlayerFate>(e[0]); dead = em.GetComponentData<MeleeBody>(e[0]).Dead != 0;
        return true;
    }

    /// GPS goal: the active mission step's place, else the console waypoint.
    public static bool Goal(MissionState ms, out float3 goal)
    {
        var d = GameLoopData.Get;
        if (ms.Id != 0 && ms.Id <= d.missions.Length)
        {
            var st = d.missions[ms.Id - 1].steps;
            if (ms.Step < st.Length && st[ms.Step].radius > 0) { goal = st[ms.Step].at.P; return true; }
        }
        goal = Waypoint;
        return HasWaypoint;
    }
}
