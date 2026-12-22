using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

/// One "[Vice] READY ..." log line per server-side world once the game is playable: the city collision is loaded
/// (GameReady), a player has spawned, and cars and pedestrians are running. tools/smoke.ps1 waits for it in the player
/// log of the release exe and checks its numbers (factory release step). Checked once a second until it holds; logs once.
/// The line also counts the GTA loop in this world (ticket #33): mission markers and police stations from gameloop.json
/// inside the world's area (CityLayout.InLab: all of them in Main, none in MiniCity's crop), cash pickups on the ground.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
public partial class ReadyLineSystem : SystemBase
{
    /// Thresholds of "cars and peds present" (the MiniCity check, tools/minicity.sh: full cars > 3, peds + ped rows > 5).
    public const int MinCars = 4, MinPeds = 6;
    bool m_Done;
    float m_Next;

    /// What the ready line reports. Cars = full cars (ViceCar) + traffic rows (TrafficRow dummies); CarNear = the nearest
    /// full car to the first player (the own car).
    public struct Counts
    {
        public int Players, Cars, FullCars, Peds, PedRows, Missions, Cash, Police;
        public bool City;
        public float3 Player;
        public float SpawnDist, CarNear;
    }

    /// The ready line's numbers in a server world (the builder ReadyLineSystem logs and BuildSceneTests checks).
    public static Counts Measure(EntityManager em)
    {
        em.CompleteAllTrackedJobs();
        var c = new Counts { CarNear = float.MaxValue, SpawnDist = float.MaxValue };
        using var qp = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<LocalTransform>());
        using var qc = em.CreateEntityQuery(ComponentType.ReadOnly<ViceCar>(), ComponentType.ReadOnly<LocalTransform>());
        using var qr = em.CreateEntityQuery(ComponentType.ReadOnly<TrafficRow>());
        using var qw = em.CreateEntityQuery(ComponentType.ReadOnly<PedWalker>());
        using var qpr = em.CreateEntityQuery(ComponentType.ReadOnly<PedRow>());
        using var qk = em.CreateEntityQuery(ComponentType.ReadOnly<CashPickup>());
        using var qcity = em.CreateEntityQuery(ComponentType.ReadOnly<CellSceneEntry>());
        c.Players = qp.CalculateEntityCount();
        c.FullCars = qc.CalculateEntityCount();
        c.Cars = c.FullCars + qr.CalculateEntityCount();
        c.Peds = qw.CalculateEntityCount();
        c.PedRows = qpr.CalculateEntityCount();
        c.Cash = qk.CalculateEntityCount();
        c.City = qcity.CalculateEntityCount() > 0;
        var data = GameLoopData.Get;
        foreach (var m in data.missions) if (m.start != null && CityLayout.InLab(m.start.P)) c.Missions++;
        foreach (var p in data.policeStations) if (p != null && CityLayout.InLab(p.P)) c.Police++;
        if (c.Players > 0)
        {
            using var pp = qp.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var cp = qc.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            c.Player = pp[0].Position;
            for (int i = 0; i < cp.Length; i++) c.CarNear = math.min(c.CarNear, math.distance(cp[i].Position, c.Player));
            c.SpawnDist = math.distance(c.Player.xz, GameSetupSystem.SpawnPos(0).xz);
        }
        return c;
    }

    /// The log line tools/smoke.ps1 parses (key=value, invariant culture).
    public static string Line(in Counts c, float t, string world, string scene)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        return string.Format(ci, "[Vice] READY t={0:0.0} world={1} scene={2} city={3} players={4} player={5:0.0},{6:0.0},{7:0.0} spawnDist={8:0.0} " +
                                 "cars={9} carNear={10:0.0} peds={11} pedRows={12} missions={13} cash={14} police={15}",
            t, world, scene, c.City ? "loaded" : "missing", c.Players, c.Player.x, c.Player.y, c.Player.z, c.SpawnDist,
            c.Cars, c.CarNear, c.Peds, c.PedRows, c.Missions, c.Cash, c.Police);
    }

    protected override void OnUpdate()
    {
        if (m_Done || !SystemAPI.HasSingleton<GameReady>()) return;
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (now < m_Next) return;
        m_Next = now + 1f;
        var c = Measure(EntityManager);
        if (c.Players < 1 || c.FullCars < MinCars || c.Peds + c.PedRows < MinPeds) return;
        m_Done = true;
        Debug.Log(Line(c, now, World.Name, UnityEngine.SceneManagement.SceneManager.GetActiveScene().name));
    }
}
