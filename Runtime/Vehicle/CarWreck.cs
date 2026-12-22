using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Transforms;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Car health, fire and the wreck (ticket #15; old Vice hull health + wreck fuse, GTA rule). The server owns CarHealth
// (replicated): bullets, blasts and hard crashes lower it; at 25 % the engine smokes, at 0 it burns for burnTicks, then
// explodes once through the launcher blast (GunServerSystem.Blast: damage, ragdoll impulse, car push). Occupants still
// inside are thrown out and knocked down first. The wreck is dark, has no seats and goes once no player is within
// removeRadius. Numbers: gameloop.json "carWreck".
// =====================================================================================

[Serializable]
public class CarWreckRow
{
    public string source;
    public float health = 1000f;         // GTA car health
    public float smokeAt = 0.25f;        // share of health: engine smoke at or below
    public int burnTicks = 240;          // fuse: burns 4 s at 60 Hz after health 0
    public float bulletFactor = 1f;      // car damage per point of gun damage (pistol 34, rifle 20)
    public float blastDamage = 600f;     // launcher / grenade blast at the centre (falloff as the blast): two rounds wreck a car
    public float crashMinImpulse = 8000f;   // N·s: crashes below do no health damage
    public float crashDamagePerKNs = 10f;   // health per kN·s above the threshold
    public float removeRadius = 150f;    // m: a wreck with no player this close is removed
    public float ejectSpeed = 4f;        // m/s: occupants thrown out of the door
}

public partial class GameLoopData
{
    public CarWreckRow carWreck = new CarWreckRow();
}

public static class CarFire { public const byte Ok = 0, Smoking = 1, Burning = 2, Wrecked = 3; }

/// Server-owned car health and fire state (replicated).
[GhostComponent(PrefabType = GhostPrefabType.All)]
public struct CarHealth : IComponentData
{
    [GhostField(Quantization = 10), SkipResimExact] public float Health;
    [GhostField] public byte State;       // CarFire
    [GhostField] public uint FuseEnd;     // server tick of the explosion (Burning)
    public Entity LastBy;                 // server: who did the last damage (the blast's owner)

    public static CarHealth New => new CarHealth { Health = CarWreck.Row.health };
}

public static class CarWreck
{
    public static CarWreckRow Row => GameLoopData.Get.carWreck ?? new CarWreckRow();

    /// The rule: one hit. Returns false (and changes nothing) once the car burns or is a wreck.
    public static bool Hit(ref CarHealth h, float dmg, uint tick, CarWreckRow r)
    {
        if (h.State >= CarFire.Burning || !(dmg > 0f)) return false;
        h.Health = math.max(0f, h.Health - dmg);
        if (h.Health <= 0f) { h.State = CarFire.Burning; h.FuseEnd = tick + (uint)math.max(1, r.burnTicks); }
        else if (h.Health <= r.health * r.smokeAt) h.State = CarFire.Smoking;
        return true;
    }

    /// Server: damage a car (bullets, blasts, crashes all come through here).
    public static bool Damage(EntityManager em, Entity car, float dmg, Entity by, uint tick, string why)
    {
        if (!em.Exists(car) || !em.HasComponent<CarHealth>(car)) return false;
        var h = em.GetComponentData<CarHealth>(car);
        byte was = h.State;
        if (!Hit(ref h, dmg, tick, Row)) return false;
        if (by != Entity.Null) h.LastBy = by;
        em.SetComponentData(car, h);
        Logged(em.World, car, was, h, tick, why);
        return true;
    }

    public static void Logged(World w, Entity car, byte was, in CarHealth h, uint tick, string why)
    {
        if (h.State == was) return;
        EventLog.Write(w, tick, car, h.State == CarFire.Burning ? "car_fire" : "car_smoke", why, $"\"health\":{h.Health:0}");
    }

    /// Crash damage from one collision impulse (DamageImpactSystem's hits).
    public static float CrashDamage(float impulse, CarWreckRow r) => math.max(0f, impulse - r.crashMinImpulse) / 1000f * r.crashDamagePerKNs;

    public static bool IsWreck(EntityManager em, Entity car) => em.HasComponent<CarHealth>(car) && em.GetComponentData<CarHealth>(car).State == CarFire.Wrecked;

    /// Seats a vehicle offers to F / G: none on a wreck.
    public static int Seats(EntityManager em, Entity car)
    {
        if (!em.Exists(car) || !em.HasComponent<ViceCar>(car) || IsWreck(em, car)) return 0;
        byte type = em.HasComponent<VehicleKind>(car) ? em.GetComponentData<VehicleKind>(car).Type : VehicleType.Car;
        return type == VehicleType.Car ? 2 : 1;
    }
}

/// Server: burning cars explode when their fuse ends (once), occupants are thrown out and knocked down, burning traffic
/// leaves the traffic sim, far wrecks are removed. Right after the gun resolves this tick's hits, on the last built world.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup))]
[UpdateAfter(typeof(GunServerSystem))]
[UpdateBefore(typeof(PhysicsSystemGroup))]
public partial class CarWreckSystem : SystemBase
{
    [AutoStaticsCleanup]
    public static int Explosions, Ejected, Removed;
    [AutoStaticsCleanup]
    public static readonly List<Entity> Exploded = new();   // diagnostics: the cars that blew up, in order
    uint m_LastTick, m_NextSweep;

    protected override void OnUpdate()
    {
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt) || !nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        if (tick == m_LastTick) return;
        m_LastTick = tick;
        var em = EntityManager;
        CompleteDependency();

        var burning = new NativeList<Entity>(Allocator.Temp);
        var due = new NativeList<Entity>(Allocator.Temp);
        foreach (var (h, e) in SystemAPI.Query<RefRO<CarHealth>>().WithEntityAccess())
        {
            if (h.ValueRO.State != CarFire.Burning) continue;
            burning.Add(e);
            if ((int)(tick - h.ValueRO.FuseEnd) >= 0) due.Add(e);
        }
        foreach (var e in burning) LeaveTraffic(em, e, tick);
        foreach (var e in due) Explode(em, e, tick);

        if (m_NextSweep == 0 || (int)(tick - m_NextSweep) >= 0)
        {
            m_NextSweep = tick + 60;   // 1 Hz
            Sweep(em, tick);
        }
    }

    /// A burning promoted traffic car leaves traffic for good (its row respawns far away), like a car a player takes.
    void LeaveTraffic(EntityManager em, Entity car, uint tick)
    {
        if (!em.HasComponent<AutoPilot>(car)) return;
        var tr = World.GetExistingSystemManaged<TrafficSystem>();
        int row = em.GetComponentData<AutoPilot>(car).Row;
        if (tr?.Promoter != null && tr.Promoter.Cars.TryGetValue(row, out var c) && c == car) tr.Promoter.Release(row, tick);
        em.RemoveComponent<AutoPilot>(car);
        if (em.HasComponent<VehicleInput>(car)) em.SetComponentData(car, new VehicleInput());
    }

    void Explode(EntityManager em, Entity car, uint tick)
    {
        var h = em.GetComponentData<CarHealth>(car);
        h.State = CarFire.Wrecked;
        em.SetComponentData(car, h);
        var at = em.GetComponentData<LocalTransform>(car).Position;
        Entity a = Entity.Null, b = Entity.Null;
        if (em.HasComponent<ViceCar>(car))
        {
            var vc = em.GetComponentData<ViceCar>(car);
            a = Eject(em, car, vc.Driver, tick);
            b = Eject(em, car, vc.Passenger, tick);
            vc.Driver = Entity.Null; vc.Passenger = Entity.Null;
            em.SetComponentData(car, vc);
            if (vc.Kind != 0 && em.HasComponent<GhostOwner>(car)) em.SetComponentData(car, new GhostOwner { NetworkId = -1 });
        }
        if (em.HasComponent<VehicleInput>(car)) em.SetComponentData(car, new VehicleInput());
        Explosions++;
        Exploded.Add(car);
        EventLog.Write(World, tick, car, "car_explode", "fuse", $"\"x\":{at.x:0.0},\"y\":{at.y:0.0},\"z\":{at.z:0.0}");
        // the launcher's blast (damage with falloff, ragdoll impulses, car pushes); the thrown-out occupants already went down
        var gun = World.GetExistingSystemManaged<GunServerSystem>() ?? World.GetOrCreateSystemManaged<GunServerSystem>();
        if (SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pws))
            gun.Blast(em, pws.CollisionWorld, h.LastBy != Entity.Null && em.Exists(h.LastBy) ? h.LastBy : car, at + new float3(0, 0.3f, 0),
                GunDefs.Get(GunSlot.Launcher), tick, "car", a, b, car);
    }

    /// GTA: whoever still sits in the car is thrown out of their door and knocked down.
    Entity Eject(EntityManager em, Entity car, Entity p, uint tick)
    {
        if (p == Entity.Null || !em.Exists(p) || !em.HasComponent<ThirdPersonCharacterControl>(p)) return Entity.Null;
        var ctl = em.GetComponentData<ThirdPersonCharacterControl>(p);
        if (em.HasComponent<PlayerSeat>(p) && em.GetComponentData<PlayerSeat>(p).Car != car && ctl.ActCar != car) return Entity.Null;
        var cx = em.GetComponentData<LocalTransform>(car);
        float3 fwd = math.rotate(cx.Rotation, new float3(0, 0, 1)); fwd.y = 0; fwd = math.normalizesafe(fwd, new float3(0, 0, 1));
        var flat = quaternion.LookRotationSafe(fwd, math.up());
        float3 local = CharAct.DoorLocalOf(ctl.SeatSide);
        float3 door = cx.Position + math.rotate(flat, local + new float3(math.sign(local.x == 0 ? -1f : local.x) * 0.5f, 0, 0));
        door.y = cx.Position.y - CharAct.RideOf(ctl.SeatSide) + 0.15f;
        float3 outward = math.normalizesafe(new float3(door.x - cx.Position.x, 0, door.z - cx.Position.z), -math.rotate(flat, new float3(1, 0, 0)));
        ctl.Seated = 0; ctl.Act = CharAct.None; ctl.ActCar = Entity.Null; ctl.Cover = 0; ctl.Push = 0; ctl.PushOn = Entity.Null;
        em.SetComponentData(p, ctl);
        if (em.HasComponent<PlayerSeat>(p)) em.SetComponentData(p, new PlayerSeat());
        em.SetComponentData(p, LocalTransform.FromPositionRotation(door, quaternion.LookRotationSafe(-outward, math.up())));
        var row = CarWreck.Row;
        if (em.HasComponent<Unity.CharacterController.KinematicCharacterBody>(p))
        {
            var kb = em.GetComponentData<Unity.CharacterController.KinematicCharacterBody>(p);
            kb.RelativeVelocity = outward * row.ejectSpeed + new float3(0, 2f, 0); kb.IsGrounded = false;
            em.SetComponentData(p, kb);
        }
        if (em.HasComponent<RagdollTrigger>(p))
        {
            var trig = em.GetComponentData<RagdollTrigger>(p);
            RagdollAuthoritySystem.Write(ref trig, TriggerKind.KnockOut, RigDef.Chest, outward * row.ejectSpeed, door + new float3(0, 1f, 0), tick);   // KnockOut: the impulse is the hips velocity
            em.SetComponentData(p, trig);
        }
        Ejected++;
        EventLog.Write(World, tick, p, "car_eject", "explode", $"\"car\":\"{car.Index}:{car.Version}\"");
        return p;
    }

    /// 1 Hz: wrecks with no player within removeRadius go (out of the connections' entity groups first).
    void Sweep(EntityManager em, uint tick)
    {
        var players = new NativeList<float3>(Allocator.Temp);
        foreach (var xf in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<PlayerTag>()) players.Add(xf.ValueRO.Position);
        float r = CarWreck.Row.removeRadius;
        var gone = new NativeList<Entity>(Allocator.Temp);
        foreach (var (h, xf, e) in SystemAPI.Query<RefRO<CarHealth>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            if (h.ValueRO.State != CarFire.Wrecked) continue;
            bool near = false;
            foreach (var p in players) if (math.distance(p.xz, xf.ValueRO.Position.xz) <= r) { near = true; break; }
            if (!near) gone.Add(e);
        }
        if (gone.Length == 0) return;
        foreach (var (leg, conn) in SystemAPI.Query<DynamicBuffer<LinkedEntityGroup>>().WithAll<NetworkId>().WithEntityAccess())
            for (int i = leg.Length - 1; i >= 0; i--) if (gone.Contains(leg[i].Value)) leg.RemoveAt(i);
        foreach (var link in SystemAPI.Query<RefRW<PlayerLink>>()) if (gone.Contains(link.ValueRO.Car)) link.ValueRW.Car = Entity.Null;
        foreach (var e in gone)
        {
            EventLog.Write(World, tick, e, "car_wreck_removed", "far");
            em.DestroyEntity(e);
            Removed++;
        }
    }
}
