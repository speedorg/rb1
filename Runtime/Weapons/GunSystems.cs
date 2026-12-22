using System.Collections.Generic;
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
using Unity.Scripting.LifecycleManagement;

/// Input -> gun state, every predicted tick (server once, owner client on every re-simulation). Fire rate and
/// auto/semi after OnlineFPS BaseWeaponSimulationJob; the shot counter seeds the spread on owner and server alike.
[BurstCompile]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup))]
[UpdateAfter(typeof(PlayerControlSystem))]
[UpdateBefore(typeof(PhysicsSystemGroup))]
public partial struct GunControlSystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<NetworkTime>(out var nt) || !nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        foreach (var (inp, gun, ctl) in SystemAPI.Query<RefRO<CharInput>, RefRW<Gun>, RefRO<ThirdPersonCharacterControl>>().WithAll<Simulate>())
        {
            var i = inp.ValueRO;
            ref var g = ref gun.ValueRW;
            // input validation (OnlineFPS NetworkInputValidation): finite, pitch clamped, yaw wrapped
            float yaw = math.isfinite(i.AimYaw) ? i.AimYaw - 360f * math.floor((i.AimYaw + 180f) / 360f) : g.AimYaw;
            float pitch = math.isfinite(i.AimPitch) ? math.clamp(i.AimPitch, -80f, 80f) : 0f;
            g.AimYaw = yaw; g.AimPitch = pitch;
            g.View = (byte)math.min((int)i.View, 2);
            g.Aiming = i.Aim;
            // shoulder (GTA V / UCC SwapShoulder): the player's choice, but in cover the side you face along the wall, so a
            // corner peek shoots from the open side
            g.Left = (byte)(ctl.ValueRO.Cover != 0 ? (ctl.ValueRO.CoverSide == 1 ? 1 : 0) : (i.Shoulder != 0 ? 1 : 0));
            g.Crouched = (byte)(ctl.ValueRO.Crouched != 0 || ctl.ValueRO.Seated != 0 ? 1 : 0);   // seated: the eye at the side window
            byte slot = i.Weapon < GunSlot.Count && g.Owns(i.Weapon) ? i.Weapon : (byte)0;   // a gun the player does not have: fists (#16)
            // hand grenade (UCC Throwable item / GTA V): any slot; the upper body plays the "throw" layer row, the grenade
            // leaves at its release tick as a shot of the Grenade def; a running reload is cancelled (the rounds stay spent)
            var tl = AbilityDefs.Layer(LayerAct.Throw);
            if (g.ThrowTick != 0 && (int)(tick - g.ThrowTick) >= tl.Ticks) g.ThrowTick = 0;
            if (g.ThrowTick == 0 && i.Throw.IsSet && tick != 0
                && AbilityRules.Why(Ab.Throw, AbilityRules.State(ctl.ValueRO, true, tick, ctl.ValueRO.Act != CharAct.None), ~0ul) < 0)
            { g.ThrowTick = tick; g.ReloadUntil = 0; g.PendingPress = 0; }
            if (g.ThrowTick != 0 && tick - g.ThrowTick == tl.PhaseA)
            { g.Shots++; g.LastShotTick = tick; g.ShotSlot = GunSlot.Grenade; }
            if (slot != g.Slot) { g.Slot = slot; g.PendingPress = 0; g.ReloadUntil = 0; uint eq = tick + GunDefs.EquipTicks; if ((int)(eq - g.NextTick) > 0) g.NextTick = eq; }   // switching never shortens a cooldown
            bool driveBy = ctl.ValueRO.Seated != 0 && g.Slot == GunSlot.Pistol && i.Aim != 0;   // drive-by (GTA): pistol, aimed, out of the window
            if (g.Slot == GunSlot.Fists || (ctl.ValueRO.Seated != 0 && !driveBy) || ctl.ValueRO.Knocked != 0 || CharAct.FireBlocked(ctl.ValueRO, tick)) continue;
            if (ctl.ValueRO.Cover == 1 && ctl.ValueRO.Crouched != 0) { if (i.FirePress.IsSet) g.PendingPress = 1; continue; }   // low cover: the shot waits until the pop-up stood   // action permissions: no fire during rolls, landings, vaults
            if (g.ThrowTick != 0) { g.PendingPress = 0; continue; }           // hands busy with the throw
            var d = GunDefs.Get(g.Slot);
            // magazines (weapon handling pass; UCC Reload / GTA V): R reloads a part-used mag, an empty one reloads on the
            // trigger; no shots while reloading; switching away cancels (the rounds stay spent). The rounds come out of the
            // slot's reserve (#16): a reload fills what the reserve has, none starts with an empty reserve.
            if (g.ReloadUntil != 0)
            {
                if ((int)(tick - g.ReloadUntil) >= 0) { g.ReloadUntil = 0; AmmoRules.Refill(ref g, g.Slot); }
                else { g.PendingPress = 0; continue; }
            }
            byte spent = g.Spent(g.Slot);
            bool canReload = spent > 0 && g.Reserve(g.Slot) > 0;
            if (i.Reload.IsSet && canReload) { g.ReloadUntil = tick + d.ReloadTicks; g.PendingPress = 0; continue; }
            if (ctl.ValueRO.Cover == 0) g.PendingPress = 0;                     // only a pop-up holds a press back
            bool want = d.Auto ? i.Fire != 0 || i.FirePress.IsSet || g.PendingPress != 0 : i.FirePress.IsSet || g.PendingPress != 0;
            if (!want || (int)(tick - g.NextTick) < 0) continue;
            if (spent >= d.MagSize) { if (canReload) g.ReloadUntil = tick + d.ReloadTicks; g.PendingPress = 0; continue; }   // dry: reload (empty reserve: click)
            g.SetSpent(g.Slot, (byte)(spent + 1));
            g.Shots++; g.LastShotTick = tick; g.ShotSlot = g.Slot; g.PendingPress = 0;
            g.NextTick = tick + d.IntervalTicks;
        }
    }
}

/// Server, inside the predicted fixed step right after GunControlSystem: every shot is resolved in the tick that fired
/// it, with that tick's pose and aim (catch-up ticks included; panel 2026-12-07). Hitscan: characters and cars are cast in the world the
/// shooter saw (PhysicsWorldHistory at its interpolation delay, the melee rewind), static and lane bodies in the
/// current world (they are dead-reckoned on the server tick everywhere); the nearest hit wins, the shooter's own
/// capsule is skipped. Grenades fly as server records (ballistic, swept each tick) and explode with falloff damage,
/// ragdoll impulses and a push on physics cars (OnlineFPS RocketSystem).
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup))]
[UpdateAfter(typeof(GunControlSystem))]
[UpdateBefore(typeof(PhysicsSystemGroup))]
public partial class GunServerSystem : SystemBase
{
    [AutoStaticsCleanup]
    public static int Shots, Hits, ShotHits, Kills, Explosions, BlastHits;
    [AutoStaticsCleanup]
    public static string LastMiss = "";   // diagnostics for the net check
    struct Nade { public Entity Shooter; public float3 Origin, Vel, Prev; public uint Tick0; }
    NativeList<Nade> m_Nades;
    NativeList<RaycastHit> m_Ray;
    NativeList<ColliderCastHit> m_Cast;
    NativeList<DistanceHit> m_Dist;
    // Blasted traffic dummies: promoted by TrafficSystem (contact path), shoved here once the car exists.
    readonly List<(int row, float3 dv, uint tick, float dmg, Entity by, string why)> m_Shove = new();
    // #15: bullets on traffic dummies, resolved after the gun query (unparking a row is a structural change)
    readonly List<(Entity dummy, Entity by, float dmg)> m_RowShots = new();
    // #15: dummies unparked this update -> the car that took their place (a burst's later rounds hit that car)
    readonly Dictionary<Entity, Entity> m_Unparked = new();
    BlobAssetReference<Collider> m_Ball;
    uint m_LastTick;

    protected override void OnCreate()
    {
        RequireForUpdate<PhysicsWorldSingleton>();
        m_Nades = new NativeList<Nade>(16, Allocator.Persistent);
        m_Ray = new NativeList<RaycastHit>(32, Allocator.Persistent);
        m_Cast = new NativeList<ColliderCastHit>(32, Allocator.Persistent);
        m_Dist = new NativeList<DistanceHit>(32, Allocator.Persistent);
        m_Ball = SphereCollider.Create(new SphereGeometry { Radius = 0.12f }, CollisionFilter.Default);
    }

    protected override void OnDestroy() { m_Nades.Dispose(); m_Ray.Dispose(); m_Cast.Dispose(); m_Dist.Dispose(); if (m_Ball.IsCreated) m_Ball.Dispose(); }

    protected override void OnUpdate()
    {
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        var em = EntityManager;
        // the last built world: moving inside the physics group (Sol review) tripped the physics integrity check (damage
        // and car shoves write body data mid-step); a lane dummy is at most one tick (<= 25 cm) behind here
        var pw = SystemAPI.GetSingleton<PhysicsWorldSingleton>().PhysicsWorld;
        CompleteDependency();
        bool haveHistory = SystemAPI.TryGetSingleton<PhysicsWorldHistorySingleton>(out var history);
        ApplyShoves(em, tick);
        m_Unparked.Clear();

        foreach (var (gun, done, xf, e) in SystemAPI.Query<RefRO<Gun>, RefRW<GunServer>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            var g = gun.ValueRO;
            if (done.ValueRO.Shots == g.Shots) continue;
            uint first = math.max(done.ValueRO.Shots + 1, g.Shots > 3 ? g.Shots - 3 : 1);   // a burst after a stall: the last 4 only
            done.ValueRW.Shots = g.Shots;
            var d = GunDefs.Get(g.ShotSlot);
            float3 pos = xf.ValueRO.Position;
            float speed = em.HasComponent<KinematicCharacterBody>(e) ? math.length(em.GetComponentData<KinematicCharacterBody>(e).RelativeVelocity.xz) : 0f;
            float3 eye = SafeEye(pw.CollisionWorld, pos, g);
            float3 aim = GunDefs.Dir(g.AimYaw, g.AimPitch);
            int seed = em.HasComponent<GhostOwner>(e) ? em.GetComponentData<GhostOwner>(e).NetworkId : e.Index;
            for (uint s = first; s <= g.Shots; s++)
            {
                Shots++;
                if (d.ProjectileSpeed > 0)
                {
                    GunDefs.Launch(eye, aim, d, out var o, out var v);
                    m_Nades.Add(new Nade { Shooter = e, Origin = o, Vel = v, Prev = eye, Tick0 = tick });   // the first sweep starts at the safe eye (no launching through thin cover)
                    EventLog.Write(World, tick, e, "gun_launch", "shot " + s);
                    continue;
                }
                var dir = GunDefs.Spread(aim, GunDefs.Cone(d, g.Aiming != 0, speed), s, seed);
                uint delay = em.HasComponent<CommandDataInterpolationDelay>(e) ? math.min(em.GetComponentData<CommandDataInterpolationDelay>(e).Delay, 12u) : 0u;
                CollisionWorld rewound = pw.CollisionWorld;
                if (haveHistory && delay > 0) history.GetCollisionWorldFromTick(nt.ServerTick, delay, ref pw, out rewound, out _, out _);
                float3 to = eye + dir * d.Range;
                Entity ownCar = em.HasComponent<PlayerSeat>(e) ? em.GetComponentData<PlayerSeat>(e).Car : Entity.Null;   // drive-by: not our own car
                var hitDyn = Nearest(rewound, eye, to, Layers.Capsule | Layers.Car, e, out var hd, ownCar);
                var hitSta = Nearest(pw.CollisionWorld, eye, to, Layers.Static | Layers.Dummy, e, out var hs);
                if (!hitDyn || (hitSta && hs.Fraction < hd.Fraction))
                {   // wall first (or nothing)
                    if (hitSta && em.HasComponent<TrafficRow>(hs.Entity)) { m_RowShots.Add((hs.Entity, e, d.Damage * CarWreck.Row.bulletFactor)); continue; }   // #15: a traffic car's dummy (after the query)
                    bool nowDyn = Nearest(pw.CollisionWorld, eye, to, Layers.Capsule | Layers.Car, e, out var hn);
                    LastMiss = $"eye {eye} dir {dir} delay {delay} dyn {hitDyn} now {(nowDyn ? hn.Entity + " " + hn.Position : "-")} sta {(hitSta ? hs.Entity + " " + hs.Position : "-")} bodies {rewound.NumBodies}/{pw.CollisionWorld.NumBodies}";
                    continue;
                }
                if (em.HasComponent<MeleeBody>(hd.Entity))
                {
                    // headshot in the pose the shooter saw: the top of the victim's capsule in the rewound world (stance included)
                    float top = rewound.Bodies[hd.RigidBodyIndex].CalculateAabb().Max.y;
                    float dmg = d.Damage * (hd.Position.y > top - GunDefs.HeadBand ? GunDefs.HeadshotFactor : 1f);
                    if (Damage(em, e, hd.Entity, dmg, dir * d.Impulse, hd.Position, tick, "shot")) ShotHits++;
                }
                else if (em.HasComponent<CarHealth>(hd.Entity)) CarWreck.Damage(em, hd.Entity, d.Damage * CarWreck.Row.bulletFactor, e, tick, "shot");   // #15
            }
        }
        // #15: traffic dummies shot this update, now that the query is done (Unpark instantiates a car and destroys the dummy)
        foreach (var (dummy, by, dmg) in m_RowShots) HitRow(em, dummy, by, float3.zero, dmg, tick, "shot");
        m_RowShots.Clear();
        m_Unparked.Clear();

        // grenades: one sweep per server tick
        if (m_LastTick == tick) return;
        uint from = tick;
        m_LastTick = tick;
        for (int n = m_Nades.Length - 1; n >= 0; n--)
        {
            var nd = m_Nades[n];
            bool boom = false; float3 at = nd.Prev;
            for (uint k = math.max(from, nd.Tick0 + 1); (int)(tick - k) >= 0 && !boom; k++)
            {
                float t = (k - nd.Tick0) / 60f;
                float3 p = GunDefs.Ballistic(nd.Origin, nd.Vel, t);
                m_Cast.Clear();
                var input = new ColliderCastInput(m_Ball, nd.Prev, p);
                if (pw.CollisionWorld.CastCollider(input, ref m_Cast))
                {
                    float best = 2f;
                    foreach (var h in m_Cast)
                        if (h.Entity != nd.Shooter && h.Fraction < best && Hittable(pw.CollisionWorld, h.RigidBodyIndex)) { best = h.Fraction; at = h.Position + h.SurfaceNormal * 0.15f; }
                    boom = best <= 1f;
                }
                if (!boom && k - nd.Tick0 >= GunDefs.FuseTicks) { boom = true; at = p; }
                nd.Prev = p;
            }
            if (boom)
            {
                Blast(em, pw.CollisionWorld, nd.Shooter, at, GunDefs.Get(GunSlot.Launcher), tick);
                if (em.Exists(nd.Shooter) && em.HasComponent<Gun>(nd.Shooter))
                {   // the authoritative impact on the shooter's ghost: every client plays the blast there and retires its copy
                    var g = em.GetComponentData<Gun>(nd.Shooter); g.BoomSeq++; g.BoomPos = at; em.SetComponentData(nd.Shooter, g);
                }
                m_Nades.RemoveAtSwapBack(n);
            }
            else m_Nades[n] = nd;
        }
    }

    static bool Hittable(in CollisionWorld cw, int body)
    {
        uint b = cw.Bodies[body].Collider.Value.GetCollisionFilter().BelongsTo;
        return (b & (Layers.Static | Layers.Capsule | Layers.Car | Layers.Dummy)) != 0;
    }

    /// The eye moved back to the first wall between the head and it (hugging a wall must not shoot through it).
    static float3 SafeEye(in CollisionWorld cw, float3 pos, in Gun g)
    {
        float3 head = GunDefs.Head(pos, g.Crouched != 0), eye = GunDefs.Eye(pos, g.AimYaw, g.View, g.Aiming != 0, g.Crouched != 0, g.Side);
        var input = new RaycastInput { Start = head, End = eye, Filter = new CollisionFilter { BelongsTo = ~0u, CollidesWith = Layers.Static } };
        return cw.CastRay(input, out var h) ? math.lerp(head, eye, h.Fraction * 0.8f) : eye;
    }

    bool Nearest(in CollisionWorld cw, float3 from, float3 to, uint mask, Entity self, out RaycastHit best, Entity self2 = default)
    {
        best = default; best.Fraction = 2f;
        m_Ray.Clear();
        if (!cw.CastRay(new RaycastInput { Start = from, End = to, Filter = new CollisionFilter { BelongsTo = ~0u, CollidesWith = mask } }, ref m_Ray)) return false;
        foreach (var h in m_Ray) if (h.Entity != self && (self2 == Entity.Null || h.Entity != self2) && h.Fraction < best.Fraction) best = h;
        return best.Fraction <= 1f;
    }

    /// One explosion (grenade, launcher round, a car's fuse: #15): falloff damage, ragdoll impulses, car pushes and car
    /// health damage. skip0 / skip1: characters it must not touch (occupants a car blast already threw out).
    public void Blast(EntityManager em, in CollisionWorld cw, Entity shooter, float3 at, in GunDef d, uint tick, string why = "grenade", Entity skip0 = default, Entity skip1 = default, Entity hop = default)
    {
        Explosions++;
        EventLog.Write(World, tick, shooter, "gun_explode", why, $"\"x\":{at.x:0.0},\"y\":{at.y:0.0},\"z\":{at.z:0.0}");
        m_Dist.Clear();
        cw.CalculateDistance(new PointDistanceInput { Position = at, MaxDistance = d.BlastRadius, Filter = new CollisionFilter { BelongsTo = ~0u, CollidesWith = Layers.Capsule | Layers.Car | Layers.Dummy } }, ref m_Dist);
        var seen = new NativeHashSet<Entity>(16, Allocator.Temp);
        foreach (var h in m_Dist)
        {
            var ve = h.Entity;
            if (!seen.Add(ve) || !em.Exists(ve) || (ve == skip0 && skip0 != Entity.Null) || (ve == skip1 && skip1 != Entity.Null)) continue;
            float fall = 1f - math.saturate(h.Distance / d.BlastRadius);
            float3 c = em.HasComponent<LocalTransform>(ve) ? em.GetComponentData<LocalTransform>(ve).Position : h.Position;
            float3 away = math.normalizesafe(c - at + new float3(0, 0.3f, 0), new float3(0, 1, 0));
            if (em.HasComponent<TrafficRow>(ve)) { HitRow(em, ve, shooter, (away * 9f + new float3(0, 5f, 0)) * fall, CarWreck.Row.blastDamage * fall, tick, "blast"); continue; }
            if (em.HasComponent<MeleeBody>(ve)) { BlastHits++; Damage(em, shooter, ve, d.BlastDamage * fall, away * d.BlastImpulse * fall + new float3(0, d.BlastImpulse * 0.4f * fall, 0), c, tick, "blast"); }
            else if (em.HasComponent<PhysicsVelocity>(ve) && em.HasComponent<PhysicsMass>(ve))
            {
                if (em.HasComponent<CarHealth>(ve)) CarWreck.Damage(em, ve, CarWreck.Row.blastDamage * fall, shooter, tick, "blast");   // #15
                var m = em.GetComponentData<PhysicsMass>(ve);
                if (m.InverseMass <= 0) continue;
                var v = em.GetComponentData<PhysicsVelocity>(ve);
                float k = ve == hop && hop != Entity.Null ? 0.4f : 1f;                     // #15: the exploding car itself only hops
                v.Linear += (away * 9f + new float3(0, 5f, 0)) * fall * k;                  // ~9 m/s shove at the centre
                v.Angular += new float3(2f, 0, 1.5f) * fall * k;
                em.SetComponentData(ve, v);
            }
        }
    }

    /// A bullet or blast hit a traffic dummy (#15): a parked row becomes a real car on its spot now (shoved and damaged
    /// here); a driving row is promoted by TrafficSystem (contact path, Astra 4) and shoved and damaged once the car exists.
    /// Never call it inside a query: unparking is a structural change.
    public void HitRow(EntityManager em, Entity dummy, Entity by, float3 dv, float dmg, uint tick, string why)
    {
        if (!em.Exists(dummy) || !em.HasComponent<TrafficRow>(dummy))
        {   // a later round of the same burst: the dummy already became a car
            if (m_Unparked.TryGetValue(dummy, out var was) && em.Exists(was)) CarWreck.Damage(em, was, dmg, by, tick, why);
            return;
        }
        int row = em.GetComponentData<TrafficRow>(dummy).Row;
        var tr = World.GetExistingSystemManaged<TrafficSystem>();
        var car = tr != null ? tr.Unpark(dummy, tick) : Entity.Null;
        if (car != Entity.Null)
        {
            m_Unparked[dummy] = car;
            var v = em.GetComponentData<PhysicsVelocity>(car);
            v.Linear += dv; v.Angular += new float3(2f, 0, 1.5f) * math.length(dv) / 10f;
            em.SetComponentData(car, v);
            CarWreck.Damage(em, car, dmg, by, tick, why);
            return;
        }
        var tc = World.GetExistingSystemManaged<TrafficContactSystem>();
        if (tc == null) return;
        tc.Requests.Add((dummy, by));
        m_Shove.Add((row, dv, tick, dmg, by, why));
    }

    void ApplyShoves(EntityManager em, uint tick)
    {
        if (m_Shove.Count == 0) return;
        var tr = World.GetExistingSystemManaged<TrafficSystem>();
        for (int k = m_Shove.Count - 1; k >= 0; k--)
        {
            var (row, dv, t0, dmg, by, why) = m_Shove[k];
            if (tr?.Promoter != null && tr.Promoter.Cars.TryGetValue(row, out var car) && em.Exists(car) && em.HasComponent<PhysicsVelocity>(car))
            {
                var v = em.GetComponentData<PhysicsVelocity>(car);
                v.Linear += dv; v.Angular += new float3(2f, 0, 1.5f) * math.length(dv) / 10f;
                em.SetComponentData(car, v);
                CarWreck.Damage(em, car, dmg, by, tick, why);   // #15
                m_Shove.RemoveAt(k);
            }
            else if (tick - t0 > 10) m_Shove.RemoveAt(k);
        }
    }

    /// Damage + reaction through the ragdoll triggers: small impulse = flinch, lethal = knockdown (gets up healed).
    public static bool Damage(EntityManager em, Entity shooter, Entity ve, float dmg, float3 impulse, float3 point, uint tick, string why)
    {
        if (!em.HasComponent<ThirdPersonCharacterControl>(ve) || !em.HasComponent<RagdollTrigger>(ve)) return false;
        var ctl = em.GetComponentData<ThirdPersonCharacterControl>(ve);
        if (ctl.Seated != 0 || ctl.Knocked != 0) return false;
        var body = em.GetComponentData<MeleeBody>(ve);
        if (body.Dead != 0) return false;
        body.Health -= dmg;
        body.LastHitTickPrev = body.LastHitTick; body.LastHitTick = tick;
        var trig = em.GetComponentData<RagdollTrigger>(ve);
        bool lethal = body.Health <= 0f;
        if (lethal)
        {
            body.StunUntil = tick + 120; body.StunTier = HitTier.Knockdown;
            float m = math.max(math.length(impulse), 90f);
            // guns kill (slice 7, GTA): a dead ragdoll; players respawn (PlayerRespawnSystem). Fists still only knock down.
            RagdollAuthoritySystem.Write(ref trig, TriggerKind.Death, RigDef.Chest, math.normalizesafe(impulse) * m + new float3(0, 20f, 0), point, tick);
            body.Dead = 1;
            Kills++;
        }
        else RagdollAuthoritySystem.Write(ref trig, TriggerKind.Hit, RigDef.Chest, impulse, point, tick);
        em.SetComponentData(ve, body);
        em.SetComponentData(ve, trig);
        Hits++;
        if (MeleeHitSystem.Record) MeleeHitSystem.Recent.Add((shooter, ve, MeleeResult.Hit));   // Life: crimes and witnesses
        EventLog.Write(em.World, tick, ve, lethal ? "gun_down" : "gun_hit", why, $"\"dmg\":{dmg:0},\"by\":\"{shooter.Index}:{shooter.Version}\"");
        return true;
    }
}

/// Server: shots of this gun already resolved.
public struct GunServer : IComponentData { public uint Shots; }
