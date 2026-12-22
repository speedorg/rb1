using Unity.Burst;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Transforms;
using UnityEngine.InputSystem;
using Unity.Scripting.LifecycleManagement;

/// Input -> character control, every predicted tick (server once, owner client on every re-simulation).
[BurstCompile]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
public partial struct PlayerControlSystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        uint tick = SystemAPI.TryGetSingleton<NetworkTime>(out var nt) && nt.ServerTick.IsValid ? nt.ServerTick.TickIndexForValidTick : 0;
        foreach (var (inp, ctl, gun, cc, xf, kbody) in SystemAPI.Query<RefRO<CharInput>, RefRW<ThirdPersonCharacterControl>, RefRO<Gun>, RefRO<ThirdPersonCharacterComponent>, RefRO<LocalTransform>, RefRO<KinematicCharacterBody>>().WithAll<PlayerTag, Simulate>())
        {
            var i = inp.ValueRO;
            var m = i.Move;
            float l = math.length(m);
            if (l > 1f) m /= l;
            ref var c = ref ctl.ValueRW;
            c.MoveVector = new float3(m.x, 0, m.y);
            // crouch (slice 1): a predicted toggle; sprinting or jumping stands up (GTA V stealth); the capsule follows in the
            // processor, which stands up only with head room
            bool acting = CharAct.ActRunning(c, tick);
            float hs = math.length(kbody.ValueRO.RelativeVelocity.xz);
            ulong st = AbilityRules.State(c, kbody.ValueRO.IsGrounded, tick, acting), granted = AbilityRules.Granted(cc.ValueRO);
            bool slide = i.Crouch.IsSet && i.Sprint != 0 && !(i.Weapon != GunSlot.Fists && i.Weapon < GunSlot.Count && i.Aim != 0) && l > 0.1f && hs >= CharAct.SlideMin
                         && AbilityRules.Why(Ab.Slide, st, granted) < 0;
            if (slide)
            {   // sprint slide (slice 12): crouch while sprinting; keeps standing afterwards (sprint stands up anyway)
                c.Act = CharAct.Slide; c.ActTick = tick; c.ActLen = 0; c.WantCrouch = 0; c.ActH = math.min(hs, CharAct.SlideMax); acting = true;
                c.ActDir = math.normalizesafe(new float3(kbody.ValueRO.RelativeVelocity.x, 0, kbody.ValueRO.RelativeVelocity.z), math.forward(xf.ValueRO.Rotation));
            }
            c.LetGo = i.Crouch.IsSet && AbilityRules.Why(Ab.LetGo, st, granted) < 0;                       // hanging (slice 8): crouch lets go of the ledge
            if (i.Crouch.IsSet && !slide && !(c.Act == CharAct.Slide && acting) && AbilityRules.Why(Ab.Crouch, st, granted) < 0) c.WantCrouch = (byte)(c.WantCrouch ^ (byte)(i.Crouch.Count & 1));   // two presses in one update cancel
            // jump while crouched = roll (BSCharacter main; slice 2): along the move, else along the facing
            if (i.Jump.IsSet && c.Crouched != 0 && AbilityRules.Why(Ab.Roll, AbilityRules.State(c, kbody.ValueRO.IsGrounded, tick, acting), granted) < 0)
            {
                c.Act = CharAct.Roll; c.ActTick = tick; acting = true;
                c.ActDir = l > 0.1f ? new float3(m.x, 0, m.y) / math.max(l, 1f) : math.forward(xf.ValueRO.Rotation);   // the rolled-back body facing
                c.ActDir = math.normalizesafe(c.ActDir, new float3(0, 0, 1));
            }
            else if (c.WantCrouch != 0 && i.Sprint != 0 && l > 0.1f) c.WantCrouch = 0;
            c.Jump = i.Jump.IsSet && (c.Crouched == 0 || c.Cover == 1 || c.Hang != 0 || c.Ladder != 0 || c.Swim != 0 || c.Para != 0 || c.Climb != 0) && !acting && c.Push == 0;   // in low cover, jump vaults over it
            bool armedNow = i.Weapon != GunSlot.Fists && i.Weapon < GunSlot.Count;
            c.CoverPress = i.Cover.IsSet && armedNow && AbilityRules.Why(Ab.Cover, AbilityRules.State(c, kbody.ValueRO.IsGrounded, tick, acting), granted) < 0;
            if (c.Cover != 0 && (!armedNow || i.Sprint != 0)) c.CoverPress = true;   // holstering or sprinting leaves cover (raw input: crouch clears Sprint)
            // UCC feel: Adventure (face the move) unarmed; Combat (face the aim, strafe) while aiming, firing, just after a
            // shot, armed in top view, or in first person. Aim walks; no sprint while aiming; backwards x0.7.
            bool armed = i.Weapon != GunSlot.Fists && i.Weapon < GunSlot.Count;
            bool recent = tick != 0 && gun.ValueRO.Shots != 0 && tick - gun.ValueRO.LastShotTick < 45;
            bool strafe = i.View == ViewMode.First || (armed && (i.Aim != 0 || i.Fire != 0 || recent || i.View == ViewMode.Top));
            bool pop = c.Cover != 0 && armed && (i.Aim != 0 || i.Fire != 0 || i.FirePress.IsSet || recent || gun.ValueRO.PendingPress != 0);   // a held-back press stays up until it fires
            c.CoverPop = pop;
            if (c.Cover != 0 && !pop) strafe = false;                   // in cover: face the wall, slide along it
            if (c.Swim != 0 || c.Para != 0) strafe = false;                             // swimming faces the stroke
            c.Strafe = (byte)(strafe ? 1 : 0);
            float yaw = math.isfinite(i.AimYaw) ? math.radians(i.AimYaw) : 0f;
            c.FaceYaw = yaw;
            c.Pitch = math.isfinite(i.AimPitch) ? math.radians(i.AimPitch) : 0f;
            float scale = 1f;
            if (strafe)
            {
                float back = math.dot(c.MoveVector, new float3(math.sin(yaw), 0, math.cos(yaw)));
                if (back < 0f) scale *= math.lerp(1f, 0.7f, math.saturate(-back / math.max(l, 1e-3f)));
            }
            if (armed && i.Aim != 0) scale *= 0.36f;                     // ~2 m/s: the aim-walk clips
            if (c.Crouched != 0) scale = math.min(scale, cc.ValueRO.CrouchSpeedScale);
            c.SpeedScale = scale;
            c.Sprint = i.Sprint != 0 && !(armed && i.Aim != 0) && c.Crouched == 0;
        }
    }
}

/// Seated players ride with their car (after the physics step moved it).
[BurstCompile]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderLast = true)]
public partial struct SeatFollowSystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var xfs = SystemAPI.GetComponentLookup<LocalTransform>(false);
        uint tick = SystemAPI.TryGetSingleton<NetworkTime>(out var nt) && nt.ServerTick.IsValid ? nt.ServerTick.TickIndexForValidTick : 0;
        foreach (var (seat, ctl, e) in SystemAPI.Query<RefRO<PlayerSeat>, RefRW<ThirdPersonCharacterControl>>().WithAll<PlayerTag, Simulate>().WithEntityAccess())
        {
            var car = seat.ValueRO.Car;
            ref var c = ref ctl.ValueRW;
            if (c.Seated == 0 || car == Entity.Null || !xfs.HasComponent(car)) continue;
            var cx = xfs[car];
            var px = xfs[e];
            float3 local = CharAct.SeatLocalOf(c.SeatSide);   // the seat row (car, bike, boat)
            if (c.Act == CharAct.Shuffle)
            {   // slice 9 part 2: sliding across from the passenger seat to the driver seat
                uint k = tick - c.ActTick;
                if (tick == 0 || k >= CharAct.ShuffleTicks) c.Act = CharAct.None;
                else local = math.lerp(CharAct.PassengerSeatLocal, CharAct.SeatLocal, math.smoothstep(0f, 1f, k / (float)CharAct.ShuffleTicks));
            }
            px.Position = cx.Position + math.rotate(cx.Rotation, local);
            px.Rotation = cx.Rotation;
            xfs[e] = px;
        }
    }
}

/// Server: enter / exit cars on the Interact input event (server decision, replicated through Seated + PlayerSeat).
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(PredictedSimulationSystemGroup))]
[UpdateBefore(typeof(PredictedFixedStepSimulationSystemGroup))]
public partial class PlayerInteractSystem : SystemBase
{
    protected override void OnCreate() => RequireForUpdate<GameTuning>();

    protected override void OnUpdate()
    {
        var em = EntityManager;
        var tun = SystemAPI.GetSingleton<GameTuning>();
        uint tick = SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick;
        var players = SystemAPI.QueryBuilder().WithAll<PlayerTag, CharInput, PlayerSeat, ThirdPersonCharacterControl>().Build().ToEntityArray(Allocator.Temp);
        foreach (var pk in SystemAPI.Query<RefRW<Pickup>>())
        {   // a reservation whose taker stopped before the grab (knocked, killed, gone) frees the pack (Sol slice-12)
            var by = pk.ValueRO.By;
            if (by == Entity.Null || pk.ValueRO.Done != 0) continue;
            if (!em.Exists(by) || !em.HasComponent<ThirdPersonCharacterControl>(by) || em.GetComponentData<ThirdPersonCharacterControl>(by).Act != CharAct.Pickup)
            { pk.ValueRW.TakenUntil = 0; pk.ValueRW.By = Entity.Null; }
        }
        foreach (var p in players)
        {
            var seat = em.GetComponentData<PlayerSeat>(p);
            var ctl = em.GetComponentData<ThirdPersonCharacterControl>(p);
            // car jack (slice 9): the kicked-out driver goes down at the door; a traffic car's driver is thrown out as a ped
            if (ctl.Act == CharAct.Jacked && ctl.ActLen == 0 && tick - ctl.ActTick >= CharAct.TicksOf(ctl) - 2)
            {
                ctl.ActLen = 1; em.SetComponentData(p, ctl);
                if (em.HasComponent<RagdollTrigger>(p))
                {
                    var trig = em.GetComponentData<RagdollTrigger>(p);
                    float3 outward = math.rotate(quaternion.LookRotationSafe(ctl.ActDir, math.up()), new float3(-1, 0, 0));
                    RagdollAuthoritySystem.Write(ref trig, TriggerKind.Shove, 0, outward * 250f, em.GetComponentData<LocalTransform>(p).Position + new float3(0, 1f, 0), tick);
                    em.SetComponentData(p, trig);
                }
            }
            if (ctl.Act == CharAct.Pickup && ctl.ActLen == 0 && tick - ctl.ActTick >= CharAct.PickupGrab && tick - ctl.ActTick < CharAct.PickupTicks)
            {   // slice 11 part 2: the hand reaches the item (Sol slice-12: only alive, up and on the spot)
                ctl.ActLen = 1;
                float3 at = em.GetComponentData<LocalTransform>(p).Position, stand = ctl.ActPos - ctl.ActDir * CharAct.PickupStand;
                bool haveCfg = SystemAPI.TryGetSingleton<MeleeConfig>(out var mc);
                bool ok = haveCfg && ctl.Knocked == 0 && math.distance(at.xz, stand.xz) < 0.3f && em.HasComponent<MeleeBody>(p) && em.GetComponentData<MeleeBody>(p).Dead == 0;
                foreach (var pk in SystemAPI.Query<RefRW<Pickup>>())
                {
                    if (pk.ValueRO.By != p || pk.ValueRO.Done != 0) continue;
                    if (ok) pk.ValueRW.Done = 1; else { pk.ValueRW.TakenUntil = 0; pk.ValueRW.By = Entity.Null; }
                }
                if (ok)
                {
                    var b = em.GetComponentData<MeleeBody>(p); b.Health = mc.Blob.Value.HealthMax; em.SetComponentData(p, b);
                    EventLog.Write(World, tick, p, "pickup", "health", "");
                }
                else ctl.Act = CharAct.None;
                em.SetComponentData(p, ctl);
            }
            if (ctl.Act == CharAct.CarIn && ctl.ActLen >= 2 && tick - ctl.ActTick >= CharAct.CarAlignTicks + 40)
            {
                ctl.ActLen = 1; em.SetComponentData(p, ctl);
                EjectNpcDriver(em, ctl, tick);
            }
            // reservation upkeep (Sol slice-4): a cancelled entry (knockdown) frees the seat; a vanished car drops its driver
            bool carOk = seat.Car != Entity.Null && em.Exists(seat.Car) && em.HasComponent<ViceCar>(seat.Car);
            if (seat.Car != Entity.Null && ((ctl.Seated == 0 && ctl.Act != CharAct.CarIn) || !carOk))
            {
                if (carOk) Release(em, seat.Car, p);
                em.SetComponentData(p, new PlayerSeat());
                if (ctl.Act == CharAct.CarIn) ctl.Act = CharAct.None;
                ctl.Seated = 0; em.SetComponentData(p, ctl);
                continue;
            }
            if (ctl.Push == 0 && ctl.PushOn != Entity.Null) { ctl.PushOn = Entity.Null; em.SetComponentData(p, ctl); }   // let go (crouch, knockdown)
            var cin = em.GetComponentData<CharInput>(p);
            if (!cin.Interact.IsSet && !cin.Passenger.IsSet) continue;
            if (ctl.Push != 0)
            {   // F lets go of the crate
                if (cin.Interact.IsSet) { ctl.Push = 0; ctl.PushOn = Entity.Null; em.SetComponentData(p, ctl); }
                continue;
            }
            if (ctl.Seated != 0)
            {   // a press sent before the seat was reached must not throw the player straight out again
                if (ctl.Act == CharAct.Shuffle) continue;
                if (cin.Passenger.IsSet && ctl.SeatSide == 1) TryShuffle(p, seat.Car, tick);
                else if (cin.Interact.IsSet && tick - ctl.ActTick > (ctl.ActLen == 4 ? CharAct.ShuffleTicks : CharAct.CarInTicks + (ctl.ActLen >= 1 ? CharAct.JackTicks : 0u)) + 20) Exit(p, seat.Car, tick);
            }
            else if (ctl.Knocked == 0 && cin.Passenger.IsSet) TryEnterPassenger(p, tun.EnterCarRadius, tick);
            else if (ctl.Knocked == 0 && !TryPickup(p, tick) && !TryPush(p, tick)) TryEnter(p, tun.EnterCarRadius, tick);
        }
    }

    /// F next to an untaken pickup the player can use (a health pack when hurt): the server reserves it and starts the act.
    bool TryPickup(Entity p, uint tick)
    {
        var em = EntityManager;
        var ctl = em.GetComponentData<ThirdPersonCharacterControl>(p);
        if (CharAct.Running(ctl, tick) || ctl.Seated != 0) return false;
        var pos = em.GetComponentData<LocalTransform>(p).Position;
        if (!em.HasComponent<MeleeBody>(p) || !SystemAPI.TryGetSingleton<MeleeConfig>(out var mc)) return false;
        var body = em.GetComponentData<MeleeBody>(p);
        if (body.Dead != 0 || body.Health >= mc.Blob.Value.HealthMax) return false;   // GTA: no health pack at full health
        foreach (var (pk, xf) in SystemAPI.Query<RefRW<Pickup>, RefRO<LocalTransform>>())
        {
            float3 to = xf.ValueRO.Position - pos;
            if (tick < pk.ValueRO.TakenUntil || math.abs(to.y) > 1f || math.length(to.xz) > CharAct.PickupReach) continue;
            if (SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pws)
                && !MeleeControlSystem.ClearLine(pws.CollisionWorld, pos + new float3(0, 0.9f, 0), xf.ValueRO.Position + new float3(0, 0.3f, 0))) continue;   // not through walls
            pk.ValueRW.TakenUntil = tick + CharAct.PickupRespawn; pk.ValueRW.By = p; pk.ValueRW.Done = 0;
            to.y = 0;
            ctl.Act = CharAct.Pickup; ctl.ActTick = tick; ctl.ActLen = 0; ctl.ActPos = xf.ValueRO.Position;
            ctl.ActDir = math.normalizesafe(to, math.forward(em.GetComponentData<LocalTransform>(p).Rotation));
            ctl.WantCrouch = 0; ctl.Cover = 0;
            em.SetComponentData(p, ctl);
            return true;
        }
        return false;
    }

    /// F facing a crate side within reach, on the ground: the server hands it over (one pusher per crate); the push axis
    /// is the crate's face normal into it, the stand spot PushHold behind its centre.
    bool TryPush(Entity p, uint tick)
    {
        var em = EntityManager;
        var ctl = em.GetComponentData<ThirdPersonCharacterControl>(p);
        if (CharAct.Running(ctl, tick) || ctl.Seated != 0 || ctl.Swim != 0 || !em.GetComponentData<KinematicCharacterBody>(p).IsGrounded) return false;
        var xf = em.GetComponentData<LocalTransform>(p);
        float3 pos = xf.Position, face = math.forward(xf.Rotation); face.y = 0;
        foreach (var (cx, e) in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<PushCrate>().WithEntityAccess())
        {
            float3 to = cx.ValueRO.Position - pos;
            if (math.abs(to.y - CharAct.CrateHalf) > 0.4f || math.length(to.xz) > CharAct.PushHold + CharAct.PushReach) continue;
            bool held = false;
            foreach (var other in SystemAPI.Query<RefRO<ThirdPersonCharacterControl>>()) if (other.ValueRO.Push != 0 && other.ValueRO.PushOn == e) held = true;
            if (held) continue;
            float3 local = math.rotate(math.inverse(cx.ValueRO.Rotation), -to);   // the player in crate space
            float3 n = math.abs(local.x) > math.abs(local.z) ? new float3(math.sign(local.x), 0, 0) : new float3(0, 0, math.sign(local.z));
            float lateral = math.abs(n.x) > 0 ? math.abs(local.z) : math.abs(local.x);
            if (lateral > CharAct.CrateHalf || math.dot(local, n) > CharAct.CrateHalf + CharAct.PushReach) continue;   // beside a face, close to it
            float3 dir = -math.rotate(cx.ValueRO.Rotation, n); dir.y = 0; dir = math.normalizesafe(dir);
            if (math.dot(math.normalizesafe(face), dir) < 0.3f) continue;                                                // facing the crate
            if (SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pws)
                && !MeleeControlSystem.ClearLine(pws.CollisionWorld, pos + new float3(0, 0.9f, 0), cx.ValueRO.Position)) continue;   // not through walls (Sol slice-19)
            ctl.Push = 1; ctl.PushOn = e; ctl.ActDir = dir; ctl.ActTick = tick; ctl.Act = CharAct.None; ctl.Cover = 0; ctl.WantCrouch = 0;
            ctl.ActPos = new float3(cx.ValueRO.Position.x, pos.y, cx.ValueRO.Position.z) - dir * CharAct.PushHold;
            em.SetComponentData(p, ctl);
            EventLog.Write(World, tick, p, "push_grab", "interact", $"\"crate\":\"{e.Index}:{e.Version}\"");
            return true;
        }
        return false;
    }

    void TryEnter(Entity p, float radius, uint tick)
    {
        var em = EntityManager;
        var pos = em.GetComponentData<LocalTransform>(p).Position;
        Entity best = Entity.Null; float bestD = radius;
        foreach (var (xf, car, e) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<ViceCar>>().WithEntityAccess())
        {
            var drv = car.ValueRO.Driver;
            if (drv == p || CarWreck.Seats(em, e) == 0) continue;   // #15: a wreck has no seats
            if (drv != Entity.Null && em.Exists(drv) && (!em.HasComponent<ThirdPersonCharacterControl>(drv) || em.GetComponentData<ThirdPersonCharacterControl>(drv).Seated == 0)) continue;   // getting in or out: wait
            if (em.HasComponent<PhysicsVelocity>(e) && math.length(em.GetComponentData<PhysicsVelocity>(e).Linear) > CharAct.CarEntrySpeed) continue;   // slow or stopped cars only (slice 9)
            float d = math.distance(xf.ValueRO.Position, pos);
            if (d < bestD) { bestD = d; best = e; }
        }
        if (best == Entity.Null) best = TakeRow(p, pos, bestD, tick);   // #12: a stopped lane dummy (not promoted: budget full or out of range) becomes its car
        if (best == Entity.Null) return;
        if (CharAct.Running(em.GetComponentData<ThirdPersonCharacterControl>(p), tick)) return;
        var victim = em.GetComponentData<ViceCar>(best).Driver;
        if (npc0(best) && CountFullPeds() >= PedSystem.MaxFullPeds) return;   // no room for the thrown-out driver: no jack now
        if (victim != Entity.Null && !em.Exists(victim)) victim = Entity.Null;
        bool npc = victim == Entity.Null && em.HasComponent<AutoPilot>(best);   // promoted traffic: its driver has no body yet
        int spot = 0;
        if (victim != Entity.Null)
        {   // Sol slice-10: pick the victim's clear spot from the live door first; every spot blocked = no jack
            DoorPath(em, best, pos.y, out var door, out var f, out _);     // Sol slice-11: the exact door Enter assigns
            var fl = quaternion.LookRotationSafe(f, math.up());
            for (spot = 0; spot < 3 && !SpotClear(em, door + math.rotate(fl, VictimSpot(spot)), best, victim, p); spot++) { }
            if (spot == 3) return;
        }
        Detach(em, p, best);
        Enter(em, p, best, tick);
        if (victim != Entity.Null || npc)
        {
            var ctl = em.GetComponentData<ThirdPersonCharacterControl>(p);
            ctl.ActLen = npc ? 2 : 1; em.SetComponentData(p, ctl);
        }
        if (victim != Entity.Null)
        {   // the seated driver is pulled out over the same ticks (GTA V: the victim leaves as the jacker gets the door)
            var vc = em.GetComponentData<ThirdPersonCharacterControl>(victim);
            var mine = em.GetComponentData<ThirdPersonCharacterControl>(p);
            var vflat = quaternion.LookRotationSafe(mine.ActDir, math.up());
            float3 vend = mine.ActPos + math.rotate(vflat, VictimSpot(spot));      // beside the jacker, else ahead, else behind (checked above)
            vc.Seated = 0; vc.Act = CharAct.Jacked; vc.ActTick = tick; vc.ActCar = Entity.Null; vc.ActPos = vend; vc.ActDir = mine.ActDir; vc.ActH = mine.ActH; vc.ActLen = 0;
            em.SetComponentData(victim, vc);
            em.SetComponentData(victim, new PlayerSeat());
            EventLog.Write(World, tick, p, "jack_car", "interact", $"\"victim\":\"{victim.Index}:{victim.Version}\"");
        }
        EventLog.Write(World, tick, p, npc ? "jack_traffic" : "enter_car", "interact", $"\"car\":\"{best.Index}:{best.Version}\"");
    }

    static bool Taken(EntityManager em, Entity who) => who != Entity.Null && em.Exists(who) && em.HasComponent<ThirdPersonCharacterControl>(who);

    /// G beside a car with a free passenger seat (player cars and stopped player-driven cars; not traffic): the server
    /// reserves the seat and the right-door entry runs as the predicted CarIn act along the mirrored path.
    void TryEnterPassenger(Entity p, float radius, uint tick)
    {
        var em = EntityManager;
        if (CharAct.Running(em.GetComponentData<ThirdPersonCharacterControl>(p), tick)) return;
        var pos = em.GetComponentData<LocalTransform>(p).Position;
        Entity best = Entity.Null; float bestD = radius;
        foreach (var (xf, car, e) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<ViceCar>>().WithEntityAccess())
        {
            if (car.ValueRO.Driver == p || Taken(em, car.ValueRO.Passenger) || em.HasComponent<AutoPilot>(e) || CarWreck.Seats(em, e) < 2) continue;   // #15: none on a wreck
            if (em.HasComponent<VehicleKind>(e) && em.GetComponentData<VehicleKind>(e).Type != VehicleType.Car) continue;   // bike / boat drafts: no passenger seat yet
            if (em.HasComponent<PhysicsVelocity>(e) && math.length(em.GetComponentData<PhysicsVelocity>(e).Linear) > CharAct.CarEntrySpeed) continue;
            float d = math.distance(xf.ValueRO.Position, pos);
            if (d < bestD) { bestD = d; best = e; }
        }
        if (best == Entity.Null) return;
        var vc = em.GetComponentData<ViceCar>(best); vc.Passenger = p; em.SetComponentData(best, vc);
        em.SetComponentData(p, new PlayerSeat { Car = best });
        var ctl = em.GetComponentData<ThirdPersonCharacterControl>(p);
        DoorPath(em, best, pos.y, out var door, out var fwd, out float h, 1);
        ctl.Cover = 0; ctl.SeatSide = 1;
        ctl.Act = CharAct.CarIn; ctl.ActTick = tick; ctl.ActPos = door; ctl.ActDir = fwd; ctl.ActH = h; ctl.WantCrouch = 0; ctl.ActCar = best; ctl.ActLen = 0;
        em.SetComponentData(p, ctl);
        EventLog.Write(World, tick, p, "enter_passenger", "interact", $"\"car\":\"{best.Index}:{best.Version}\"");
    }

    /// G as the passenger with the driver seat free (GTA V): slide across and take the wheel.
    void TryShuffle(Entity p, Entity car, uint tick)
    {
        var em = EntityManager;
        if (car == Entity.Null || !em.Exists(car) || em.HasComponent<AutoPilot>(car)) return;
        var vc = em.GetComponentData<ViceCar>(car);
        if (vc.Passenger != p || Taken(em, vc.Driver)) return;
        Detach(em, p, car);
        vc.Driver = p; vc.Passenger = Entity.Null; em.SetComponentData(car, vc);
        em.SetComponentData(car, new GhostOwner { NetworkId = em.GetComponentData<GhostOwner>(p).NetworkId });
        var ctl = em.GetComponentData<ThirdPersonCharacterControl>(p);
        ctl.SeatSide = 0; ctl.Act = CharAct.Shuffle; ctl.ActTick = tick; ctl.ActLen = 4;   // ActLen 4: the exit grace is the shuffle's (Sol slice-18)
        em.SetComponentData(p, ctl);
        EventLog.Write(World, tick, p, "shuffle", "interact", $"\"car\":\"{car.Index}:{car.Version}\"");
    }

    /// A car taken from another player's connection leaves its LinkedEntityGroup, so their disconnect does not delete it
    /// under the new driver (Sol slice-9).
    void Detach(EntityManager em, Entity p, Entity car)
    {
        int mine = em.HasComponent<GhostOwner>(p) ? em.GetComponentData<GhostOwner>(p).NetworkId : -1;
        Entity myConn = Entity.Null; bool moved = false;
        foreach (var (nid, conn) in SystemAPI.Query<RefRO<NetworkId>>().WithEntityAccess())
        {
            if (nid.ValueRO.Value == mine) { myConn = conn; continue; }
            if (em.HasComponent<PlayerLink>(conn))
            {   // Sol slice-10: the former owner no longer has this car
                var link = em.GetComponentData<PlayerLink>(conn);
                if (link.Car == car) { link.Car = Entity.Null; em.SetComponentData(conn, link); }
            }
            if (!em.HasBuffer<LinkedEntityGroup>(conn)) continue;
            var leg = em.GetBuffer<LinkedEntityGroup>(conn);
            for (int i = leg.Length - 1; i >= 0; i--) if (leg[i].Value == car) { leg.RemoveAt(i); moved = true; }
        }
        if (moved && myConn != Entity.Null && em.HasBuffer<LinkedEntityGroup>(myConn))
            em.GetBuffer<LinkedEntityGroup>(myConn).Add(new LinkedEntityGroup { Value = car });   // the new driver's disconnect cleans it up
    }

    static float3 VictimSpot(int i) => i == 0 ? new float3(-0.7f, 0, 0.6f) : i == 1 ? new float3(0, 0, 0.9f) : new float3(0, 0, -0.9f);

    bool SpotClear(EntityManager em, float3 at, Entity car, Entity a, Entity b)
    {
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pws)) return true;
        var cc = em.GetComponentData<ThirdPersonCharacterComponent>(a);
        if (!cc.StandCollider.IsCreated) return true;
        var hits = new NativeList<DistanceHit>(8, Allocator.Temp);
        pws.CollisionWorld.CalculateDistance(new ColliderDistanceInput(cc.StandCollider, -0.02f, new RigidTransform(quaternion.identity, at + new float3(0, 0.08f, 0))), ref hits);   // the assigned pose (Sol slice-11)
        foreach (var h in hits) if (h.Entity != car && h.Entity != a && h.Entity != b) return false;
        return true;
    }

    /// #12: F beside a slow or stopped traffic row (its lane dummy, no physics car yet): the row is promoted on the spot
    /// (TrafficSystem.TakeRow, same handoff as a contact promotion: one model id, row -> car) and the player jacks it like
    /// any promoted car. Null when no row is in reach, it is parked or moving, or there is no room for its driver.
    Entity TakeRow(Entity p, float3 pos, float radius, uint tick)
    {
        var traffic = World.GetExistingSystemManaged<TrafficSystem>();
        if (traffic?.Promoter == null) return Entity.Null;
        if (CharAct.Running(EntityManager.GetComponentData<ThirdPersonCharacterControl>(p), tick)) return Entity.Null;
        if (CountFullPeds() >= PedSystem.MaxFullPeds) return Entity.Null;   // the thrown-out driver needs a body
        Entity best = Entity.Null; float bestD = radius;
        foreach (var (tr, e) in SystemAPI.Query<RefRO<TrafficRow>>().WithEntityAccess())
        {
            var r = tr.ValueRO;
            if (r.Next == TrafficGraph.ParkedNext || math.abs(r.Speed) > CharAct.CarEntrySpeed) continue;
            TrafficGraph.CarPose(r, tick, out var rp, out _, out _);
            float d = math.distance(rp.xz, pos.xz);
            if (d < bestD) { bestD = d; best = e; }
        }
        return best == Entity.Null ? Entity.Null : traffic.TakeRow(best, tick);
    }

    bool npc0(Entity car) => EntityManager.HasComponent<AutoPilot>(car) && EntityManager.GetComponentData<ViceCar>(car).Driver == Entity.Null;
    int CountFullPeds() => SystemAPI.QueryBuilder().WithAll<PedWalker>().Build().CalculateEntityCount();

    /// A traffic car's driver (no body while it drove as a row / autopilot) appears at the door and is thrown down.
    void EjectNpcDriver(EntityManager em, in ThirdPersonCharacterControl jacker, uint tick)
    {
        if (!SystemAPI.TryGetSingleton<GamePrefabs>(out var prefabs) || prefabs.PedFull == Entity.Null) return;
        if (CountFullPeds() >= PedSystem.MaxFullPeds) return;                 // Main's full-ped cap (Sol slice-9)
        float3 fwd = jacker.ActDir, door = jacker.ActPos;
        if (jacker.ActCar != Entity.Null && em.Exists(jacker.ActCar))
        {   // the live door (the car may have rolled on)
            var cx = em.GetComponentData<LocalTransform>(jacker.ActCar);
            float3 f = math.rotate(cx.Rotation, new float3(0, 0, 1)); f.y = 0;
            if (math.lengthsq(f) > 1e-4f) { fwd = math.normalize(f); float y = door.y; door = cx.Position + math.rotate(quaternion.LookRotationSafe(fwd, math.up()), CharAct.DoorLocal); door.y = y; }
        }
        var flat = quaternion.LookRotationSafe(fwd, math.up());
        float3 outward = math.rotate(flat, new float3(-1, 0, 0));
        float3 at = door + outward * 0.9f + math.rotate(flat, new float3(0, 0, 0.7f)) + new float3(0, 0.1f, 0);
        var ped = em.Instantiate(prefabs.PedFull);
        em.SetComponentData(ped, LocalTransform.FromPositionRotation(at, quaternion.LookRotationSafe(-outward, math.up())));
        em.SetComponentData(ped, new PedWalker { Block = (ushort)Lanes.BlockOf(at), Dir = 1, Look = (byte)(tick % 8), S = -1, Speed = 1.4f, Pid = PedSystem.NextPid++ });
        if (em.HasComponent<RagdollTrigger>(ped))
        {
            var trig = em.GetComponentData<RagdollTrigger>(ped);
            RagdollAuthoritySystem.Write(ref trig, TriggerKind.Shove, 0, outward * 250f, at + new float3(0, 1f, 0), tick);
            em.SetComponentData(ped, trig);
        }
        JackedNpcs++;
    }
    [AutoStaticsCleanup]
    public static int JackedNpcs;

    /// The seat is committed now (nobody else can take it); the door walk + enter clip run as a predicted act on the player.
    /// tick 0 (spawn, tests): straight into the seat.
    public static void Enter(EntityManager em, Entity p, Entity car, uint tick = 0)
    {
        var vc = em.GetComponentData<ViceCar>(car); vc.Driver = p; em.SetComponentData(car, vc);
        em.SetComponentData(car, new GhostOwner { NetworkId = em.GetComponentData<GhostOwner>(p).NetworkId });
        em.SetComponentData(p, new PlayerSeat { Car = car });
        var ctl = em.GetComponentData<ThirdPersonCharacterControl>(p);
        ctl.Cover = 0; ctl.SeatSide = DriverSeat(em, car);
        if (tick == 0) { ctl.Seated = 1; ctl.Act = CharAct.None; }
        else
        {
            DoorPath(em, car, em.GetComponentData<LocalTransform>(p).Position.y, out var door, out var fwd, out float h, ctl.SeatSide);
            ctl.Act = CharAct.CarIn; ctl.ActTick = tick; ctl.ActPos = door; ctl.ActDir = fwd; ctl.ActH = h; ctl.WantCrouch = 0; ctl.ActCar = car; ctl.ActLen = 0;
        }
        em.SetComponentData(p, ctl);
    }

    /// The driving seat row of a vehicle: car driver, bike rider, boat helm.
    public static byte DriverSeat(EntityManager em, Entity car)
    {
        byte type = em.HasComponent<VehicleKind>(car) ? em.GetComponentData<VehicleKind>(car).Type : VehicleType.Car;
        return type == VehicleType.Bike ? SeatId.Rider : type == VehicleType.Boat ? SeatId.Helm : SeatId.Driver;
    }

    static void Release(EntityManager em, Entity car, Entity p)
    {
        var vc = em.GetComponentData<ViceCar>(car);
        if (vc.Passenger == p) { vc.Passenger = Entity.Null; em.SetComponentData(car, vc); return; }
        if (vc.Driver != p) return;
        vc.Driver = Entity.Null; em.SetComponentData(car, vc);
        if (vc.Kind != 0) em.SetComponentData(car, new GhostOwner { NetworkId = -1 });
        em.SetComponentData(car, new VehicleInput());
    }

    /// The standing capsule fits at the seat's own door (else the other side, mirrored); ignores the car and the player.
    bool DoorClear(EntityManager em, Entity car, Entity p, ref float3 door, out bool passenger)
    {
        passenger = false;
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pws)) return true;
        var cc = em.GetComponentData<ThirdPersonCharacterComponent>(p);
        if (!cc.StandCollider.IsCreated) return true;
        var cx = em.GetComponentData<LocalTransform>(car);
        float3 fwd = math.rotate(cx.Rotation, new float3(0, 0, 1)); fwd.y = 0; fwd = math.normalizesafe(fwd, new float3(0, 0, 1));
        float3 right = new float3(fwd.z, 0, -fwd.x);
        var hits = new NativeList<DistanceHit>(8, Allocator.Temp);
        for (int side = 0; side < 2; side++)
        {
            float3 at = side == 0 ? door : door - right * (2f * math.dot(door - cx.Position, right));   // the other side, mirrored through the centre line
            hits.Clear();
            pws.CollisionWorld.CalculateDistance(new ColliderDistanceInput(cc.StandCollider, -0.02f, new RigidTransform(quaternion.identity, at + new float3(0, 0.25f, 0))), ref hits);
            bool blocked = false;
            foreach (var h in hits) if (h.Entity != car && h.Entity != p) { blocked = true; break; }
            if (!blocked) { door = at; passenger = side == 1; return true; }
        }
        return false;
    }

    /// The driver door point on the ground beside the car, the car's flat forward, and the seat's height above the door.
    static void DoorPath(EntityManager em, Entity car, float groundY, out float3 door, out float3 fwd, out float seatH, byte side = 0)
    {
        var cx = em.GetComponentData<LocalTransform>(car);
        fwd = math.rotate(cx.Rotation, new float3(0, 0, 1)); fwd.y = 0; fwd = math.normalizesafe(fwd, new float3(0, 0, 1));
        var flat = quaternion.LookRotationSafe(fwd, math.up());
        door = cx.Position + math.rotate(flat, CharAct.DoorLocalOf(side));   // side 1: the right door (passenger)
        door.y = math.min(groundY, cx.Position.y - CharAct.RideOf(side) + 0.05f);    // the seat row's ride height (car 0.86)
        float seatY = (cx.Position + math.rotate(cx.Rotation, CharAct.SeatLocalOf(side))).y;
        seatH = seatY - door.y;
    }

    public void Exit(Entity p, Entity car, uint tick)
    {
        var em = EntityManager;
        var ctl = em.GetComponentData<ThirdPersonCharacterControl>(p);
        ctl.Seated = 0;
        if (car != Entity.Null && em.Exists(car))
        {
            // the exit clip from the seat to the driver door (a predicted act; the seat frees now)
            DoorPath(em, car, float.MaxValue, out var door, out var fwd, out float h, ctl.SeatSide);
            if (!DoorClear(em, car, p, ref door, out bool passenger))
            {   // both doors blocked: stay in (no exit into a wall)
                EventLog.Write(World, tick, p, "exit_blocked", "interact");
                return;
            }
            float3 cv = em.HasComponent<PhysicsVelocity>(car) ? em.GetComponentData<PhysicsVelocity>(car).Linear : 0;
            float speed = math.length(cv.xz);
            if (speed > CharAct.BailSpeed)
            {   // bail out at speed (GTA V): thrown out of the door with the car's momentum; a roll on landing, ragdoll when fast
                float3 side = math.normalizesafe(new float3(door.x, 0, door.z) - new float3(em.GetComponentData<LocalTransform>(car).Position.x, 0, em.GetComponentData<LocalTransform>(car).Position.z));
                float3 v = cv * 0.75f + side * 3f + new float3(0, 2.5f, 0);
                em.SetComponentData(p, LocalTransform.FromPositionRotation(door + new float3(0, 0.25f, 0), quaternion.LookRotationSafe(math.normalizesafe(new float3(v.x, 0, v.z)), math.up())));
                var kb = em.GetComponentData<KinematicCharacterBody>(p);
                kb.RelativeVelocity = v; kb.IsGrounded = false;
                em.SetComponentData(p, kb);
                ctl.Act = CharAct.Bail; ctl.ActTick = tick;
                if (speed > CharAct.BailRagdollSpeed && em.HasComponent<RagdollTrigger>(p))
                {
                    var trig = em.GetComponentData<RagdollTrigger>(p);
                    RagdollAuthoritySystem.Write(ref trig, TriggerKind.Fall, 0, v * 80f, door, tick);
                    em.SetComponentData(p, trig);
                    ctl.Act = CharAct.None;
                }
                Release(em, car, p);
                em.SetComponentData(p, new PlayerSeat());
                em.SetComponentData(p, ctl);
                EventLog.Write(World, tick, p, "bail_out", "interact", $"\"speed\":{speed:0.0}");
                return;
            }
            if (passenger) ctl.SeatSide = (ctl.SeatSide & SeatId.Mask) < SeatId.Rider ? (byte)(1 - ctl.SeatSide) : (byte)(ctl.SeatSide ^ SeatId.FarSide);   // the other door: its side's path (car: the mirrored clip)
            ctl.Act = CharAct.CarOut; ctl.ActTick = tick; ctl.ActPos = door; ctl.ActDir = fwd; ctl.ActH = h;
            Release(em, car, p);
        }
        em.SetComponentData(p, new PlayerSeat());
        em.SetComponentData(p, ctl);
        EventLog.Write(World, tick, p, "exit_car", "interact");
    }
}

/// Client: local devices (or the scripted bot) -> CharInput for the local player and VehicleInput for the local car.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(GhostInputSystemGroup))]
public partial class ClientInputSystem : SystemBase
{
    BotBrain m_Bot;
    [AutoStaticsCleanup]
    public static float CameraYaw;          // set by ViceCamera (radians, 0 = +Z)
    [AutoStaticsCleanup]
    public static bool Suppressed;          // console open
    [AutoStaticsCleanup]
    public static byte Weapon = GunSlot.Fists;   // selected slot: 1 fists, 2 pistol, 3 rifle, 4 launcher, wheel / d-pad cycles

    protected override void OnUpdate()
    {
        if (ViceArgs.Bot != (m_Bot != null)) m_Bot = ViceArgs.Bot ? new BotBrain(ViceArgs.BotSeed + World.Name.GetHashCode()) : null; // console can toggle it
        Entity player = Entity.Null;
        foreach (var (_, e) in SystemAPI.Query<RefRO<PlayerTag>>().WithAll<GhostOwnerIsLocal>().WithEntityAccess()) player = e;
        if (player == Entity.Null) return;
        var em = EntityManager;
        var seat = em.GetComponentData<PlayerSeat>(player);
        var pctl = em.GetComponentData<ThirdPersonCharacterControl>(player);
        bool seated = pctl.Seated != 0 && seat.Car != Entity.Null && em.Exists(seat.Car);
        bool driving = (pctl.SeatSide & SeatId.Mask) != SeatId.Passenger && pctl.Act != CharAct.Shuffle;   // passengers and a shuffle in progress do not drive (rider / helm do)
        var nt = SystemAPI.GetSingleton<NetworkTime>();

        var ci = new CharInput();
        var vi = new VehicleInput();
        if (m_Bot != null) m_Bot.Think(em, player, seated, seat.Car, nt.ServerTick.IsValid ? nt.ServerTick.TickIndexForValidTick : 0, ref ci, ref vi);
        else if (DeckBench.Active) DeckBench.Steer(em, player, ref ci);
        else if (!Suppressed)
        {
            ReadDevices(seated, ref ci, ref vi);
            if (World.GetExistingSystemManaged<ShopClientSystem>() is { Near: true, CarInReach: false }) ci.Interact = default;   // F at a gun shop opens the shop (#22); a car in reach keeps F
        }

        // aim, view and the selected gun ride along with every command (the server needs no camera)
        if (m_Bot == null)
        {
            ci.AimYaw = ViceCamera.AimYaw; ci.AimPitch = ViceCamera.AimPitch; ci.View = ViceCamera.View;
            var gun = em.HasComponent<Gun>(player) ? em.GetComponentData<Gun>(player) : default;
            if (!gun.Owns(Weapon)) Weapon = GunSlot.Fists;                   // a gun the player does not have (any more, #16)
            ci.Weapon = Weapon;
            if (!seated && !Suppressed) ReadGuns(ref ci, gun);
            else if (seated && !Suppressed && Weapon == GunSlot.Pistol)
            {   // drive-by: RMB aims out of the window along the camera, LMB fires (keyboard + mouse; the pad's triggers drive)
                var mouse = Mouse.current;
                ci.Aim = (byte)(mouse != null && mouse.rightButton.isPressed ? 1 : 0);
                if (ci.Aim != 0 && mouse.leftButton.wasPressedThisFrame) ci.FirePress.Set();
            }
        }
        em.SetComponentData(player, ci);
        foreach (var (inp, e) in SystemAPI.Query<RefRW<VehicleInput>>().WithAll<GhostOwnerIsLocal>().WithEntityAccess())
            inp.ValueRW = seated && driving && e == seat.Car ? vi : default;
    }

    static void ReadGuns(ref CharInput ci, in Gun have)
    {
        var k = Keyboard.current; var g = Gamepad.current; var mouse = Mouse.current;
        if (k != null)
        {
            if (k.digit1Key.wasPressedThisFrame) Weapon = GunSlot.Fists;
            if (k.digit2Key.wasPressedThisFrame && have.Owns(GunSlot.Pistol)) Weapon = GunSlot.Pistol;
            if (k.digit3Key.wasPressedThisFrame && have.Owns(GunSlot.Rifle)) Weapon = GunSlot.Rifle;
            if (k.digit4Key.wasPressedThisFrame && have.Owns(GunSlot.Launcher)) Weapon = GunSlot.Launcher;
        }
        int step = 0;
        if (mouse != null) { float s = mouse.scroll.ReadValue().y; if (s > 0.1f) step = -1; else if (s < -0.1f) step = 1; }
        if (g != null) { if (g.dpad.right.wasPressedThisFrame) step = 1; if (g.dpad.left.wasPressedThisFrame) step = -1; }
        if (step != 0)   // the wheel skips the guns the player does not have
            for (int n = 0; n < GunSlot.Count; n++) { Weapon = (byte)((Weapon + step + GunSlot.Count) % GunSlot.Count); if (have.Owns(Weapon)) break; }
        ci.Weapon = Weapon;
        ci.Shoulder = (byte)(ViceCamera.LeftShoulder ? 1 : 0);
        if ((k != null && k.tKey.wasPressedThisFrame) || (mouse != null && mouse.middleButton.wasPressedThisFrame)
            || (g != null && Weapon != GunSlot.Fists && g.leftShoulder.wasPressedThisFrame)) ci.Throw.Set();   // LB blocks with fists
        if (Weapon == GunSlot.Fists) return;                                  // fists: the melee buttons below stay
        ci.Attack = default; ci.Block = 0;                                     // armed: LMB / RT fires, RMB / LT aims
        bool fire = (mouse != null && mouse.leftButton.isPressed) || (g != null && g.rightTrigger.ReadValue() > 0.3f);
        bool press = (mouse != null && mouse.leftButton.wasPressedThisFrame) || (g != null && g.rightTrigger.wasPressedThisFrame);
        ci.Fire = (byte)(fire ? 1 : 0);
        if (press) ci.FirePress.Set();
        ci.Aim = (byte)(ViceCamera.Aiming ? 1 : 0);
        if ((k != null && k.rKey.wasPressedThisFrame) || (g != null && g.buttonWest.wasPressedThisFrame)) ci.Reload.Set();
    }

    static void ReadDevices(bool seated, ref CharInput ci, ref VehicleInput vi)
    {
        var k = Keyboard.current;
        var g = Gamepad.current;
        float2 move = 0;
        if (k != null)
        {
            if (k.wKey.isPressed || k.upArrowKey.isPressed) move.y += 1;
            if (k.sKey.isPressed || k.downArrowKey.isPressed) move.y -= 1;
            if (k.dKey.isPressed || k.rightArrowKey.isPressed) move.x += 1;
            if (k.aKey.isPressed || k.leftArrowKey.isPressed) move.x -= 1;
        }
        if (g != null) { var s = (float2)g.leftStick.ReadValue(); if (math.lengthsq(s) > 0.04f) move = s; }
        bool jump = (k != null && k.spaceKey.wasPressedThisFrame) || (g != null && g.buttonSouth.wasPressedThisFrame);
        bool interact = (k != null && (k.fKey.wasPressedThisFrame || k.eKey.wasPressedThisFrame)) || (g != null && g.buttonNorth.wasPressedThisFrame);
        bool sprint = (k != null && k.leftShiftKey.isPressed) || (g != null && g.leftStickButton.isPressed);
        if (interact) ci.Interact.Set();
        if ((k != null && k.gKey.wasPressedThisFrame) || (g != null && g.dpad.down.wasPressedThisFrame)) ci.Passenger.Set();
        if (seated)
        {
            vi.Throttle = move.y;
            vi.Steer = move.x;
            vi.Brake = 0;
            vi.Handbrake = (byte)(jump || (k != null && k.spaceKey.isPressed) || (g != null && g.buttonSouth.isPressed) ? 1 : 0);
            if (g != null) { float rt = g.rightTrigger.ReadValue(), lt = g.leftTrigger.ReadValue(); if (rt > 0.05f || lt > 0.05f) VehicleControls.PadTriggers(rt, lt, out vi.Throttle, out vi.Brake); }
            return;
        }
        // camera-relative move
        float yaw = CameraYaw;
        float3 fwd = new float3(math.sin(yaw), 0, math.cos(yaw)), right = new float3(fwd.z, 0, -fwd.x);
        var w = fwd * move.y + right * move.x;
        ci.Move = w.xz;
        if (jump) ci.Jump.Set();
        ci.Sprint = (byte)(sprint ? 1 : 0);
        if ((k != null && k.xKey.wasPressedThisFrame) || (g != null && g.rightStickButton.wasPressedThisFrame)) ci.Crouch.Set();
        // melee: LMB / pad West attack, Q / pad East kick, Left Ctrl / pad RB dodge, RMB / pad LB block (hold)
        var mouse = Mouse.current;
        if ((mouse != null && mouse.leftButton.wasPressedThisFrame) || (g != null && g.buttonWest.wasPressedThisFrame)) ci.Attack.Set();
        if ((k != null && k.qKey.wasPressedThisFrame) || (g != null && g.buttonEast.wasPressedThisFrame))
        {
            if (Weapon != GunSlot.Fists && Weapon < GunSlot.Count) ci.Cover.Set(); else ci.Kick.Set();   // GTA V: Q is cover with a gun
        }
        if ((k != null && k.leftCtrlKey.wasPressedThisFrame) || (g != null && g.rightShoulder.wasPressedThisFrame)) ci.Dodge.Set();
        ci.Block = (byte)(((mouse != null && mouse.rightButton.isPressed) || (g != null && g.leftShoulder.isPressed)) ? 1 : 0);
    }
}

/// Scripted player for headless runs: walk to the car, drive (wandering, crashing), get out, walk, repeat.
public partial class BotBrain
{
    Unity.Mathematics.Random m_Rng;
    uint m_StartTick, m_PhaseTick;
    int m_Phase;      // 0 walk to car, 1 drive, 2 walk about
    float m_Steer;
    float3 m_WalkDir;
    public int Cycles;
    [AutoStaticsCleanup]
    public static int Teleports;
    uint m_TpTick;
    [AutoStaticsCleanup]
    public static bool DrivingNow;   // this process's bot is in a car (phase 1/3): re-sim runs report the driving share

    public BotBrain(int seed) { m_Rng = new Unity.Mathematics.Random((uint)(seed * 7919 + 17) | 1); }

    public void Think(EntityManager em, Entity player, bool seated, Entity car, uint tick, ref CharInput ci, ref VehicleInput vi)
    {
        if (tick == 0) return;
        if (m_StartTick == 0) { m_StartTick = tick; m_PhaseTick = tick; m_TpTick = tick; }
        if (ViceArgs.BotTp > 0 && tick - m_TpTick >= (uint)(ViceArgs.BotTp * 60f))
        {
            // fast streaming soak: jump to a random sidewalk (the server moves the car too when seated)
            m_TpTick = tick;
            Lanes.PedPose(m_Rng.NextInt(0, Lanes.BlockCount), m_Rng.NextFloat(0f, 400f), out var tpos, out _);
            var line = string.Format(System.Globalization.CultureInfo.InvariantCulture, "tp {0:F1} {1:F1}", tpos.x, tpos.z);
            if (em.World.IsServer()) ViceConsole.Run(line);
            else
            {
                // this bot's own connection: the server teleports the RPC sender, not the first player in the process
                var req = em.CreateEntity();
                var f = new Unity.Collections.FixedString512Bytes(); f.CopyFromTruncated(line);
                em.AddComponentData(req, new ConsoleRequestRpc { Line = f });
                em.AddComponentData(req, new SendRpcCommandRequest());
            }
            Teleports++;
        }
        float t = (tick - m_PhaseTick) / 60f;
        DrivingNow = seated && (m_Phase == 1 || m_Phase == 3);
        var pos = em.GetComponentData<LocalTransform>(player).Position;
        switch (m_Phase)
        {
            case 0:
            {
                if (seated) { m_Phase = 1; m_PhaseTick = tick; break; }
                // nearest owned car
                Entity target = Entity.Null; float best = float.MaxValue; float3 tp = 0;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ViceCar>(), ComponentType.ReadOnly<LocalTransform>()))
                {
                    using var cars = q.ToEntityArray(Allocator.Temp);
                    foreach (var c in cars)
                    {
                        var p = em.GetComponentData<LocalTransform>(c).Position;
                        float d = math.distance(p, pos);
                        if (d < best) { best = d; target = c; tp = p; }
                    }
                }
                if (target == Entity.Null || t > 40f) { m_Phase = 2; m_PhaseTick = tick; break; }
                var dir = tp - pos; dir.y = 0;
                ci.Move = math.normalizesafe(dir).xz;
                ci.Sprint = 1;
                if (best < 3.2f && (tick % 30) == 0) ci.Interact.Set();
                if ((tick % 97) == 0) ci.Jump.Set();
                break;
            }
            case 1:
            {
                if (!seated) { m_Phase = 2; m_PhaseTick = tick; m_WalkDir = RandomDir(); break; }
                if (ViceArgs.BotDrive)
                {
                    // re-sim cost runs: keep driving; cruise, gentle steering, back off a wall when stuck
                    float spd = em.HasComponent<PhysicsVelocity>(car) ? math.length(em.GetComponentData<PhysicsVelocity>(car).Linear) : 0f;
                    if ((tick % 90) == 0) m_Steer = m_Rng.NextFloat(-0.35f, 0.35f);
                    bool stuck = t > 3f && spd < 1f;
                    if (stuck && m_Phase == 1) { m_Phase = 3; m_PhaseTick = tick; }
                    vi.Throttle = spd < 14f ? 0.8f : 0f;
                    vi.Steer = m_Steer;
                    break;
                }
                if ((tick % 120) == 0) m_Steer = m_Rng.NextFloat(-0.7f, 0.7f);
                vi.Throttle = t < 30f ? 1f : 0f;
                vi.Brake = t >= 30f ? 1f : 0f;
                vi.Steer = m_Steer;
                vi.Handbrake = (byte)((tick % 600) < 30 ? 1 : 0);
                if (t > 34f && (tick % 30) == 0) ci.Interact.Set();
                break;
            }
            case 3:
            {
                // BotDrive: reverse out of a wall for 2 s, then drive on
                if (!seated) { m_Phase = 0; m_PhaseTick = tick; break; }
                vi.Throttle = -0.6f; vi.Steer = -m_Steer;
                if (t > 2f) { m_Phase = 1; m_PhaseTick = tick; m_Steer = m_Rng.NextFloat(-0.35f, 0.35f); }
                break;
            }
            default:
            {
                if (t > 12f) { m_Phase = 0; m_PhaseTick = tick; Cycles++; break; }
                if ((tick % 180) == 0) m_WalkDir = RandomDir();
                if (math.lengthsq(m_WalkDir) < 0.1f) m_WalkDir = RandomDir();
                ci.Move = m_WalkDir.xz;
                ci.Sprint = (byte)((tick / 120) % 2);
                if ((tick % 71) == 0) ci.Jump.Set();
                break;
            }
        }
    }

    float3 RandomDir() { float a = m_Rng.NextFloat(0, 2 * math.PI); return new float3(math.sin(a), 0, math.cos(a)); }
}

/// Server: a moving car (or traffic body) touching a character knocks it (RagdollTrigger Car). Cars and capsules do not
/// collide physically, so this overlap test is the only car-vs-character path.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(PredictedSimulationSystemGroup))]
[UpdateBefore(typeof(RagdollAuthoritySystem))]
public partial class CarHitSystem : SystemBase
{
    [AutoStaticsCleanup]
    public static int Hits;
    protected override void OnCreate() => RequireForUpdate<GameTuning>();

    protected override void OnUpdate()
    {
        var tun = SystemAPI.GetSingleton<GameTuning>();
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        var cars = new NativeList<(float3 pos, quaternion rot, float3 vel, float3 half)>(Allocator.Temp);
        var half = VehicleHandling.ArcadeSedan.HalfExtents;
        foreach (var (xf, v, h) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<PhysicsVelocity>, RefRO<VehicleHandling>>())
            if (math.lengthsq(v.ValueRO.Linear) > tun.CarHitMinSpeed * tun.CarHitMinSpeed) cars.Add((xf.ValueRO.Position, xf.ValueRO.Rotation, v.ValueRO.Linear, h.ValueRO.HalfExtents));
        foreach (var (xf, v) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<PhysicsVelocity>>().WithAll<TrafficRow, LaneBody>())
            cars.Add((xf.ValueRO.Position, xf.ValueRO.Rotation, v.ValueRO.Linear, half));
        if (cars.Length == 0) return;

        foreach (var (xf, trig, ctl, body, e) in SystemAPI.Query<RefRO<LocalTransform>, RefRW<RagdollTrigger>, RefRO<ThirdPersonCharacterControl>, RefRO<KinematicCharacterBody>>().WithEntityAccess())
        {
            if (ctl.ValueRO.Seated != 0 || ctl.ValueRO.Knocked != 0) continue;
            if (trig.ValueRO.Seq != 0 && tick - trig.ValueRO.Tick < 90) continue;
            float3 p = xf.ValueRO.Position + new float3(0, 0.9f, 0);
            for (int i = 0; i < cars.Length; i++)
            {
                var c = cars[i];
                if (math.distancesq(c.pos, p) > 16f) continue;
                float3 local = math.rotate(math.inverse(c.rot), p - c.pos);
                // capsule radius (0.4) + skin: the character controller keeps the capsule just outside the car's box
                if (math.abs(local.x) > c.half.x + 0.7f || math.abs(local.z) > c.half.z + 0.7f || math.abs(local.y) > c.half.y + 0.9f) continue;
                // closing speed of the car toward the character; the character's own velocity is ignored because a
                // car that shoves the capsule along drags its velocity up to the car's (the old test then never fired)
                float3 dir = math.normalizesafe(new float3(xf.ValueRO.Position.x - c.pos.x, 0, xf.ValueRO.Position.z - c.pos.z));
                float closing = math.dot(c.vel, dir);
                if (closing < tun.CarHitMinSpeed) continue;
                float3 rel = c.vel;
                var tr = trig.ValueRO;
                RagdollAuthoritySystem.Write(ref tr, TriggerKind.Car, 0, c.vel, p, tick);
                trig.ValueRW = tr;
                Hits++;
                EventLog.Write(World, tick, e, "car_hit", "overlap", $"\"speed\":{math.length(rel):0.0}");
                break;
            }
        }
    }
}

/// Server: a held crate rides PushHold ahead of its pusher (after the pusher's scripted move); clients interpolate it.
[BurstCompile]
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderLast = true)]
public partial struct CratePushSystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        uint tick = SystemAPI.TryGetSingleton<NetworkTime>(out var nt) && nt.ServerTick.IsValid ? nt.ServerTick.TickIndexForValidTick : 0;
        var xfs = SystemAPI.GetComponentLookup<LocalTransform>(false);
        var crates = SystemAPI.GetComponentLookup<PushCrate>(true);
        foreach (var (ctl, e) in SystemAPI.Query<RefRO<ThirdPersonCharacterControl>>().WithAll<PlayerTag>().WithEntityAccess())
        {
            var c = ctl.ValueRO;
            if (c.Push == 0 || c.PushOn == Entity.Null || !crates.HasComponent(c.PushOn) || !xfs.HasComponent(c.PushOn)) continue;
            if (tick - c.ActTick < CharAct.PushAlign) continue;                       // still stepping onto the spot
            var p = xfs[e].Position; var cx = xfs[c.PushOn];
            float3 at = p + c.ActDir * CharAct.PushHold;
            cx.Position = new float3(at.x, cx.Position.y, at.z);
            xfs[c.PushOn] = cx;
        }
    }
}
