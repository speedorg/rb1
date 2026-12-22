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
// Hidden packages (#28, old Vice / GTA III): spots from gameloop.json "packages", walk (or drive) over one to collect it,
// $packageReward each plus packageBonus at 10 and 20. Collected ids live on the player (bit mask, replicated for the HUD
// "Package 3/20" line and the client view) and in the save slot with the cash, so a collected package never comes back.
// Per character: a package one player took still shows for the others (no shared pickup ghost).
// =====================================================================================================================

/// Collected package ids of this character as a bit mask (bit i = gameloop.json packages[i]; up to 32 spots).
public struct PackageState : IComponentData { [GhostField] public int Found; }

public partial class GameLoopData
{
    [Serializable] public class Bonus { public int at, amount; }
    public XZ[] packages = new XZ[0];
    public int packageReward = 25;
    public Bonus[] packageBonus = new Bonus[0];
}

public static partial class PackageRules
{
    public const float TakeFoot = 1.3f, TakeCar = 3f;   // same reach as a cash pickup
    [AutoStaticsCleanup]
    public static int Taken;

    public static int Count(PackageState p) => math.countbits((uint)p.Found);

    public static int[] Ids(PackageState p)
    {
        var ids = new List<int>();
        for (int i = 0; i < 32; i++) if ((p.Found & (1 << i)) != 0) ids.Add(i);
        return ids.ToArray();
    }

    public static PackageState FromIds(int[] ids)
    {
        var p = new PackageState();
        if (ids != null) foreach (var i in ids) if (i >= 0 && i < 32) p.Found |= 1 << i;
        return p;
    }

    /// Collect package `id`: the pay (reward + the bonus when this makes the count hit a bonus mark), 0 when the id is unknown
    /// or this character already has it (refused, nothing changes).
    public static int Collect(GameLoopData d, ref PackageState p, int id)
    {
        if (id < 0 || id >= math.min(32, d.packages.Length) || (p.Found & (1 << id)) != 0) return 0;
        p.Found |= 1 << id;
        int n = Count(p), pay = d.packageReward;
        foreach (var b in d.packageBonus) if (b.at == n) pay += b.amount;
        return pay;
    }
}

public static partial class GameLoopHud
{
    /// The HUD line: "Package 3/20".
    public static string PackageLine(int found, int total) => $"Package {found}/{total}";

    /// The local player's package line in client world `w` (null before the first package or without a local player).
    public static string PackageLine(World w)
    {
        if (w == null || !w.IsCreated) return null;
        using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PackageState>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var a = q.ToComponentDataArray<PackageState>(Allocator.Temp);
        if (a.Length == 0) return null;
        int n = PackageRules.Count(a[0]);
        return n > 0 ? PackageLine(n, GameLoopData.Get.packages.Length) : null;
    }
}

/// Server: players walking or driving over a package spot they have not collected yet get paid; the save slot is written.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(GameLoopServerSystem))]
public partial class PackageServerSystem : SystemBase
{
    protected override void OnCreate() { RequireForUpdate<GameReady>(); }

    protected override void OnUpdate()
    {
        var d = GameLoopData.Get;
        if (d.packages.Length == 0) return;
        var em = EntityManager;
        var players = SystemAPI.QueryBuilder().WithAll<PlayerTag, PackageState, Cash, GameLoopInit, LocalTransform>().Build().ToEntityArray(Allocator.Temp);
        foreach (var e in players)
        {
            if (em.GetComponentData<MeleeBody>(e).Dead != 0) continue;
            var car = em.GetComponentData<PlayerSeat>(e).Car;
            bool inCar = car != Entity.Null && em.Exists(car) && em.HasComponent<LocalTransform>(car);
            float3 pos = inCar ? em.GetComponentData<LocalTransform>(car).Position : em.GetComponentData<LocalTransform>(e).Position;
            var p = em.GetComponentData<PackageState>(e);
            for (int i = 0; i < d.packages.Length && i < 32; i++)
            {
                if ((p.Found & (1 << i)) != 0) continue;
                var s = d.packages[i].P;
                if (math.distance(s.xz, pos.xz) > (inCar ? PackageRules.TakeCar : PackageRules.TakeFoot) || math.abs(s.y - pos.y) > 2.5f) continue;
                int pay = PackageRules.Collect(d, ref p, i);
                if (pay == 0) continue;
                var c = em.GetComponentData<Cash>(e); c.Value += pay;
                em.SetComponentData(e, c); em.SetComponentData(e, p);
                PackageRules.Taken++;
                Debug.Log($"[Vice] PACKAGE {i} by {e}: {PackageRules.Count(p)}/{d.packages.Length} +{pay}");
                if (GameLoopSave.Enabled)
                {
                    int nid = em.GetComponentData<GhostOwner>(e).NetworkId; var ms = em.GetComponentData<MissionState>(e);
                    if (em.HasComponent<Gun>(e)) GameLoopSave.Write(nid, c, ms, p, em.GetComponentData<Gun>(e));   // the reserves now (#16)
                    else GameLoopSave.Write(nid, c, ms, p);
                }
            }
        }
    }
}

/// Clients: a Synty cardboard box (PickupLooks) on every spot (streamed in here) the local character has not collected.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class PackageViewSystem : SystemBase
{
    readonly List<GameObject> m_Boxes = new();

    protected override void OnUpdate()
    {
        var d = GameLoopData.Get;
        int found = -1;
        foreach (var p in SystemAPI.Query<RefRO<PackageState>>().WithAll<GhostOwnerIsLocal>()) found = p.ValueRO.Found;
        float t = (float)SystemAPI.Time.ElapsedTime;
        while (m_Boxes.Count < d.packages.Length)
        {
            var looks = PickupLooks.Get;
            m_Boxes.Add(PickupLooks.Make(looks ? looks.Package : null, looks ? looks.PackageScale : 1f, "Package", new Vector3(0.45f, 0.45f, 0.45f), new Color(0.1f, 0.6f, 0.15f)));
        }
        for (int i = 0; i < m_Boxes.Count; i++)
        {
            var s = i < d.packages.Length ? d.packages[i].P : default;
            bool on = found >= 0 && i < d.packages.Length && i < 32 && (found & (1 << i)) == 0 && CityLayout.InLab(s);
            if (m_Boxes[i].activeSelf != on) m_Boxes[i].SetActive(on);
            if (on) m_Boxes[i].transform.SetPositionAndRotation((Vector3)s + Vector3.up * (0.25f + 0.1f * Mathf.Sin(t * 2.5f)), Quaternion.Euler(0, t * 90f, 0));
        }
    }

    protected override void OnDestroy()
    {
        foreach (var go in m_Boxes) if (go != null) UnityEngine.Object.Destroy(go);
        m_Boxes.Clear();
    }
}
