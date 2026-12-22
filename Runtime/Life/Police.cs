using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

namespace ViceLife
{
    /// Server: the police response to wanted stars (GTA: more cops and patrol cars per star, re3 CWanted m_MaxCops /
    /// m_MaximumLawEnforcerVehicles, the counts are data in gameloop.json). This only places bodies and facts; the BS
    /// Brain brains decide what they do:
    /// - foot cops: Cop brain NPCs spawned on a pavement 45-80 m from the most wanted player; a dispatch call at the
    ///   player's last known place every few seconds is their Backup fact; they chase on sight (Chase state) and a landed
    ///   hit on a wanted player on foot busts them (GameLoopRules.PoliceHit).
    /// - patrol cars: promoted traffic cars near the player turn into police cars: the car's ViceLife.Car siren (other
    ///   drivers see it: Siren fact -> PullOver), the NPC driver joins the police (ChaseT fact on sight) and gets the
    ///   player's place as its destination (Dest / DestDist facts -> GoTo). A car that arrives lets a foot cop out.
    /// Fewer stars: the extra cops and cars go back to normal once no player is near them.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(LifeGroup))]
    public partial class PoliceDispatchSystem : SystemBase
    {
        [AutoStaticsCleanup]
        public static int FootSpawned, CarsMade, BailOuts, Calls, MaxCopsAlive, MaxCarsAlive;
        [AutoStaticsCleanup]
        public static readonly List<Entity> Cops = new();
        [AutoStaticsCleanup]
        public static readonly Dictionary<Entity, (Entity driver, byte color, byte bailed)> Cars = new();
        float m_Next, m_NextCall;
        uint m_Seed = 1;

        protected override void OnCreate()
        {
            if (!LifeBootSystem.Active) { Enabled = false; return; }
            RequireForUpdate<SimClock>(); RequireForUpdate<GamePrefabs>();
            Cops.Clear(); Cars.Clear();
        }

        protected override void OnUpdate()
        {
            var em = EntityManager;
            var clock = SystemAPI.GetSingleton<SimClock>();
            if (clock.T < m_Next) return;
            m_Next = clock.T + 0.5f;
            var data = GameLoopData.Get;
            var single = SystemAPI.GetSingletonEntity<SimClock>();
            uint tick = SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick;

            // the most wanted player is the target; every player counts for "someone near"
            Entity target = Entity.Null; int stars = 0; float3 tp = default; int tpid = 0;
            var players = new List<float3>();
            foreach (var (w, xf, pid, seat, e) in SystemAPI.Query<RefRO<Wanted>, RefRO<LocalTransform>, RefRO<Pid>, RefRO<PlayerSeat>>().WithAll<PlayerTag>().WithEntityAccess())
            {
                var p = xf.ValueRO.Position;
                var car = seat.ValueRO.Car;
                if (car != Entity.Null && em.Exists(car) && em.HasComponent<LocalTransform>(car)) p = em.GetComponentData<LocalTransform>(car).Position;
                players.Add(p);
                if (w.ValueRO.Stars > stars) { stars = w.ValueRO.Stars; target = e; tp = p; tpid = pid.ValueRO.Value; }
            }
            var row = data.WantedRow(stars);

            // ---- foot cops
            for (int i = Cops.Count - 1; i >= 0; i--)
                if (!em.Exists(Cops[i]) || em.GetComponentData<MeleeBody>(Cops[i]).Dead != 0) Cops.RemoveAt(i);   // dead bodies stay where they fell
            if (stars > 0 && Cops.Count < row.footCops && Spot(tp, data, out var at))
            {
                var ids = em.GetComponentData<IdMap>(single).Map;
                var cop = LifeBootSystem.Npc(em, SystemAPI.GetSingleton<GamePrefabs>().PedFull, ids, at, ActorKind.Cop, BrainType.Cop, 1, LifeKinds.LookCop, tick, true);
                Cops.Add(cop); FootSpawned++;
            }
            for (int i = Cops.Count - 1; i >= 0 && Cops.Count > row.footCops; i--)
                if (Far(em.GetComponentData<LocalTransform>(Cops[i]).Position, players, 60f)) { em.DestroyEntity(Cops[i]); Cops.RemoveAt(i); }
            for (int i = Cops.Count - 1; i >= 0; i--)
                if (Far(em.GetComponentData<LocalTransform>(Cops[i]).Position, players, data.copDespawn)) { em.DestroyEntity(Cops[i]); Cops.RemoveAt(i); }
            // dispatch: where the target is (their Backup fact)
            if (stars > 0 && clock.T >= m_NextCall)
            {
                m_NextCall = clock.T + data.dispatchEvery;
                var calls = em.GetBuffer<DispatchCall>(single);
                calls.Add(new DispatchCall { Pos = tp, T = clock.T, Suspect = tpid, Caller = 0, Kind = 2 });
                while (calls.Length > 64) calls.RemoveAt(0);
                Calls++;
            }

            // ---- patrol cars
            var drop = new List<Entity>();
            foreach (var kv in Cars) if (!em.Exists(kv.Key) || !em.HasComponent<AutoPilot>(kv.Key) || !em.Exists(kv.Value.driver)) drop.Add(kv.Key);
            foreach (var car in drop) Revert(em, car);
            if (stars > 0 && Cars.Count < row.policeCars) Convert(em, tp, data);
            if (Cars.Count > row.policeCars)
                foreach (var car in new List<Entity>(Cars.Keys))
                    if (Cars.Count > row.policeCars && Far(em.GetComponentData<LocalTransform>(car).Position, players, 60f)) Revert(em, car);
            foreach (var car in new List<Entity>(Cars.Keys))
            {
                var (driver, color, bailed) = Cars[car];
                var cp = em.GetComponentData<LocalTransform>(car).Position;
                if (Far(cp, players, data.copDespawn)) { Revert(em, car); continue; }
                em.SetComponentData(driver, new Autopilot { Dest = tp, On = (byte)(stars > 0 ? 1 : 0) });
                float v = em.HasComponent<PhysicsVelocity>(car) ? math.length(em.GetComponentData<PhysicsVelocity>(car).Linear) : 0;
                if (stars > 0 && bailed == 0 && v < 3f && math.distance(cp.xz, tp.xz) < data.bailOutDist)
                {   // GTA: the patrol car stops by you and a cop gets out
                    var ids = em.GetComponentData<IdMap>(single).Map;
                    var side = math.rotate(em.GetComponentData<LocalTransform>(car).Rotation, new float3(-2f, 0, 0));
                    var cop = LifeBootSystem.Npc(em, SystemAPI.GetSingleton<GamePrefabs>().PedFull, ids, cp + side, ActorKind.Cop, BrainType.Cop, 1, LifeKinds.LookCop, tick, true);
                    Cops.Add(cop); BailOuts++;
                    Cars[car] = (driver, color, 1);
                }
            }
            MaxCopsAlive = math.max(MaxCopsAlive, Cops.Count); MaxCarsAlive = math.max(MaxCarsAlive, Cars.Count);
        }

        /// A pavement spot copSpawnMin..copSpawnMax m from p that streams in here, ideally out of the player's way.
        bool Spot(float3 p, GameLoopData d, out float3 at)
        {
            var rng = new Unity.Mathematics.Random((m_Seed = m_Seed * 1664525u + 1013904223u) | 1u);
            for (int k = 0; k < 12; k++)
            {
                float ang = rng.NextFloat(0, math.PI * 2), r = rng.NextFloat(d.copSpawnMin, d.copSpawnMax);
                var q = p + new float3(math.cos(ang) * r, 0, math.sin(ang) * r);
                if (!CityLayout.InLab(q) || math.abs(q.x) > Town.Extent * 0.5f || math.abs(q.z) > Town.Extent * 0.5f) continue;
                int block = Lanes.BlockOf(q);
                Lanes.PedPose(block, Lanes.Project(block, q, Lanes.PedOffset, Lanes.PedCorner), out at, out _);
                if (CityLayout.InLab(at) && math.distance(at.xz, p.xz) > d.copSpawnMin * 0.6f) return true;
            }
            at = default; return false;
        }

        static bool Far(float3 p, List<float3> players, float dist)
        {
            foreach (var q in players) if (math.distance(p.xz, q.xz) < dist) return false;
            return true;
        }

        void Convert(EntityManager em, float3 tp, GameLoopData d)
        {
            Entity best = Entity.Null, bestDriver = Entity.Null; float bd = float.MaxValue;
            foreach (var (drv, e) in SystemAPI.Query<RefRO<DriverOf>>().WithEntityAccess())
            {
                var car = drv.ValueRO.Car;
                if (Cars.ContainsKey(car) || !em.Exists(car) || !em.HasComponent<AutoPilot>(car) || !em.HasComponent<ViceCar>(car)) continue;
                float k = math.distance(em.GetComponentData<LocalTransform>(car).Position.xz, tp.xz);
                if (k < d.carPickMin || k > d.carPickMax || k >= bd) continue;
                bd = k; best = car; bestDriver = e;
            }
            if (best == Entity.Null) return;
            var vc = em.GetComponentData<ViceCar>(best);
            Cars[best] = (bestDriver, vc.Color, 0);
            vc.Color = GameLoopRules.PoliceColor; em.SetComponentData(best, vc);
            if (em.HasComponent<Car>(best)) em.SetComponentData(best, new Car { Police = 1, Siren = 1 }); else em.AddComponentData(best, new Car { Police = 1, Siren = 1 });
            var a = em.GetComponentData<Actor>(bestDriver); a.Faction = 1; a.Armed = 1; em.SetComponentData(bestDriver, a);
            var b = em.GetComponentData<Brainy>(bestDriver); b.Pinned = 1; em.SetComponentData(bestDriver, b);
            em.AddComponentData(bestDriver, new Autopilot { Dest = tp, On = 1 });
            CarsMade++;
            Debug.Log($"[Vice] POLICE car {best} ({bd:0} m from the target)");
        }

        void Revert(EntityManager em, Entity car)
        {
            if (!Cars.TryGetValue(car, out var c)) return;
            Cars.Remove(car);
            if (em.Exists(car))
            {
                if (em.HasComponent<Car>(car)) em.RemoveComponent<Car>(car);
                if (em.HasComponent<ViceCar>(car)) { var vc = em.GetComponentData<ViceCar>(car); vc.Color = c.color; em.SetComponentData(car, vc); }
            }
            if (em.Exists(c.driver))
            {
                var a = em.GetComponentData<Actor>(c.driver); a.Faction = 0; a.Armed = 0; em.SetComponentData(c.driver, a);
                var b = em.GetComponentData<Brainy>(c.driver); b.Pinned = 0; em.SetComponentData(c.driver, b);
                if (em.HasComponent<Autopilot>(c.driver)) em.RemoveComponent<Autopilot>(c.driver);
            }
        }
    }
}
