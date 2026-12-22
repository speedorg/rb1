using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================================================
// Gun shop (#22, old Vice Gun Store / GTA Ammu-Nation): shop markers stand where gameloop.json "shops" puts them (real play;
// a net beat places its own). On foot beside one, F (pad Y) opens the shop list (ViceUI.Shop.cs, UI Toolkit); a buy sends
// ONE ShopBuyRpc; the server checks the player is alive, on foot, within shopRange of a marker, owns the gun for an ammo
// item and has the cash, then debits Cash and grants the gun / reserve rounds (AmmoRules.Give, #16) and replies with the
// result or the refusal reason ("Not enough cash"). Level gating from old Vice is left out (no levels yet; agent default).
// =====================================================================================================================

/// A shop marker ghost (Id = gameloop.json shops index, -1 for one a beat placed).
public struct ShopMarker : IComponentData { [GhostField] public short Id; }

/// Client -> server: buy gameloop.json shopItems[Item] at the shop the sender stands at.
public struct ShopBuyRpc : IRpcCommand { public int Item; }

/// Server -> client: the buy's result (Ok = 1 bought) and the line to show ("Bought Rifle ammo", "Not enough cash").
public struct ShopReplyRpc : IRpcCommand { public int Item; public byte Ok; public FixedString64Bytes Text; }

/// Net check director -> a client: its ViceUI presses F, chooses Item and presses Enter on a virtual keyboard, through the
/// same Input System path as a player's keys (GunScenario gun_shop).
public struct ShopPokeRpc : IRpcCommand { public int Item; }

public partial class GameLoopData
{
    [Serializable] public class ShopSpot { public float x, z; public string name = "Gun Shop"; public float3 P => new float3(x, 0.45f, z); }
    [Serializable] public class ShopItem { public string name; public string kind = "ammo"; public int slot, rounds, price; }
    public ShopSpot[] shops = new ShopSpot[0];
    public ShopItem[] shopItems = new ShopItem[0];
    public float shopRange = 3f;
}

public static partial class ShopRules
{
    public const string NoCash = "Not enough cash", TooFar = "Too far from the shop", NoGun = "You need the gun first",
        Full = "You can't carry more", NotNow = "Not now", NoItem = "Not for sale";
    [AutoStaticsCleanup]
    public static int Sold, Refused;

    /// Shops from data are placed in real play only (test runs keep their lab as it was; a beat places its own).
    public static bool Placed => string.IsNullOrEmpty(ViceArgs.Test);

    /// The shop list line: "Rifle ammo x60   $100".
    public static string Line(GameLoopData.ShopItem it) => $"{it.name}  x{it.rounds}   ${it.price}";

    /// The nearest shop marker within `range` (xz) of p in world `em` (server or client).
    public static bool Near(EntityManager em, float3 p, float range, out Entity shop)
    {
        shop = Entity.Null;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<ShopMarker>(), ComponentType.ReadOnly<LocalTransform>());
        using var es = q.ToEntityArray(Allocator.Temp);
        using var xs = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
        float best = range;
        for (int i = 0; i < es.Length; i++)
        {
            float d = math.distance(xs[i].Position.xz, p.xz);
            if (d <= best && math.abs(xs[i].Position.y - p.y) < 3f) { best = d; shop = es[i]; }
        }
        return shop != Entity.Null;
    }

    /// The server's buy check and grant: on success Cash is debited and the gun / rounds given; on a refusal nothing changes
    /// and `why` says the reason.
    public static bool TryBuy(EntityManager em, Entity player, int item, GameLoopData d, out string why)
    {
        why = NoItem;
        if (item < 0 || item >= d.shopItems.Length) return false;
        var it = d.shopItems[item];
        byte slot = AmmoRules.SlotOf(it.slot);
        bool gun = it.kind == "gun";
        why = NotNow;
        if (em.GetComponentData<MeleeBody>(player).Dead != 0 || em.GetComponentData<PlayerSeat>(player).Car != Entity.Null
            || (em.HasComponent<PlayerFate>(player) && em.GetComponentData<PlayerFate>(player).Kind != 0)) return false;   // wasted / busted: not before the respawn
        why = TooFar;
        if (!Near(em, em.GetComponentData<LocalTransform>(player).Position, d.shopRange, out _)) return false;
        var g = em.GetComponentData<Gun>(player);
        why = NoGun;
        if (!gun && !g.Owns(slot)) return false;
        why = Full;
        if (g.Reserve(slot) >= AmmoRules.MaxReserve) return false;
        var c = em.GetComponentData<Cash>(player);
        why = NoCash;
        if (c.Value < it.price) return false;
        why = NoItem;
        if (!AmmoRules.Give(ref g, slot, gun, it.rounds)) return false;
        c.Value -= it.price;
        em.SetComponentData(player, c);
        em.SetComponentData(player, g);
        why = "Bought " + it.name;
        return true;
    }

    public static Entity Spawn(EntityManager em, Entity prefab, float3 at, int id)
    {
        var e = em.Instantiate(prefab);
        em.SetComponentData(e, LocalTransform.FromPosition(at));
        em.SetComponentData(e, new ShopMarker { Id = (short)id });
        return e;
    }

    /// The shop marker ghost prefab (GameSetup builds it in every world, like the pickups).
    public static Entity MakePrefab(EntityManager em)
    {
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.Identity);
        em.AddComponentData(e, new ShopMarker());
        GhostPrefabCreation.ConvertToGhostPrefab(em, e, new GhostPrefabCreation.Config
        {
            Name = "ShopMarker", Importance = 10, SupportedGhostModes = GhostModeMask.Interpolated,
            DefaultGhostMode = GhostMode.Interpolated, OptimizationMode = GhostOptimizationMode.Static,
        });
        return e;
    }
}

/// Server: places the gameloop.json shops and answers buy requests (one ShopBuyRpc = one checked purchase).
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(GameLoopServerSystem))]
public partial class ShopServerSystem : SystemBase
{
    bool m_Placed;

    protected override void OnCreate() { RequireForUpdate<GameReady>(); RequireForUpdate<GamePrefabs>(); }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        var d = GameLoopData.Get;
        if (!m_Placed)
        {
            m_Placed = true;
            var prefab = SystemAPI.GetSingleton<GamePrefabs>().Shop;
            if (ShopRules.Placed && prefab != Entity.Null)
                for (int i = 0; i < d.shops.Length; i++)
                    if (CityLayout.InLab(d.shops[i].P)) ShopRules.Spawn(em, prefab, new float3(d.shops[i].x, 0.45f, d.shops[i].z), i);
        }

        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<ShopBuyRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
        using var reqs = q.ToEntityArray(Allocator.Temp);
        if (reqs.Length == 0) return;
        var players = SystemAPI.QueryBuilder().WithAll<PlayerTag, GhostOwner, Cash, Gun, LocalTransform, PlayerSeat, MeleeBody>().Build().ToEntityArray(Allocator.Temp);
        foreach (var r in reqs)
        {
            int item = em.GetComponentData<ShopBuyRpc>(r).Item;
            var conn = em.GetComponentData<ReceiveRpcCommandRequest>(r).SourceConnection;
            em.DestroyEntity(r);
            if (!em.Exists(conn) || !em.HasComponent<NetworkId>(conn)) continue;
            int nid = em.GetComponentData<NetworkId>(conn).Value;
            Entity player = Entity.Null;
            foreach (var p in players) if (em.GetComponentData<GhostOwner>(p).NetworkId == nid) { player = p; break; }
            string why = ShopRules.NotNow;
            bool ok = player != Entity.Null && ShopRules.TryBuy(em, player, item, d, out why);
            if (ok) ShopRules.Sold++; else ShopRules.Refused++;
            Debug.Log($"[Vice] SHOP item {item} by nid {nid}: {(ok ? "sold" : "refused")} ({why})");
            if (ok && GameLoopSave.Enabled)
                GameLoopSave.Write(nid, em.GetComponentData<Cash>(player), em.GetComponentData<MissionState>(player), em.GetComponentData<PackageState>(player), em.GetComponentData<Gun>(player));
            var text = new FixedString64Bytes(); text.CopyFromTruncated(why);
            var reply = em.CreateEntity();
            em.AddComponentData(reply, new ShopReplyRpc { Item = item, Ok = (byte)(ok ? 1 : 0), Text = text });
            em.AddComponentData(reply, new SendRpcCommandRequest { TargetConnection = conn });
        }
    }
}

/// Client: is the local player at a shop (F opens it), the open list's buy requests, the server's replies, and the net
/// check's poke (handed to ViceUI, which presses the keys).
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
public partial class ShopClientSystem : SystemBase
{
    /// The local player is on foot within shopRange of a marker.
    public bool Near { get; private set; }
    /// A car is within reach of the local player: F goes to the car door, not the shop (night train 1 review).
    public bool CarInReach { get; private set; }
    public const float CarReach = 4f;
    public bool Open { get; private set; }
    public string Message { get; private set; } = "";
    public bool MessageOk { get; private set; }
    public int Sent, Replies, Pokes;
    /// The net check's item to buy through the shop list's own keys (ViceUI.ShopPokeKeys takes it), -1 none.
    public int PokeItem = -1;

    /// F (pad Y): opens the shop when the player stands at one.
    public bool PressOpen()
    {
        UpdateNear();
        if (!Near) return false;
        Open = true; Message = "";
        return true;
    }

    public void Close() { Open = false; }

    /// Sends one buy request for shopItems[item] (only while the shop is open).
    public bool Buy(int item)
    {
        if (!Open) return false;
        var r = EntityManager.CreateEntity();
        EntityManager.AddComponentData(r, new ShopBuyRpc { Item = item });
        EntityManager.AddComponentData(r, new SendRpcCommandRequest());   // TargetConnection null: to the server
        Sent++;
        return true;
    }

    void UpdateNear()
    {
        var em = EntityManager;
        Near = false; CarInReach = false;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<PlayerSeat>(),
            ComponentType.ReadOnly<MeleeBody>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var es = q.ToEntityArray(Allocator.Temp);
        if (es.Length == 0) return;
        var p = es[0];
        if (em.GetComponentData<PlayerSeat>(p).Car != Entity.Null || em.GetComponentData<MeleeBody>(p).Dead != 0) return;
        Near = ShopRules.Near(em, em.GetComponentData<LocalTransform>(p).Position, GameLoopData.Get.shopRange, out _);
        CarInReach = false;
        if (!Near) return;
        var pp = em.GetComponentData<LocalTransform>(p).Position;
        using var cq = em.CreateEntityQuery(ComponentType.ReadOnly<ViceCar>(), ComponentType.ReadOnly<LocalTransform>());
        using var cx = cq.ToComponentDataArray<LocalTransform>(Allocator.Temp);
        foreach (var c in cx) if (math.distance(c.Position.xz, pp.xz) < CarReach) { CarInReach = true; break; }
    }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        UpdateNear();
        if (Open && !Near) Open = false;   // walked off, got in a car, died
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ShopReplyRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>()))
        {
            using var rs = q.ToEntityArray(Allocator.Temp);
            foreach (var r in rs)
            {
                var rep = em.GetComponentData<ShopReplyRpc>(r);
                Message = rep.Text.ToString(); MessageOk = rep.Ok != 0; Replies++;
            }
            em.DestroyEntity(rs);
        }
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ShopPokeRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>()))
        {
            using var rs = q.ToEntityArray(Allocator.Temp);
            var items = new List<int>();
            foreach (var r in rs) items.Add(em.GetComponentData<ShopPokeRpc>(r).Item);
            em.DestroyEntity(rs);
            foreach (int it in items) { Pokes++; PokeItem = it; }   // ViceUI presses the keys (ShopPokeKeys)
        }
    }
}

/// Clients: a green kiosk with a gun sign per shop marker.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class ShopViewSystem : SystemBase
{
    readonly Dictionary<Entity, GameObject> m_Go = new();
    readonly List<Entity> m_Gone = new();

    protected override void OnUpdate()
    {
        foreach (var (_, xf, e) in SystemAPI.Query<RefRO<ShopMarker>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            if (!m_Go.TryGetValue(e, out var go) || go == null) { go = Make(); m_Go[e] = go; }
            go.transform.position = (Vector3)xf.ValueRO.Position;
        }
        m_Gone.Clear();
        foreach (var kv in m_Go) if (!EntityManager.Exists(kv.Key) || !EntityManager.HasComponent<ShopMarker>(kv.Key)) m_Gone.Add(kv.Key);
        foreach (var e in m_Gone) { if (m_Go[e] != null) UnityEngine.Object.Destroy(m_Go[e]); m_Go.Remove(e); }
    }

    static GameObject Make()
    {
        var root = new GameObject("GunShop");
        var post = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        UnityEngine.Object.Destroy(post.GetComponent<Collider>());
        post.transform.SetParent(root.transform, false);
        post.transform.localPosition = new Vector3(0, 0.6f, 0); post.transform.localScale = new Vector3(0.5f, 1.05f, 0.5f);
        post.GetComponent<MeshRenderer>().material.color = new Color(0.2f, 0.75f, 0.3f);
        var sign = GameObject.CreatePrimitive(PrimitiveType.Cube);
        UnityEngine.Object.Destroy(sign.GetComponent<Collider>());
        sign.transform.SetParent(root.transform, false);
        sign.transform.localPosition = new Vector3(0, 2.4f, 0); sign.transform.localScale = new Vector3(0.9f, 0.18f, 0.18f);
        sign.GetComponent<MeshRenderer>().material.color = new Color(0.12f, 0.12f, 0.14f);
        return root;
    }

    protected override void OnDestroy()
    {
        foreach (var go in m_Go.Values) if (go != null) UnityEngine.Object.Destroy(go);
        m_Go.Clear();
    }
}
