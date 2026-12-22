using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================================================
// Ammo economy (#16, old Vice / GTA III): every gun has a reserve behind its magazine (Gun.Reserve1..3 on the player ghost,
// server truth, saved with the cash); a reload takes from it and stops at 0. A new player starts with fists, the pistol and
// startPistolAmmo rounds. Gun and ammo pickups lie where gameloop.json "weapons" puts them (walk over one, like cash; it comes
// back weaponRespawn seconds later); dead cops (and gang members) drop pistol ammo. Test runs (-vice-test) keep the full
// loadout with a reserve no beat can empty and place no data pickups, so the older net beats run as before.
// =====================================================================================================================

/// A gun or ammo pickup ghost: Gun = 1 gives the gun too (a gun lying in the street), Rounds go to the slot's reserve.
public struct WeaponPickup : IComponentData
{
    [GhostField] public byte Slot;
    [GhostField] public byte Gun;
    [GhostField] public short Rounds;
}

/// Server: this pickup was placed from gameloop.json weapons[Id] (it respawns after weaponRespawn seconds).
public struct WeaponSpot : IComponentData { public int Id; }

/// Server: this dead cop / gang member already dropped its ammo.
public struct AmmoDropped : IComponentData { }

public partial class GameLoopData
{
    [Serializable] public class WeaponSpotData { public float x, z; public string kind = "gun"; public int slot, rounds; }
    public WeaponSpotData[] weapons = new WeaponSpotData[0];
    public float weaponRespawn = 60f;
    public int startPistolAmmo = 36, copAmmo = 12, gangAmmo = 12;
}

public static partial class AmmoRules
{
    public const byte All = (1 << GunSlot.Pistol) | (1 << GunSlot.Rifle) | (1 << GunSlot.Launcher);
    public const byte Start = 1 << GunSlot.Pistol;
    public const int TestReserve = 9999;     // test runs: more than any beat fires (today's endless reserve, in effect)
    public const int MaxReserve = 9999;
    public const float TakeFoot = 1.3f;      // the cash pickup's reach
    [AutoStaticsCleanup]
    public static int Taken, Drops, Respawns;

    /// Data pickups are placed in real play only (test runs keep their lab as it was).
    public static bool Placed => string.IsNullOrEmpty(ViceArgs.Test);

    /// The reload's end: the spent rounds come back out of the reserve, as many as it has (Burst: GunControlSystem).
    public static void Refill(ref Gun g, byte slot)
    {
        int spent = g.Spent(slot), reserve = g.Reserve(slot);
        int take = math.min(spent, reserve);
        if (take <= 0) return;
        g.SetSpent(slot, (byte)(spent - take));
        g.SetReserve(slot, reserve - take);
    }

    /// A new player's guns: fists + pistol with `startPistol` rounds, or the full test loadout.
    public static void Loadout(ref Gun g, bool test, int startPistol)
    {
        g.Owned = test ? All : Start;
        g.SetReserve(GunSlot.Pistol, test ? TestReserve : startPistol);
        g.SetReserve(GunSlot.Rifle, test ? TestReserve : 0);
        g.SetReserve(GunSlot.Launcher, test ? TestReserve : 0);
    }

    /// A pickup taken: the gun (gun = true) and the rounds into the slot's reserve (capped). False for fists / unknown slots.
    public static bool Give(ref Gun g, byte slot, bool gun, int rounds)
    {
        if (slot == GunSlot.Fists || slot >= GunSlot.Count) return false;
        if (gun) g.Owned |= (byte)(1 << slot);
        g.SetReserve(slot, math.min(MaxReserve, g.Reserve(slot) + math.max(0, rounds)));
        return true;
    }

    /// The HUD gun line after the gun name: "  9/12  36" (magazine / size, then the reserve), "  RELOAD" while reloading.
    public static string GunLine(byte slot, in Gun g)
    {
        if (slot == GunSlot.Fists || slot >= GunSlot.Count) return "";
        if (g.ReloadUntil != 0) return "  RELOAD";
        var d = GunDefs.Get(slot);
        return $"  {d.MagSize - g.Spent(slot)}/{d.MagSize}  {g.Reserve(slot)}";
    }

    public static int[] Reserves(in Gun g) => new int[] { g.Reserve1, g.Reserve2, g.Reserve3 };

    /// The save's guns back on a player (GameLoopSave: only when the file has them; an older save keeps the loadout).
    public static void FromSave(ref Gun g, int owned, int[] reserve)
    {
        g.Owned = (byte)(owned & All);
        for (int i = 0; i < 3; i++) g.SetReserve((byte)(GunSlot.Pistol + i), reserve != null && i < reserve.Length ? reserve[i] : 0);
    }

    /// Respawn (wasted / busted): the guns and rounds come along (the new body gets the old one's).
    public static void CarryOver(in Gun old, ref Gun g)
    {
        g.Owned = old.Owned; g.Reserve1 = old.Reserve1; g.Reserve2 = old.Reserve2; g.Reserve3 = old.Reserve3;
        g.Spent1 = old.Spent1; g.Spent2 = old.Spent2; g.Spent3 = old.Spent3;
    }

    public static byte SlotOf(int slot) => (byte)math.clamp(slot, 0, GunSlot.Count - 1);

    public static Entity Spawn(EntityManager em, Entity prefab, float3 at, byte slot, bool gun, int rounds, int spot = -1)
    {
        var e = em.Instantiate(prefab);
        em.SetComponentData(e, LocalTransform.FromPosition(at));
        em.SetComponentData(e, new WeaponPickup { Slot = slot, Gun = (byte)(gun ? 1 : 0), Rounds = (short)math.clamp(rounds, 0, short.MaxValue) });
        if (spot >= 0) em.AddComponentData(e, new WeaponSpot { Id = spot });
        return e;
    }

    /// The pickup ghost prefab (GameSetup builds it in every world, like the cash pickup).
    public static Entity MakePrefab(EntityManager em)
    {
        var e = em.CreateEntity();
        em.AddComponentData(e, LocalTransform.Identity);
        em.AddComponentData(e, new WeaponPickup());
        GhostPrefabCreation.ConvertToGhostPrefab(em, e, new GhostPrefabCreation.Config
        {
            Name = "WeaponPickup", Importance = 20, SupportedGhostModes = GhostModeMask.Interpolated,
            DefaultGhostMode = GhostMode.Interpolated, OptimizationMode = GhostOptimizationMode.Static,
        });
        return e;
    }

    /// Pickups within `radius` (xz) of p in world `em` (server or client).
    public static int CountNear(EntityManager em, float3 p, float radius)
    {
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<WeaponPickup>(), ComponentType.ReadOnly<LocalTransform>());
        using var xs = q.ToComponentDataArray<LocalTransform>(Allocator.Temp);
        int n = 0;
        foreach (var x in xs) if (math.distance(x.Position.xz, p.xz) < radius) n++;
        return n;
    }
}

/// Server: places the gameloop.json pickups, gives them to players walking over them, puts them back after weaponRespawn
/// seconds, and drops pistol ammo where a cop or gang member died.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(GameLoopServerSystem))]
public partial class AmmoServerSystem : SystemBase
{
    bool m_Placed;
    readonly List<(int id, double at)> m_Back = new();

    protected override void OnCreate() { RequireForUpdate<GameReady>(); RequireForUpdate<GamePrefabs>(); }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        var d = GameLoopData.Get;
        var prefab = SystemAPI.GetSingleton<GamePrefabs>().WeaponPickup;
        double now = SystemAPI.Time.ElapsedTime;
        if (!m_Placed)
        {
            m_Placed = true;
            if (AmmoRules.Placed) for (int i = 0; i < d.weapons.Length; i++) Place(em, prefab, d, i);
        }
        for (int i = m_Back.Count - 1; i >= 0; i--)
            if (now >= m_Back[i].at) { Place(em, prefab, d, m_Back[i].id); m_Back.RemoveAt(i); AmmoRules.Respawns++; }

        // dead cops and gang members drop pistol ammo (old Vice / GTA: the dead drop their gun's rounds)
        var dead = SystemAPI.QueryBuilder().WithAll<MeleeBody, ViceLife.LifeNpc, LocalTransform>().WithNone<PlayerTag, AmmoDropped>().Build().ToEntityArray(Allocator.Temp);
        foreach (var e in dead)
        {
            if (em.GetComponentData<MeleeBody>(e).Dead == 0) continue;
            var kind = em.GetComponentData<ViceLife.LifeNpc>(e).Kind;
            int rounds = kind == ViceLife.ActorKind.Cop ? d.copAmmo : kind == ViceLife.ActorKind.Gang ? d.gangAmmo : 0;
            em.AddComponent<AmmoDropped>(e);
            if (rounds <= 0) continue;
            var p = em.GetComponentData<LocalTransform>(e).Position;
            AmmoRules.Spawn(em, prefab, new float3(p.x + 0.5f, p.y + 0.4f, p.z), GunSlot.Pistol, false, rounds);
            AmmoRules.Drops++;
        }

        // take: players on foot walk over them
        var picks = SystemAPI.QueryBuilder().WithAll<WeaponPickup, LocalTransform>().Build().ToEntityArray(Allocator.Temp);
        if (picks.Length == 0) return;
        var players = SystemAPI.QueryBuilder().WithAll<PlayerTag, Gun, GameLoopInit, LocalTransform, PlayerSeat, MeleeBody>().Build().ToEntityArray(Allocator.Temp);
        foreach (var k in picks)
        {
            var kp = em.GetComponentData<LocalTransform>(k).Position;
            foreach (var e in players)
            {
                if (em.GetComponentData<MeleeBody>(e).Dead != 0 || em.GetComponentData<PlayerSeat>(e).Car != Entity.Null) continue;
                var pos = em.GetComponentData<LocalTransform>(e).Position;
                if (math.distance(kp.xz, pos.xz) > AmmoRules.TakeFoot || math.abs(kp.y - pos.y) > 2.5f) continue;
                var wp = em.GetComponentData<WeaponPickup>(k);
                var g = em.GetComponentData<Gun>(e);
                if (!AmmoRules.Give(ref g, wp.Slot, wp.Gun != 0, wp.Rounds)) continue;
                em.SetComponentData(e, g);
                if (em.HasComponent<WeaponSpot>(k)) m_Back.Add((em.GetComponentData<WeaponSpot>(k).Id, now + d.weaponRespawn));
                em.DestroyEntity(k);
                AmmoRules.Taken++;
                Debug.Log($"[Vice] AMMO {(wp.Gun != 0 ? "gun" : "ammo")} slot {wp.Slot} +{wp.Rounds} by {e}: reserve {g.Reserve(wp.Slot)}");
                if (GameLoopSave.Enabled && em.HasComponent<GhostOwner>(e))
                    GameLoopSave.Write(em.GetComponentData<GhostOwner>(e).NetworkId, em.GetComponentData<Cash>(e), em.GetComponentData<MissionState>(e), em.GetComponentData<PackageState>(e), g);
                break;
            }
        }
    }

    static void Place(EntityManager em, Entity prefab, GameLoopData d, int id)
    {
        if (id < 0 || id >= d.weapons.Length) return;
        var s = d.weapons[id];
        var at = new float3(s.x, 0.6f, s.z);
        if (!CityLayout.InLab(at)) return;
        AmmoRules.Spawn(em, prefab, at, AmmoRules.SlotOf(s.slot), s.kind != "ammo", s.rounds, id);
    }
}

/// Clients: a spinning Synty model per pickup (the gun itself; a crate for ammo), see PickupLooks.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class AmmoViewSystem : SystemBase
{
    readonly Dictionary<Entity, GameObject> m_Go = new();
    readonly List<Entity> m_Gone = new();

    protected override void OnUpdate()
    {
        float t = (float)SystemAPI.Time.ElapsedTime;
        foreach (var (wp, xf, e) in SystemAPI.Query<RefRO<WeaponPickup>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            if (!m_Go.TryGetValue(e, out var go) || go == null) { go = Make(wp.ValueRO); m_Go[e] = go; }
            go.transform.SetPositionAndRotation((Vector3)xf.ValueRO.Position + Vector3.up * (0.1f * Mathf.Sin(t * 3f)), Quaternion.Euler(0, t * 120f, 0));
        }
        m_Gone.Clear();
        foreach (var kv in m_Go) if (!EntityManager.Exists(kv.Key) || !EntityManager.HasComponent<WeaponPickup>(kv.Key)) m_Gone.Add(kv.Key);
        foreach (var e in m_Gone) { if (m_Go[e] != null) UnityEngine.Object.Destroy(m_Go[e]); m_Go.Remove(e); }
    }

    static GameObject Make(WeaponPickup wp)
    {
        var looks = PickupLooks.Get;
        string name = wp.Gun != 0 ? $"GunPickup{wp.Slot}" : "AmmoPickup";
        if (wp.Gun == 0)
            return PickupLooks.Make(looks ? looks.Ammo : null, looks ? looks.AmmoScale : 1f, name, new Vector3(0.3f, 0.2f, 0.3f), new Color(0.95f, 0.75f, 0.1f));
        var gun = !looks ? null : wp.Slot == GunSlot.Rifle ? looks.Rifle : wp.Slot == GunSlot.Launcher ? looks.Launcher : looks.Pistol;
        var cube = wp.Slot == GunSlot.Rifle ? new Vector3(0.12f, 0.2f, 0.8f) : wp.Slot == GunSlot.Launcher ? new Vector3(0.22f, 0.22f, 0.9f) : new Vector3(0.1f, 0.18f, 0.35f);
        return PickupLooks.Make(gun, looks ? looks.GunScale : 1f, name, cube, new Color(0.15f, 0.15f, 0.17f));
    }

    protected override void OnDestroy()
    {
        foreach (var go in m_Go.Values) if (go != null) UnityEngine.Object.Destroy(go);
        m_Go.Clear();
    }
}
