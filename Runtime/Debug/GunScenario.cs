using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;
using UnityEngine;

/// CharLab net check (-vice-test charnet: in-process server + 2 clients, tools/run-net.ps1). A server director sends each
/// client the gun input it wants (RPC, through the real CharInput path: prediction, the input buffer and lag
/// compensation all run) and checks the server's results: pistol shots hit exactly once each, the rifle knocks B down,
/// a grenade explodes and hits, every view replicates. Owner prediction error comes from the Ladder3 collector.
public static class GunScenario
{
    public static bool Active => ViceArgs.Test == "charnet";
}

public struct GunWantRpc : IRpcCommand
{
    public float2 Move;
    public float AimYaw, AimPitch;
    public byte Weapon, Fire, Aim, View, Track, Crouch, Sprint;   // Track: aim at the other player as this client sees it (a real player's view)
    public int Presses, Jumps, Interacts, Covers, Slides, Passengers;   // Slides: one crouch press each (the sprint slide)
    public float Throttle, Steer;   // seated driver: the vehicle input (bike / boat beats)
}

[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(GhostInputSystemGroup))]
[UpdateAfter(typeof(ClientInputSystem))]
public partial class GunScenarioInputSystem : SystemBase
{
    GunWantRpc m_Want;
    int m_Done, m_CrouchWait, m_Jumped, m_Interacted, m_Covered, m_Slid, m_Passed;
    bool m_Have;

    protected override void OnCreate() { if (!GunScenario.Active || World.IsServer()) Enabled = false; }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<GunWantRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>()))
        {
            using var rpcs = q.ToEntityArray(Allocator.Temp);
            foreach (var r in rpcs) { m_Want = em.GetComponentData<GunWantRpc>(r); m_Have = true; }
            em.DestroyEntity(rpcs);
        }
        if (!m_Have) return;
        var w = m_Want;
        if (w.Track != 0)
        {
            float3 me = default, other = default; bool haveMe = false, haveOther = false, meCrouched = false;
            foreach (var (xf, e) in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<PlayerTag>().WithEntityAccess())
            {
                bool local = em.HasComponent<GhostOwnerIsLocal>(e) && em.IsComponentEnabled<GhostOwnerIsLocal>(e);
                if (local) { me = xf.ValueRO.Position; haveMe = true; meCrouched = em.GetComponentData<ThirdPersonCharacterControl>(e).Crouched != 0; } else { other = xf.ValueRO.Position; haveOther = true; }
            }
            if (haveMe && haveOther)
            {
                float3 target = other + new float3(0, 1.25f, 0);
                float yaw = w.AimYaw, pitch = w.AimPitch;
                for (int i = 0; i < 3; i++)
                {
                    float3 d = target - GunDefs.Eye(me, yaw, ViewMode.Third, w.Aim != 0, meCrouched);
                    yaw = math.degrees(math.atan2(d.x, d.z)); pitch = math.degrees(math.atan2(d.y, math.length(d.xz)));
                }
                w.AimYaw = yaw; w.AimPitch = pitch;
            }
        }
        m_CrouchWait = math.max(0, m_CrouchWait - 1);
        foreach (var (ci, ctl) in SystemAPI.Query<RefRW<CharInput>, RefRO<ThirdPersonCharacterControl>>().WithAll<PlayerTag, GhostOwnerIsLocal>())
        {
            var c = new CharInput { Move = w.Move, AimYaw = w.AimYaw, AimPitch = w.AimPitch, Weapon = w.Weapon, Fire = w.Fire, Aim = w.Aim, View = w.View, Sprint = w.Sprint };
            if (w.Presses > m_Done) { c.FirePress.Set(); if (w.Weapon == GunSlot.Fists) c.Attack.Set(); m_Done++; }   // fists: the press is a blow
            if (w.Jumps > m_Jumped) { c.Jump.Set(); m_Jumped++; }
            if (w.Interacts > m_Interacted) { c.Interact.Set(); m_Interacted++; }
            if (w.Covers > m_Covered) { c.Cover.Set(); m_Covered++; }
            if (w.Passengers > m_Passed) { c.Passenger.Set(); m_Passed++; }
            if (w.Slides > m_Slid) { c.Crouch.Set(); m_Slid++; m_CrouchWait = 20; }
            else if (ctl.ValueRO.WantCrouch != w.Crouch && m_CrouchWait == 0) { c.Crouch.Set(); m_CrouchWait = 20; }   // toggle until the predicted state matches
            ci.ValueRW = c;
        }
        foreach (var (seat, ctl) in SystemAPI.Query<RefRO<PlayerSeat>, RefRO<ThirdPersonCharacterControl>>().WithAll<PlayerTag, GhostOwnerIsLocal>())
        {   // a seated driver's stick: the director's throttle / steer on its own (predicted) vehicle
            var car = seat.ValueRO.Car;
            if (ctl.ValueRO.Seated == 0 || car == Entity.Null || !em.HasComponent<VehicleInput>(car)) continue;
            if ((ctl.ValueRO.SeatSide & SeatId.Mask) == SeatId.Passenger) continue;
            if (w.Throttle != 0 || w.Steer != 0) em.SetComponentData(car, new VehicleInput { Throttle = w.Throttle, Steer = w.Steer });
        }
    }
}

/// Server: the director.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
public partial class GunScenarioSystem : SystemBase
{
    readonly string[] k_Beats = {
        "pistol_exact",
        "headshot",
        "crouch_under",
        "crouch_fire",
        "land_roll",
        "hard_land",
        "crouch_roll",
        "slide",
        "vault",
        "cover",
        "ledge",
        "car_door",
        "drive_by",
        "bail_out",
        "rifle_death",
        "launcher_blast",
        "views",
        "moving_target",
        "moving_shooter",
        "car_moving",
        "car_jack",
        "ladder",
        "swim",
        "takedown",
        "pickup",
        "parachute",
        "zipline",
        "climb",
        "car_jack_npc",
        "car_passenger",
        "push",
        "bike",
        "boat",
        "cash",
        "mission",
        "sprint",
        "car_wreck",
        "sound_cues",
        "hidden_package",
        "car_model",
        "ammo_pickup",
        "pay_spray",
        "gun_shop",
        "car_radio",
    };   // one beat per line: tickets add lines, never edit one shared line
    readonly List<(string name, string result, string note)> m_Out = new();
    readonly Dictionary<int, GunWantRpc> m_Want = new(), m_Sent = new();
    int m_Beat = -1, m_Step, m_NidA, m_NidB;
    uint m_StepTick;
    float m_Start = -1;
    float3 m_Base, m_Fwd, m_Dive;
    Entity A, B;
    bool m_Done;
    int m_Shots0, m_ShotHits0, m_Kills0, m_Boom0, m_Blast0, m_Peds0;

    protected override void OnCreate()
    {
        if (!GunScenario.Active) { Enabled = false; return; }
        RequireForUpdate<GameReady>();
        RequireForUpdate<MeleeConfig>();
    }

    protected override void OnUpdate()
    {
        if (m_Done) return;
        Direct();
        if (m_Done) return;
        var em = EntityManager;
        var conns = new List<(int, Entity)>();
        foreach (var (nid, conn) in SystemAPI.Query<RefRO<NetworkId>>().WithAll<NetworkStreamInGame>().WithEntityAccess()) conns.Add((nid.ValueRO.Value, conn));
        foreach (var (id, conn) in conns)
        {
            if (!m_Want.TryGetValue(id, out var w)) continue;
            if (m_Sent.TryGetValue(id, out var last) && last.Equals(w)) continue;
            m_Sent[id] = w;
            var r = em.CreateEntity();
            em.AddComponentData(r, w);
            em.AddComponentData(r, new SendRpcCommandRequest { TargetConnection = conn });
        }
    }

    void Direct()
    {
        var em = EntityManager;
        uint tick = SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick;
        if (m_Start < 0) m_Start = UnityEngine.Time.realtimeSinceStartup;
        float elapsed = UnityEngine.Time.realtimeSinceStartup - m_Start;
        if (elapsed > ViceArgs.Warmup + 900f) { Finish("timeout"); return; }   // 33 beats needed ~210 s; 42+ ran past 330 s, 46 (car_radio with a passenger, last) past 600 s on TV
        if (m_Beat < 0)
        {
            if (elapsed < ViceArgs.Warmup) return;
            var players = new List<(int nid, Entity e)>();
            foreach (var (o, e) in SystemAPI.Query<RefRO<GhostOwner>>().WithAll<PlayerTag, Gun>().WithEntityAccess()) players.Add((o.ValueRO.NetworkId, e));
            if (players.Count < 2) return;
            players.Sort((x, y) => x.nid.CompareTo(y.nid));
            (m_NidA, A) = players[0]; (m_NidB, B) = players[1];
            var gt = SystemAPI.GetSingletonRW<GameTuning>();
            gt.ValueRW.TrafficDensity = 0; gt.ValueRW.PedDensity = 0;      // nobody wanders into the line of fire
            var xf = em.GetComponentData<LocalTransform>(A);
            m_Base = xf.Position;
            m_Fwd = math.forward(xf.Rotation); m_Fwd.y = 0; m_Fwd = math.normalizesafe(m_Fwd, new float3(0, 0, 1));
            Next(tick);
            return;
        }
        foreach (var (o, e) in SystemAPI.Query<RefRO<GhostOwner>>().WithAll<PlayerTag, Gun>().WithEntityAccess())
        {   // players respawn as new entities after a gun death (slice 7)
            if (o.ValueRO.NetworkId == m_NidA) A = e; else if (o.ValueRO.NetworkId == m_NidB) B = e;
        }
        if (m_DrainUntil > 0)   // all selected beats closed: idle until the prediction check has its samples (short plans, uncapped batch fps)
        {
            if (Ladder3.PlayerCompared > 100 || UnityEngine.Time.realtimeSinceStartup > m_DrainUntil) Finish(null);
            return;
        }
        if (!em.Exists(A) || !em.Exists(B)) return;
        uint t = tick - m_StepTick;
        bool bKnocked = em.GetComponentData<ThirdPersonCharacterControl>(B).Knocked != 0;
        var gA = em.GetComponentData<Gun>(A);
        switch (k_Beats[m_Beat])
        {
            case "pistol_exact":       // 2 aimed pistol presses at 8 m: exactly 2 shots, 2 hits (34 each), B still up (the 3rd downs)
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Pistol, 1, 0); Step(tick); }
                else if (m_Step >= 1 && m_Step <= 2 && t > (m_Step == 1 ? 60u : 20u)) { Press(1); Step(tick); }   // a semi gun drops presses inside its 12-tick interval
                else if (m_Step == 3 && t > 60)
                {
                    int s = GunServerSystem.Shots - m_Shots0, h = GunServerSystem.ShotHits - m_ShotHits0;
                    float hp = em.GetComponentData<MeleeBody>(B).Health;
                    Close(s == 2 && h == 2 && !bKnocked && math.abs(hp - 32f) < 0.5f, $"shots {s} hits {h} health {hp:0}" + (h < s ? " miss: " + GunServerSystem.LastMiss + Diag(A) + Diag(B) : ""));
                }
                break;
            case "headshot":           // one aimed pistol shot at a standing head: x2 damage (68), classified in the rewound pose
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Pistol, 1, 0.37f); Step(tick); }
                else if (m_Step == 1 && t > 60) { Press(1); Step(tick); }
                else if (m_Step == 2 && t > 40)
                {
                    float hp = em.GetComponentData<MeleeBody>(B).Health;
                    Close(math.abs(hp - 32f) < 0.5f, $"health {hp:0} (68 = headshot)");
                }
                break;
            case "crouch_under":       // B crouches: a shot at standing head height passes over; at the crouched head it is a headshot
                if (m_Step == 0) { Place(8f); SetCrouch(m_NidB, 1); AimAt(GunSlot.Pistol, 1, 0.37f); Step(tick); }
                else if (m_Step == 1 && t > 60)
                {
                    if (em.GetComponentData<ThirdPersonCharacterControl>(B).Crouched == 0) { Close(false, "B never crouched"); break; }
                    Press(1); Step(tick);
                }
                else if (m_Step == 2 && t > 40)
                {
                    m_Note = $"over: hits {GunServerSystem.ShotHits - m_ShotHits0}";
                    if (GunServerSystem.ShotHits != m_ShotHits0) { Close(false, m_Note); break; }
                    AimAt(GunSlot.Pistol, 1, -0.33f, true); Step(tick);
                }
                else if (m_Step == 3 && t > 30) { Press(1); Step(tick); }
                else if (m_Step == 4 && t > 40)
                {
                    float hp = em.GetComponentData<MeleeBody>(B).Health;
                    SetCrouch(m_NidB, 0);
                    Close(math.abs(hp - 32f) < 0.5f, $"{m_Note}; crouched head: health {hp:0}");
                }
                break;
            case "crouch_fire":        // A crouched: lower eye (Gun.Crouched replicated), still hits B's chest; both stand again
                if (m_Step == 0) { Place(8f); SetCrouch(m_NidA, 1); Step(tick); }
                else if (m_Step == 1 && t > 60)
                {
                    if (em.GetComponentData<Gun>(A).Crouched == 0) { Close(false, "A's gun never saw the crouch"); break; }
                    AimAt(GunSlot.Pistol, 1, 0f, false, true); Step(tick);
                }
                else if (m_Step == 2 && t > 30) { Press(1); Step(tick); }
                else if (m_Step == 3 && t > 40)
                {
                    int h = GunServerSystem.ShotHits - m_ShotHits0;
                    SetCrouch(m_NidA, 0); Step(tick); m_Note = $"crouched hits {h}"; m_Ok = h == 1;
                }
                else if (m_Step == 4 && t > 60)
                {
                    bool up = em.GetComponentData<ThirdPersonCharacterControl>(A).Crouched == 0 && em.GetComponentData<ThirdPersonCharacterControl>(B).Crouched == 0;
                    Close(m_Ok && up, $"{m_Note}, both up {up}");
                }
                break;
            case "land_roll":          // A drops 8 m while moving: a landing roll (impact >= 8 m/s), no hard land, keeps going
            case "hard_land":          // A drops 8 m standing still: a hard landing (impact >= 10.5 m/s), held in place
            {
                bool roll = k_Beats[m_Beat] == "land_roll";
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Fists, 0, 0); Step(tick); }
                else if (m_Step == 1 && t > 30)
                {
                    m_Seen = 0;
                    if (roll) Move(m_NidA, m_Fwd.xz * 0.6f);
                    Teleport(A, m_Base + new float3(0, 8f, 0), m_Fwd); Step(tick);
                }
                else if (m_Step == 2 && t > 150)
                {
                    Move(m_NidA, 0);
                    int want = roll ? CharAct.LandRoll : CharAct.HardLand, other = roll ? CharAct.HardLand : CharAct.LandRoll;
                    Close((m_Seen & (1 << want)) != 0 && (m_Seen & (1 << other)) == 0 && ca.Act == 0, $"acts seen 0x{m_Seen:x}, act now {ca.Act}");
                }
                break;
            }
            case "crouch_roll":        // A crouched presses jump: a roll (crouch capsule, ~2.9 m), no jump, no fire during it, still crouched after
            {
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Pistol, 0, 0); SetCrouch(m_NidA, 1); m_Seen = 0; Step(tick); }
                else if (m_Step == 1 && t > 60)
                {
                    if (ca.Crouched == 0) { Close(false, "A never crouched"); break; }
                    m_P0 = em.GetComponentData<LocalTransform>(A).Position;
                    var w = m_Want[m_NidA]; w.AimYaw += 90f; w.Jumps++; m_Want[m_NidA] = w;   // roll sideways (along the facing)
                    Step(tick);
                }
                else if (m_Step == 2 && t > 10) { Press(1); Step(tick); }               // a press mid-roll must not fire
                else if (m_Step == 3 && t > 80)
                {
                    float d = math.distance(em.GetComponentData<LocalTransform>(A).Position.xz, m_P0.xz);
                    int s = GunServerSystem.Shots - m_Shots0;
                    SetCrouch(m_NidA, 0);
                    Close((m_Seen & (1 << CharAct.Roll)) != 0 && d > 2f && d < 4.5f && s == 0 && ca.Crouched != 0, $"acts 0x{m_Seen:x} moved {d:0.00} m shots {s} crouched {ca.Crouched}");
                }
                break;
            }
            case "slide":              // A sprints north on the open lab ground and presses crouch: a slide (crouch capsule) that keeps
            {                          // the sprint speed and bleeds it off (~3 m with the stick let go), then stands up
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (ca.Act == CharAct.Slide && ca.Crouched != 0) m_Ok = true;
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Fists, 0, 0); Teleport(A, new float3(1f, 0.6f, 10f), new float3(0, 0, 1)); m_Seen = 0; m_Ok = false; Step(tick); }
                else if (m_Step == 1 && t > 30) { var w = m_Want[m_NidA]; w.AimYaw = 0; w.Move = new float2(0, 1); w.Sprint = 1; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t > 60)
                {
                    m_P0 = pa; m_Note = $"speed {math.length(em.GetComponentData<KinematicCharacterBody>(A).RelativeVelocity.xz):0.0}";
                    var w = m_Want[m_NidA]; w.Slides++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 3 && t > 10) { var w = m_Want[m_NidA]; w.Move = 0; w.Sprint = 0; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 4 && t > 80)
                {
                    float d = math.distance(pa.xz, m_P0.xz);
                    Close((m_Seen & (1 << CharAct.Slide)) != 0 && m_Ok && d > 2.5f && d < 7f && ca.Crouched == 0 && ca.WantCrouch == 0,
                          $"{m_Note} acts 0x{m_Seen:x} low {m_Ok} moved {d:0.00} m crouched {ca.Crouched}");
                }
                break;
            }
            case "sprint":             // A on the open lab ground walks north 2 s, then holds sprint 2 s (real move + sprint input):
            {                          // the sprint stretch covers >= 1.3 x the walk stretch (lab walk 5.5, sprint 7.5 m/s)
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;   // every step logs its tick, position and speed (play evidence)
                float v = math.length(em.GetComponentData<KinematicCharacterBody>(A).RelativeVelocity.xz);
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Fists, 0, 0); Teleport(A, new float3(1f, 0.6f, 10f), new float3(0, 0, 1)); Step(tick); }
                else if (m_Step == 1 && t > 30)
                {
                    m_P0 = pa; m_SprintT0 = tick; var w = m_Want[m_NidA]; w.AimYaw = 0; w.Move = new float2(0, 1); w.Sprint = 0; m_Want[m_NidA] = w; Step(tick);
                    Debug.Log($"[Vice] CHARNET sprint step walk-start tick {tick} z {pa.z:0.00} speed {v:0.00} (move N, sprint 0)");
                }
                else if (m_Step == 2 && t >= 120)
                {
                    m_P1 = pa; m_SprintT1 = tick; var w = m_Want[m_NidA]; w.Sprint = 1; m_Want[m_NidA] = w; Step(tick);
                    m_Note = $"walk {(m_SprintT1 - m_SprintT0) / Lanes.TickRate:0.00} s {math.distance(m_P1.xz, m_P0.xz):0.00} m end speed {v:0.00}";
                    Debug.Log($"[Vice] CHARNET sprint step walk-end/sprint-start tick {tick} z {pa.z:0.00} {m_Note} (move N, sprint 1)");
                }
                else if (m_Step == 3 && t >= 120)
                {
                    float walk = math.distance(m_P1.xz, m_P0.xz), run = math.distance(pa.xz, m_P1.xz), ratio = walk > 0 ? run / walk : 0;
                    m_Ok = walk > 1f && run >= 1.3f * walk;
                    m_Note += $"; sprint {(tick - m_SprintT1) / Lanes.TickRate:0.00} s {run:0.00} m end speed {v:0.00}; ratio {ratio:0.00} (need >= 1.30)";
                    Debug.Log($"[Vice] CHARNET sprint step sprint-end tick {tick} z {pa.z:0.00} {m_Note}");
                    var w = m_Want[m_NidA]; w.Move = 0; w.Sprint = 0; m_Want[m_NidA] = w; Step(tick);   // stop first: the input reaches A an RTT later
                }
                else if (m_Step == 4 && t > 30) Close(m_Ok, m_Note);
                break;
            }
            case "vault":              // A walks at the lab wall (top 1.0 m, 0.35 m deep) and presses jump: a vault, over and down on the far side
            {
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                float3 wall = LabPropsSystem.VaultWall;
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Fists, 0, 0); Teleport(A, new float3(wall.x, 0.6f, wall.z - 1.6f), new float3(0, 0, 1)); Step(tick); }
                else if (m_Step == 1 && t > 45)
                {
                    m_Seen = 0; m_P0 = em.GetComponentData<LocalTransform>(A).Position;
                    var w = m_Want[m_NidA]; w.AimYaw = 0; w.Move = new float2(0, 0.5f); m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 2 && t > 30) { var w = m_Want[m_NidA]; w.Jumps++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 3 && t > 90) { Move(m_NidA, 0); Step(tick); }   // stop first: the input reaches A an RTT later
                else if (m_Step == 4 && t > 30)
                {
                    float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                    bool grounded = em.GetComponentData<KinematicCharacterBody>(A).IsGrounded;
                    Close((m_Seen & (1 << CharAct.Vault)) != 0 && pa.z > wall.z + 0.5f && ca.Knocked == 0 && grounded,
                        $"acts 0x{m_Seen:x} start y {m_P0.y:0.00} z {m_P0.z:0.0} end z {pa.z:0.00} y {pa.y:0.00} grounded {grounded} knocked {ca.Knocked}");
                }
                break;
            }
            case "cover":              // Q at the lab wall (1.0 m: low cover): slide in crouched, slide right to the edge and stop,
            {                          // pop up and hit B behind the wall, then jump = vault over it
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                float3 wall = LabPropsSystem.VaultWall;
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Pistol, 0, 0);
                    Teleport(A, new float3(wall.x, 0.6f, wall.z - 2.2f), new float3(0, 0, 1));
                    Teleport(B, new float3(wall.x + 1.2f, 0.6f, wall.z + 7f), new float3(0, 0, -1));
                    var w = m_Want[m_NidA]; w.AimYaw = 0; w.AimPitch = 0; w.Aim = 0; m_Want[m_NidA] = w; m_Seen = 0; Step(tick);
                }
                else if (m_Step == 1 && t > 45) { var w = m_Want[m_NidA]; w.Covers++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t > 45)
                {
                    float gap = (wall.z - LabPropsSystem.VaultWallSize.z * 0.5f) - pa.z;
                    m_Note = $"in: cover {ca.Cover} cr {ca.Crouched} gap {gap:0.00}";
                    if (ca.Cover != 1 || ca.Crouched == 0 || gap < 0.25f || gap > 0.6f) { Close(false, m_Note); break; }
                    Move(m_NidA, new float2(0.7f, 0)); Step(tick);
                }
                else if (m_Step == 3 && t > 90)
                {
                    Move(m_NidA, 0);
                    m_Note += $"; edge x {pa.x - wall.x:0.00} cover {ca.Cover}";
                    if (ca.Cover != 1 || pa.x - wall.x < 1.0f || pa.x - wall.x > 1.5f) { Close(false, m_Note); break; }
                    Step(tick);
                }
                else if (m_Step == 4 && t > 30) { AimAt(GunSlot.Pistol, 1, 0); Step(tick); }
                else if (m_Step == 5 && t > 40) { Press(1); Step(tick); }
                else if (m_Step == 6 && t > 40)
                {
                    int h = GunServerSystem.ShotHits - m_ShotHits0;
                    m_Note += $"; pop hits {h} cr {ca.Crouched}";
                    if (h != 1) { Close(false, m_Note + " " + GunServerSystem.LastMiss); break; }
                    var w = m_Want[m_NidA]; w.Aim = 0; w.AimYaw = 0; w.AimPitch = 0; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 7 && t > 60) { var w = m_Want[m_NidA]; w.Jumps++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 8 && t > 90)
                {
                    Close((m_Seen & (1 << CharAct.Vault)) != 0 && ca.Cover == 0 && pa.z > wall.z + 0.4f, $"{m_Note}; vault acts 0x{m_Seen:x} z {pa.z - wall.z:0.00}");
                }
                break;
            }
            case "ledge":              // jump at ledge A (top 2.6 m): grab and hang; shimmy right to its end and stop; jump right =
            {                          // transfer across the 0.9 m gap to ledge B; jump = pull up on top; crouch-walk back off the
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);   // edge = drop to hang; crouch = let go
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                float3 la = LabPropsSystem.LedgeA, lb = LabPropsSystem.LedgeB;
                float front = la.z - LabPropsSystem.LedgeASize.z * 0.5f, edgeA = la.x + LabPropsSystem.LedgeASize.x * 0.5f;
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Fists, 0, 0); Teleport(A, new float3(la.x - 0.5f, 0.6f, front - 0.9f), new float3(0, 0, 1)); m_Seen = 0; m_Trace = ""; Step(tick); }
                else if (m_Step == 1 && t > 45) { var w = m_Want[m_NidA]; w.AimYaw = 0; w.Move = new float2(0, 0.5f); w.Jumps++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t <= 60)
                {
                    if (ca.Hang != 0) Move(m_NidA, 0);   // hold still once hanging: holding into the wall pulls up by itself (MiniCity)
                    var kb = em.GetComponentData<KinematicCharacterBody>(A);
                    if (t % 4 == 0) m_Trace += $" {t}:{pa.y:0.00}/{kb.RelativeVelocity.y:0.0}/{(kb.IsGrounded ? 1 : 0)}/{front - pa.z:0.00}";
                }
                else if (m_Step == 2 && t > 60)
                {
                    m_Note = $"grab: hang {ca.Hang} y {pa.y:0.00} gap {front - pa.z:0.00}";
                    if (ca.Hang != 1) { Close(false, m_Note + $" acts 0x{m_Seen:x} trace{m_Trace}"); break; }   // trace: tick:y/vy/grounded/gap
                    Move(m_NidA, new float2(0.7f, 0)); Step(tick);
                }
                else if (m_Step == 3 && t <= 150) { if (t % 10 == 0) m_Trace += $" {t}:{pa.x:0.00}/{ca.MoveVector.x:0.0}/{ca.Act}"; }
                else if (m_Step == 3 && t > 150)
                {
                    m_Note += $"; shimmy to {pa.x - edgeA:0.00} of the end";
                    if (ca.Hang != 1 || pa.x - edgeA < -0.8f || pa.x > edgeA) { Close(false, m_Note); break; }
                    m_Seen = 0; var w = m_Want[m_NidA]; w.Jumps++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 4 && t > 90)
                {
                    Move(m_NidA, 0);
                    m_Note += $"; transfer acts 0x{m_Seen:x} x {pa.x - (lb.x - LabPropsSystem.LedgeBSize.x * 0.5f):0.00} past B's end hang {ca.Hang}";
                    if (ca.Hang != 1 || (m_Seen & (1 << CharAct.HangShift)) == 0 || pa.x < lb.x - LabPropsSystem.LedgeBSize.x * 0.5f) { Close(false, m_Note); break; }
                    Step(tick);
                }
                else if (m_Step == 5 && t > 30) { m_Seen = 0; var w = m_Want[m_NidA]; w.Move = new float2(0, 0.5f); w.Jumps++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 6 && t > 20) { Move(m_NidA, 0); Step(tick); }
                else if (m_Step == 7 && t > 100)
                {
                    bool grounded = em.GetComponentData<KinematicCharacterBody>(A).IsGrounded;
                    m_Note += $"; pull up acts 0x{m_Seen:x} y {pa.y:0.00} grounded {grounded}" + (ca.Hang != 0 ? Probe(pa + new float3(0, 2.65f, 0), new float3(0, 0, 1f)) : "");
                    if (ca.Hang != 0 || (m_Seen & (1 << CharAct.PullUp)) == 0 || pa.y < 2.4f || !grounded) { Close(false, m_Note); break; }
                    m_Seen = 0; SetCrouch(m_NidA, 1); Step(tick);
                }
                else if (m_Step == 8 && t > 40) { Move(m_NidA, new float2(0, -0.5f)); Step(tick); }
                else if (m_Step == 9)
                {
                    if (ca.Hang != 0) { SetCrouch(m_NidA, 0); Move(m_NidA, 0); Step(tick); }
                    else if (t > 150) Close(false, m_Note + $"; no drop to hang y {pa.y:0.00} z {pa.z - front:0.00}");
                }
                else if (m_Step == 10 && t > 90)
                {
                    m_Note += $"; drop hang {ca.Hang} y {pa.y:0.00} z {front - pa.z:0.00}";
                    if (ca.Hang != 1) { Close(false, m_Note); break; }
                    SetCrouch(m_NidA, 1); Step(tick);
                }
                else if (m_Step == 11 && t > 60)
                {
                    bool grounded = em.GetComponentData<KinematicCharacterBody>(A).IsGrounded;
                    SetCrouch(m_NidA, 0);
                    Close(ca.Hang == 0 && grounded && pa.y < 0.3f, m_Note + $"; let go hang {ca.Hang} y {pa.y:0.00} grounded {grounded}");
                }
                break;
            }
            case "bike":               // A gets on a fresh bike (rider seat row), rides north, leans into a right turn, brakes, gets off;
            {                          // the bike stays upright through all of it (lean assist) and is owner-predicted on A's client
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    m_Veh = BikeBoat.Spawn(em, VehicleType.Bike, new float3(1f, 1.0f, 14f), quaternion.identity);
                    if (m_Veh == Entity.Null) { Close(false, "no bike prefab"); break; }
                    m_LeanMax = 0; m_UpMin = 1; Step(tick);
                    break;
                }
                if (!em.Exists(m_Veh)) { Close(false, "bike gone"); break; }
                var bx = em.GetComponentData<LocalTransform>(m_Veh);
                float3 bf = math.rotate(bx.Rotation, new float3(0, 0, 1)); bf.y = 0; bf = math.normalizesafe(bf, new float3(0, 0, 1));
                float3 bup = math.rotate(bx.Rotation, math.up());
                float lean = math.degrees(math.asin(math.clamp(math.dot(bup, math.cross(math.up(), bf)), -1f, 1f)));
                float bspeed = math.length(em.GetComponentData<Unity.Physics.PhysicsVelocity>(m_Veh).Linear);
                if (m_Step >= 3) { m_LeanMax = math.max(m_LeanMax, lean); m_UpMin = math.min(m_UpMin, bup.y); }
                if (m_Step == 1 && t > 60)
                {
                    var flat = quaternion.LookRotationSafe(bf, math.up());
                    Teleport(A, bx.Position + math.rotate(flat, new float3(-2f, 0, -0.5f)) + new float3(0, 0.25f - VehicleRows.Bike.RestLength - 0.34f, 0), bf);
                    m_Note = $"parked y {bx.Position.y:0.00} up {bup.y:0.000}"; m_Seen = 0; Step(tick);
                }
                else if (m_Step == 2 && t > 20) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 3 && t > 175)
                {
                    bool seated = ca.Seated != 0 && em.GetComponentData<ViceCar>(m_Veh).Driver == A && (ca.SeatSide & SeatId.Mask) == SeatId.Rider;
                    m_Note += $"; on: acts 0x{m_Seen:x} seated {seated} side {ca.SeatSide}";
                    if (!seated) { Close(false, m_Note); break; }
                    m_P0 = bx.Position; var w = m_Want[m_NidA]; w.Throttle = 1; w.Steer = 0; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 4 && t > 72) { m_Note += $"; ride {bspeed:0.0} m/s"; var w = m_Want[m_NidA]; w.Steer = 0.5f; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 5 && t > 60) { m_Note += $"; turn {bspeed:0.0} m/s lean {lean:0.0}"; var w = m_Want[m_NidA]; w.Throttle = -1; w.Steer = 0; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 6 && (bspeed < 1f || t > 180))
                {
                    var w = m_Want[m_NidA]; w.Throttle = 0; w.Steer = 0; m_Want[m_NidA] = w;
                    m_Note += $"; braked {bspeed:0.0} m/s moved {math.distance(bx.Position.xz, m_P0.xz):0.0} m";
                    Step(tick);
                }
                else if (m_Step == 7 && t > 20) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; m_Seen = 0; Step(tick); }
                else if (m_Step == 8 && t > 130)
                {
                    bool free = em.GetComponentData<ViceCar>(m_Veh).Driver == Entity.Null;
                    float moved = math.distance(bx.Position.xz, m_P0.xz);
                    Close(ca.Seated == 0 && free && moved > 8f && m_LeanMax > 8f && m_UpMin > 0.6f && bup.y > 0.95f,
                        m_Note + $"; off: acts 0x{m_Seen:x} seated {ca.Seated} free {free} lean max {m_LeanMax:0.0} deg up min {m_UpMin:0.00} up {bup.y:0.000}");
                }
                break;
            }
            case "boat":               // a fresh boat floats in the lab boat basin by its west wall; A on the wall top gets in (helm seat row),
            {                          // the prop pushes it ahead, rudder + wash turn it; it stays afloat and level; A gets out
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    m_Veh = BikeBoat.Spawn(em, VehicleType.Boat, BikeBoat.LabBoat, quaternion.identity);
                    if (m_Veh == Entity.Null) { Close(false, "no boat prefab"); break; }
                    m_UpMin = 1; Step(tick);
                    break;
                }
                if (!em.Exists(m_Veh)) { Close(false, "boat gone"); break; }
                var bx = em.GetComponentData<LocalTransform>(m_Veh);
                float3 bf = math.rotate(bx.Rotation, new float3(0, 0, 1)); bf.y = 0; bf = math.normalizesafe(bf, new float3(0, 0, 1));
                float3 bup = math.rotate(bx.Rotation, math.up());
                float yaw = math.degrees(math.atan2(bf.x, bf.z));
                if (m_Step >= 2) m_UpMin = math.min(m_UpMin, bup.y);
                if (m_Step >= 4)       // every tick from throttle-on through the steer, coast and exit: height over the water
                {
                    float dyt = bx.Position.y - LabPropsSystem.PoolWater;
                    m_DyMin = math.min(m_DyMin, dyt); m_DyMax = math.max(m_DyMax, dyt);
                }
                if (m_Step == 1 && t > 90)
                {
                    float wy = LabPropsSystem.PoolWater;
                    m_Note = $"float y {bx.Position.y - wy:0.00} over the water, up {bup.y:0.000}";
                    if (bx.Position.y < wy - 0.3f || bx.Position.y > wy + 0.5f) { Close(false, m_Note); break; }
                    Teleport(A, new float3(LabPropsSystem.BasinC.x - 3.5f, LabPropsSystem.PoolWall + 0.1f, bx.Position.z + 0.2f), new float3(0, 0, 1));
                    m_Seen = 0; Step(tick);
                }
                else if (m_Step == 2 && t > 20) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 3 && t > 175)
                {
                    bool seated = ca.Seated != 0 && em.GetComponentData<ViceCar>(m_Veh).Driver == A && (ca.SeatSide & SeatId.Mask) == SeatId.Helm;
                    m_Note += $"; in: acts 0x{m_Seen:x} seated {seated} side {ca.SeatSide}";
                    if (!seated) { Close(false, m_Note); break; }
                    m_P0 = bx.Position; m_DyMin = 1e9f; m_DyMax = -1e9f; var w = m_Want[m_NidA]; w.Throttle = 0.5f; w.Steer = 0; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 4 && t > 40)
                {
                    m_Moved = math.distance(bx.Position.xz, m_P0.xz); m_Yaw0 = yaw;
                    m_Note += $"; thrust moved {m_Moved:0.00} m";
                    var w = m_Want[m_NidA]; w.Throttle = 0.4f; w.Steer = 1; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 5 && t > 60)
                {
                    m_Turned = math.abs(math.degrees(math.atan2(math.sin(math.radians(yaw - m_Yaw0)), math.cos(math.radians(yaw - m_Yaw0)))));
                    m_Note += $"; steer dy {m_DyMin:0.00}..{m_DyMax:0.00} up min {m_UpMin:0.00}";
                    if (m_DyMin <= -0.3f || m_DyMax >= 0.5f || m_UpMin <= 0.85f) { Close(false, m_Note + " (left -0.3..0.5 m / up 0.85 while steering)"); break; }
                    var vin = em.GetComponentData<VehicleInput>(m_Veh); var vst = em.GetComponentData<VehicleState>(m_Veh);
                    m_Note += $"; turned {m_Turned:0.0} deg (in thr {vin.Throttle:0.00} steer {vin.Steer:0.00} smooth {vst.SteerSmoothed:0.00} wet 0x{vst.GroundedMask:x} wy {em.GetComponentData<Unity.Physics.PhysicsVelocity>(m_Veh).Angular.y:0.00})";
                    var w = m_Want[m_NidA]; w.Throttle = 0; w.Steer = 0; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 6 && t > 60)
                {
                    m_Note += $"; afloat y {bx.Position.y - LabPropsSystem.PoolWater:0.00} dy {m_DyMin:0.00}..{m_DyMax:0.00} up min {m_UpMin:0.00}";
                    var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; m_Seen = 0; Step(tick);
                }
                else if (m_Step == 7 && t > 130)
                {
                    bool free = em.GetComponentData<ViceCar>(m_Veh).Driver == Entity.Null;
                    float dy = bx.Position.y - LabPropsSystem.PoolWater;
                    Close(ca.Seated == 0 && free && m_Moved > 0.3f && m_Turned > 5f && m_UpMin > 0.85f && dy > -0.3f && dy < 0.5f && m_DyMin > -0.3f && m_DyMax < 0.5f,
                        m_Note + $"; out: acts 0x{m_Seen:x} seated {ca.Seated} free {free} dy {m_DyMin:0.00}..{m_DyMax:0.00}");
                }
                break;
            }
            case "car_door":           // A presses use beside its parked car: walks to the driver door, enter clip, seated (server seat
            {                          // commit); use again: exit clip out to the door, standing, the seat free
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    float3 pa = em.GetComponentData<LocalTransform>(A).Position; float bd = 1e9f; m_Car = Entity.Null;
                    foreach (var (cx, vc, ce) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<ViceCar>>().WithEntityAccess())
                        if (vc.ValueRO.Driver == Entity.Null && math.distance(cx.ValueRO.Position, pa) < bd) { bd = math.distance(cx.ValueRO.Position, pa); m_Car = ce; }
                    if (m_Car == Entity.Null) { Close(false, "no free car"); break; }
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    float3 f = math.rotate(c.Rotation, new float3(0, 0, 1)); f.y = 0; f = math.normalizesafe(f);
                    var flat = quaternion.LookRotationSafe(f, math.up());
                    Teleport(A, c.Position + math.rotate(flat, new float3(-3f, 0, -1f)) + new float3(0, 0.2f - Lanes.CarRide, 0), f);
                    Step(tick);
                }
                else if (m_Step == 1 && t > 45) { m_Seen = 0; var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t > 175)
                {
                    bool seated = ca.Seated != 0 && em.GetComponentData<ViceCar>(m_Car).Driver == A;
                    m_Note = $"in: acts 0x{m_Seen:x} seated {seated}";
                    if (!seated || (m_Seen & (1 << CharAct.CarIn)) == 0) { Close(false, m_Note); break; }
                    m_Seen = 0; var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 3 && t > 135)
                {
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    float d = math.distance(em.GetComponentData<LocalTransform>(A).Position.xz, c.Position.xz);
                    bool free = em.GetComponentData<ViceCar>(m_Car).Driver == Entity.Null;
                    Close((m_Seen & (1 << CharAct.CarOut)) != 0 && ca.Seated == 0 && ca.Act == 0 && free && d > 1.0f && d < 2.5f,
                        $"{m_Note}; out: acts 0x{m_Seen:x} seated {ca.Seated} act {ca.Act} free {free} dist {d:0.00}");
                }
                break;
            }
            case "drive_by":           // A in its parked car, pistol aimed out of the window at B 8 m to the side: the shot hits B, not the car
            {
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Pistol, 0, 0); Step(tick); }
                else if (m_Step == 1 && t > 30)
                {
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    float3 f = math.rotate(c.Rotation, new float3(0, 0, 1)); f.y = 0; f = math.normalizesafe(f);
                    var flat = quaternion.LookRotationSafe(f, math.up());
                    Teleport(A, c.Position + math.rotate(flat, new float3(-2.5f, 0, 0)) + new float3(0, 0.2f - Lanes.CarRide, 0), f);
                    var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 2 && t > 175)
                {
                    if (ca.Seated == 0) { Close(false, "never seated"); break; }
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    float3 f = math.rotate(c.Rotation, new float3(0, 0, 1)); f.y = 0; f = math.normalizesafe(f);
                    var flat = quaternion.LookRotationSafe(f, math.up());
                    Teleport(B, c.Position + math.rotate(flat, new float3(-8f, 0, 0)) + new float3(0, 0.3f - Lanes.CarRide, 0), -math.rotate(flat, new float3(-1, 0, 0)));
                    em.SetComponentData(B, MeleeTable.FreshBody(SystemAPI.GetSingleton<MeleeConfig>().Blob));
                    AimAt(GunSlot.Pistol, 1, 0, false, true); Step(tick);
                }
                else if (m_Step == 3 && t > 40) { Press(1); Step(tick); }
                else if (m_Step == 4 && t > 40)
                {
                    int s = GunServerSystem.Shots - m_Shots0, h = GunServerSystem.ShotHits - m_ShotHits0;
                    var w = m_Want[m_NidA]; w.Aim = 0; m_Want[m_NidA] = w;
                    Close(s == 1 && h == 1 && ca.Seated != 0, $"shots {s} hits {h} seated {ca.Seated}" + (h < s ? " " + GunServerSystem.LastMiss : ""));
                }
                break;
            }
            case "bail_out":           // still seated: the car is pushed to 10 m/s and A presses use: thrown out, lands in a roll, up
            {
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (m_Step <= 1 && em.Exists(m_Car))
                {
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    var v = em.GetComponentData<Unity.Physics.PhysicsVelocity>(m_Car);
                    v.Linear = math.rotate(c.Rotation, new float3(0, 0, 10f)); v.Linear.y = 0; em.SetComponentData(m_Car, v);
                }
                if (m_Step == 0) { if (ca.Seated == 0) { Close(false, "not seated"); break; } m_Seen = 0; Step(tick); }
                else if (m_Step == 1 && t > 40) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t > 150)
                {
                    float d = math.distance(em.GetComponentData<LocalTransform>(A).Position.xz, em.GetComponentData<LocalTransform>(m_Car).Position.xz);
                    Close((m_Seen & (1 << CharAct.Bail)) != 0 && (m_Seen & (1 << CharAct.LandRoll)) != 0 && ca.Seated == 0 && ca.Knocked == 0 && ca.Act == 0,
                        $"acts 0x{m_Seen:x} seated {ca.Seated} knocked {ca.Knocked} act {ca.Act} from car {d:0.0} m");
                }
                break;
            }
            case "rifle_death":        // hold the rifle trigger: B dies (a gun kill, no get-up), then respawns as a fresh player
                if (m_Step == 0) { if (!bKnocked || t > 900) { Place(10f); AimAt(GunSlot.Rifle, 1, 0); m_Resp0 = PlayerRespawnSystem.Respawns; Step(tick); } }
                else if (m_Step == 1 && t > 45) { Hold(true); Step(tick); }
                else if (m_Step == 3)
                {
                    var bb = em.GetComponentData<MeleeBody>(B);
                    if (PlayerRespawnSystem.Respawns > m_Resp0 && !bKnocked && bb.Dead == 0)
                        Close(bb.Health > 99f && t > 200, $"{m_Note}; respawned after {t} ticks, health {bb.Health:0}");
                    else if (t > 600) Close(false, $"{m_Note}; no respawn (respawns {PlayerRespawnSystem.Respawns - m_Resp0}, knocked {bKnocked}, dead {bb.Dead})");
                }
                else if (m_Step == 2)
                {
                    int s = GunServerSystem.Shots - m_Shots0, h = GunServerSystem.ShotHits - m_ShotHits0, k = GunServerSystem.Kills - m_Kills0;
                    if (bKnocked && k > 0) { Hold(false); m_Note = $"shots {s} hits {h} dead {em.GetComponentData<MeleeBody>(B).Dead} after {t} ticks"; if (h > s || h < 4) { Close(false, m_Note); break; } Step(tick); }
                    else if (t > 300)
                    {
                        Hold(false);
                        var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                        Close(false, $"shots {s} hits {h} kills {k} knocked {bKnocked} A {em.GetComponentData<LocalTransform>(A).Position} B {em.GetComponentData<LocalTransform>(B).Position} yaw {gA.AimYaw:0} pitch {gA.AimPitch:0} act {ca.Act} cr {ca.Crouched} want {m_Want[m_NidA].AimYaw:0}");
                    }
                }
                break;
            case "launcher_blast":     // one grenade at B's feet from 12 m: it explodes and the blast hits B
                if (m_Step == 0) { if (!bKnocked || t > 900) { Place(12f); AimAt(GunSlot.Launcher, 1, -1.0f); Step(tick); } }
                else if (m_Step == 1 && t > 60) { Press(1); Step(tick); }
                else if (m_Step == 2)
                {
                    int bo = GunServerSystem.Explosions - m_Boom0, bh = GunServerSystem.BlastHits - m_Blast0;
                    if (bo > 0 && t > 20) Close(bh > 0 && gA.BoomSeq > 0, $"explosions {bo} blastHits {bh} boomSeq {gA.BoomSeq}");
                    else if (t > 300) Close(false, $"no explosion (shots {GunServerSystem.Shots - m_Shots0})");
                }
                break;
            case "cash":               // a cash pickup 2.5 m ahead of A; A walks over it: the money is A's, the pickup is gone
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    m_Cash0 = em.GetComponentData<Cash>(A).Value; m_Taken0 = GameLoopRules.CashTaken;
                    m_Pick = GameLoopServerSystem.Spawn(em, SystemAPI.GetSingleton<GamePrefabs>().CashPickup, m_Base + m_Fwd * 2.5f + new float3(0, 0.6f, 0), 75);
                    Step(tick);
                }
                else if (m_Step == 1 && t > 20) { Move(m_NidA, m_Fwd.xz); Step(tick); }
                else if (m_Step == 2)
                {
                    int got = em.GetComponentData<Cash>(A).Value - m_Cash0;
                    if (got != 0 || t > 240) { Move(m_NidA, 0); Step(tick); }   // the pickup goes at the end of the frame (command buffer): check a few ticks later
                }
                else if (m_Step == 3 && t > 5)
                {
                    int got = em.GetComponentData<Cash>(A).Value - m_Cash0;
                    bool gone = !em.Exists(m_Pick) || !em.HasComponent<CashPickup>(m_Pick);   // a despawned ghost keeps its cleanup part until the clients ack
                    Close(got == 75 && gone && GameLoopRules.CashTaken == m_Taken0 + 1, $"cash +{got}, pickup gone {gone}");
                }
                break;
            case "mission":            // A walks into the mission marker (started), gets into its car (step 1), the car is put at the
            {                          // garage (step 2), no stars (step 3): passed, the reward paid; A gets out
                var ms = em.GetComponentData<MissionState>(A);
                var mis = GameLoopData.Get.missions.Length > 0 ? GameLoopData.Get.missions[0] : null;
                if (mis == null) { Close(false, "no mission in gameloop.json"); break; }
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    m_Cash0 = em.GetComponentData<Cash>(A).Value;
                    Teleport(A, mis.start.P, m_Fwd);
                    Step(tick);
                }
                else if (m_Step == 1 && t > 30)
                {
                    if (ms.Id != 1) { Close(false, $"not started (id {ms.Id}) at {em.GetComponentData<LocalTransform>(A).Position}"); break; }
                    float3 pa = m_Base; float bd = 1e9f; m_Car = Entity.Null;
                    foreach (var (cx, vc, ce) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<ViceCar>>().WithEntityAccess())
                        if (vc.ValueRO.Driver == Entity.Null && math.distance(cx.ValueRO.Position, pa) < bd) { bd = math.distance(cx.ValueRO.Position, pa); m_Car = ce; }
                    if (m_Car == Entity.Null) { Close(false, "no free car"); break; }
                    ParkCar();
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    Teleport(A, c.Position + new float3(-3f, 0.2f - Lanes.CarRide, -1f), new float3(0, 0, 1));
                    Step(tick);
                }
                else if (m_Step == 2 && t > 45) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 3 && t > 175)
                {
                    if (ms.Step != 1) { Close(false, $"step {ms.Step} after entering (seated {em.GetComponentData<ThirdPersonCharacterControl>(A).Seated}, driver {em.GetComponentData<ViceCar>(m_Car).Driver == A})"); break; }
                    var at = mis.steps[1].at.P;
                    em.SetComponentData(m_Car, LocalTransform.FromPositionRotation(new float3(at.x, 0.16f + Lanes.CarRide, at.z), quaternion.identity));
                    em.SetComponentData(m_Car, new Unity.Physics.PhysicsVelocity());
                    Step(tick);
                }
                else if (m_Step == 4 && (ms.Result == 1 || t > 60))
                {
                    int got = em.GetComponentData<Cash>(A).Value - m_Cash0;
                    m_Note = $"result {ms.Result} passed 0x{ms.Passed:x} cash +{got} step {ms.Step} id {ms.Id}";
                    ParkCar();
                    var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w;
                    Close(ms.Result == 1 && ms.Id == 0 && (ms.Passed & 1) != 0 && got == mis.reward, m_Note);
                }
                break;
            }
            case "sound_cues":         // A on foot beside its car fires 3 pistol shots (off to the side), presses use and drives 5 s:
            {                          // A's client voices 3 gunshot cues and an engine loop for A's car (SoundSystem counters, muted too)
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);   // note = one "S<n> <step>: <measured> [ok|FAIL]" per play step
                var snd = ClientSound(m_NidA);
                if (snd == null) { Close(false, "no SoundSystem in A's client world"); break; }
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    float3 pa = em.GetComponentData<LocalTransform>(A).Position; float bd = 1e9f; m_Car = Entity.Null;
                    foreach (var (cx, vc, ce) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<ViceCar>>().WithEntityAccess())
                        if (vc.ValueRO.Driver == Entity.Null && math.distance(cx.ValueRO.Position, pa) < bd) { bd = math.distance(cx.ValueRO.Position, pa); m_Car = ce; }
                    if (m_Car == Entity.Null) { Close(false, "S1 start: no free car [FAIL]"); break; }
                    ParkCar();                                             // x 6, z 40 facing +z: a clear stretch ahead
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    Teleport(A, c.Position + new float3(-3f, 0.2f - Lanes.CarRide, -1f), new float3(0, 0, 1));
                    Teleport(B, c.Position + new float3(8f, 0.2f - Lanes.CarRide, -10f), new float3(0, 0, 1));   // out of the line of fire
                    m_Note = ""; Step(tick);
                }
                else if (m_Step == 1 && t > 45)
                {
                    float gap = math.distance(em.GetComponentData<LocalTransform>(A).Position.xz, em.GetComponentData<LocalTransform>(m_Car).Position.xz);
                    bool foot = ca.Seated == 0 && em.GetComponentData<ViceCar>(m_Car).Driver == Entity.Null;
                    SoundStep(ref m_Ok, true, $"S1 start (CharLab): A on foot {foot}, {gap:0.0} m beside its car, client sound on", foot && gap < 6f);
                    var w = m_Want[m_NidA]; w.Weapon = GunSlot.Pistol; w.Aim = 0; w.Fire = 0; w.AimYaw = -90f; w.AimPitch = 0; m_Want[m_NidA] = w;   // west, away from car and B
                    m_Seen = snd.Gunshots; m_Pistol0 = snd.Pool.Played[(int)SoundCue.Pistol]; m_Silent0 = snd.Pool.Silent; m_Shots0 = GunServerSystem.Shots; Step(tick);
                }
                else if (m_Step >= 2 && m_Step <= 4 && t > (m_Step == 2 ? 40u : 20u)) { Press(1); Step(tick); }   // semi pistol: 12-tick interval
                else if (m_Step == 5 && t > 40)
                {
                    int cues = snd.Gunshots - m_Seen, s = GunServerSystem.Shots - m_Shots0, pc = snd.Pool.Played[(int)SoundCue.Pistol] - m_Pistol0, sil = snd.Pool.Silent - m_Silent0;
                    SoundStep(ref m_Ok, false, $"S2 fire: 3 pistol presses, server shots {s}", s == 3);
                    SoundStep(ref m_Ok, false, $"S3 A's client: gunshot cues {cues} (pistol {pc}, silent {sil})", cues == 3 && pc == 3 && sil == 0);
                    var w = m_Want[m_NidA]; w.Weapon = GunSlot.Fists; w.Interacts++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 6 && t > 175)
                {
                    bool seated = ca.Seated != 0 && em.GetComponentData<ViceCar>(m_Car).Driver == A;
                    SoundStep(ref m_Ok, false, $"S4 press F: seated {ca.Seated != 0}, car driver is A {em.GetComponentData<ViceCar>(m_Car).Driver == A}", seated);
                    if (!seated) { Close(false, m_Note); break; }
                    m_P0 = em.GetComponentData<LocalTransform>(m_Car).Position; m_T0 = SystemAPI.Time.ElapsedTime;
                    var w = m_Want[m_NidA]; w.Throttle = 1; w.Steer = 0; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 7 && t > 300)                           // 5 s of driving
                {
                    int gid = em.HasComponent<GhostInstance>(m_Car) ? em.GetComponentData<GhostInstance>(m_Car).ghostId : -1;
                    float pitch = -1f; int loops = gid >= 0 ? snd.EngineVoicesOnGhost(gid, out pitch) : 0;
                    float moved = math.distance(em.GetComponentData<LocalTransform>(m_Car).Position.xz, m_P0.xz);
                    double secs = SystemAPI.Time.ElapsedTime - m_T0;
                    SoundStep(ref m_Ok, false, $"S5 drive: {secs:0.00} s ({t} ticks) full throttle, moved {moved:0.0} m", moved > 3f && secs >= 4.9);
                    SoundStep(ref m_Ok, false, $"S6 A's client: engine loops playing for A's car (ghost {gid}) {loops}, pitch {pitch:0.00}, engines playing {snd.EnginesPlaying}", loops == 1 && pitch > 1f);
                    var w = m_Want[m_NidA]; w.Throttle = -1; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 8 && (math.length(em.GetComponentData<Unity.Physics.PhysicsVelocity>(m_Car).Linear) < 1f || t > 240))
                {
                    var w = m_Want[m_NidA]; w.Throttle = 0; w.Interacts++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 9 && t > 135 && (Ladder3.PlayerCompared > 150 || t > 1500))   // hold until the run has its >100 player compares (a single-beat plan is short)
                { ParkCar(); Close(m_Ok, m_Note + $" | out {ca.Seated == 0}"); }
                break;
            }
            case "car_radio":          // A on foot beside its car presses F, the radio key once, F again: A's client radio plays station 1
            {                          // within 1 s of sitting down (HUD names it), station 2 after the key, 0 sources 1 s after getting out;
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);   // B's client plays no radio. note = "R<n> <step>: <measured> [ok|FAIL]"
                var ra = ClientRadio(m_NidA); var rb = ClientRadio(m_NidB);
                if (ra == null || rb == null) { Close(false, $"no CarRadioSystem in A's ({ra != null}) or B's ({rb != null}) client world"); break; }
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    float3 pa = em.GetComponentData<LocalTransform>(A).Position; float bd = 1e9f; m_Car = Entity.Null;
                    foreach (var (cx, vc, ce) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<ViceCar>>().WithAll<CarRadioState>().WithEntityAccess())   // a car (bikes and boats have no radio)
                        if (vc.ValueRO.Driver == Entity.Null && vc.ValueRO.Passenger == Entity.Null && math.distance(cx.ValueRO.Position, pa) < bd) { bd = math.distance(cx.ValueRO.Position, pa); m_Car = ce; }
                    if (m_Car == Entity.Null) { Close(false, "R1 start: no free car [FAIL]"); break; }
                    ParkCar();
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    Teleport(A, c.Position + new float3(-3f, 0.2f - Lanes.CarRide, -1f), new float3(0, 0, 1));
                    Teleport(B, c.Position + new float3(8f, 0.2f - Lanes.CarRide, -10f), new float3(0, 0, 1));
                    m_Note = ""; m_RadioB = 0; Step(tick);
                }
                else if (m_Step == 1 && t > 45)
                {
                    float gap = math.distance(em.GetComponentData<LocalTransform>(A).Position.xz, em.GetComponentData<LocalTransform>(m_Car).Position.xz);
                    bool foot = ca.Seated == 0 && em.GetComponentData<ViceCar>(m_Car).Driver == Entity.Null;
                    RadioStep(ref m_Ok, true, $"R1 start (CharLab): A on foot {foot}, {gap:0.0} m beside its car, A's radio sources playing {ra.SourcesPlaying}, stations {ra.StationCount}", foot && gap < 6f && ra.SourcesPlaying == 0 && ra.StationCount == 3);
                    m_Presses = ra.Presses;
                    var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick);   // F: get in
                }
                else if (m_Step == 2)
                {
                    m_RadioB = math.max(m_RadioB, rb.SourcesPlaying);
                    if (ca.Seated != 0 && em.GetComponentData<ViceCar>(m_Car).Driver == A) { m_T0 = now; m_Seat0 = ca.SeatSide; Step(tick); }
                    else if (t > 240) { RadioStep(ref m_Ok, false, "R2 press F: A never sat in the car", false); Close(false, m_Note); }
                }
                else if (m_Step == 3)              // A sits (server); poll A's client radio each frame for up to 1 s
                {
                    m_RadioB = math.max(m_RadioB, rb.SourcesPlaying);
                    double dt = now - m_T0;
                    string hud = CarRadio.HudLine(ra.World), name1 = CarRadio.Table != null && CarRadio.Table.Stations.Length > 0 ? CarRadio.Table.Stations[0].Name : null;
                    bool on = ra.Station == 0 && ra.Playing && ra.InPlaylist(0, ra.Clip) && hud != null && hud == name1;
                    if (on || dt > 1.0)
                    {
                        RadioStep(ref m_Ok, false, $"R2 sit: station {ra.Station + 1} '{hud}' playing {ra.Playing} clip {(ra.Clip != null ? ra.Clip.name : "-")} at {(ra.Source != null ? ra.Source.time : -1f):0.0} s, {dt:0.00} s after sitting down", on && dt <= 1.0);
                        Step(tick);
                    }
                }
                else if (m_Step == 4 && t > 30) { ra.PressRadioKey(); Step(tick); }   // the radio key once (what N / pad LB queue)
                else if (m_Step == 5 && t > 20 && (ra.Station == 1 || t > 180))   // the press goes to the server and back
                {
                    m_RadioB = math.max(m_RadioB, rb.SourcesPlaying);
                    string hud = CarRadio.HudLine(ra.World), name2 = CarRadio.Table.Stations[1].Name;
                    bool seat = ca.Seated != 0 && ca.SeatSide == m_Seat0 && em.GetComponentData<ViceCar>(m_Car).Driver == A;
                    RadioStep(ref m_Ok, false, $"R3 radio key: presses {ra.Presses - m_Presses}, server car station {em.GetComponentData<CarRadioState>(m_Car).Index + 1} changes {CarRadioServerSystem.Changes} after {t} ticks, station {ra.Station + 1} '{hud}' playing {ra.Playing} clip {(ra.Clip != null ? ra.Clip.name : "-")}, seat kept {seat}",
                        ra.Presses - m_Presses == 1 && ra.Station == 1 && ra.Playing && ra.InPlaylist(1, ra.Clip) && hud == name2 && seat);
                    // B gets in as the passenger: the car's station, the same song at the same spot (the radio belongs to the car)
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    float3 f = math.rotate(c.Rotation, new float3(0, 0, 1)); f.y = 0; f = math.normalizesafe(f);
                    Teleport(B, c.Position + math.rotate(quaternion.LookRotationSafe(f, math.up()), new float3(2.6f, 0, -0.5f)) + new float3(0, 0.2f - Lanes.CarRide, 0), f);
                    m_SeenB = false; Step(tick);
                }
                else if (m_Step == 6 && t > 45 && !m_SeenB) { var wb = m_Want[m_NidB]; wb.Passengers++; m_Want[m_NidB] = wb; m_SeenB = true; m_StepTick = tick; }
                else if (m_Step == 6 && m_SeenB && t > 20 && ((rb.Seated && rb.Playing && rb.Station == ra.Station) || t > 400))
                {
                    float dt = ra.Source != null && rb.Source != null ? math.abs(ra.Source.time - rb.Source.time) : 99f;
                    bool same = rb.Seated && rb.Station == ra.Station && rb.Playing && rb.Clip == ra.Clip && dt < 0.5f;
                    RadioStep(ref m_Ok, false, $"R3b B in the same car: seated {rb.Seated}, B station {rb.Station + 1} A station {ra.Station + 1}, B clip {(rb.Clip != null ? rb.Clip.name : "-")} A clip {(ra.Clip != null ? ra.Clip.name : "-")}, {dt:0.00} s apart", same);
                    m_SeenB = false; Step(tick);
                }
                else if (m_Step == 7 && !m_SeenB && t > 60) { var wb = m_Want[m_NidB]; wb.Interacts++; m_Want[m_NidB] = wb; m_SeenB = true; m_StepTick = tick; }   // B gets out, past the exit grace
                else if (m_Step == 7 && m_SeenB && ((!rb.Seated && em.GetComponentData<ThirdPersonCharacterControl>(B).Act == 0 && t > 30) || t > 300))
                {
                    m_RadioB = 0;   // R5 from here: B on foot again plays nothing
                    var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick);   // F: A gets out
                }
                else if (m_Step == 8)
                {
                    m_RadioB = math.max(m_RadioB, rb.SourcesPlaying);
                    if (ca.Seated == 0) { m_T0 = now; Step(tick); }
                    else if (t > 240) { RadioStep(ref m_Ok, false, "R4 press F: A never got out", false); Close(false, m_Note); }
                }
                else if (m_Step == 9 && now - m_T0 >= 1.0)
                {
                    m_RadioB = math.max(m_RadioB, rb.SourcesPlaying);
                    RadioStep(ref m_Ok, false, $"R4 out: {now - m_T0:0.00} s after leaving, A's radio sources playing {ra.SourcesPlaying}, HUD '{CarRadio.HudLine(ra.World) ?? "none"}'", ra.SourcesPlaying == 0 && CarRadio.HudLine(ra.World) == null);
                    RadioStep(ref m_Ok, false, $"R5 B's client: radio sources playing at most {m_RadioB}, seated {rb.Seated}", m_RadioB == 0 && !rb.Seated);
                    ParkCar(); Close(m_Ok, m_Note);
                }
                break;
            }
            case "hidden_package":     // A 3 m from a gameloop.json package spot in the lab walks over it: A's cash +25 (the server rule)
            {                          // and A's own client HUD line (GameLoopHud.PackageLine, what ViceUI shows) reads "Package 1/20"
                var pd = GameLoopData.Get;
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    var pk = em.GetComponentData<PackageState>(A);
                    m_PkgId = -1;
                    for (int i = 0; i < pd.packages.Length && i < 32; i++)
                        if ((pk.Found & (1 << i)) == 0 && CityLayout.InLab(pd.packages[i].P)) { m_PkgId = i; break; }
                    if (m_PkgId < 0) { Close(false, $"no uncollected package spot in the lab ({pd.packages.Length} spots)"); break; }
                    m_Cash0 = em.GetComponentData<Cash>(A).Value; m_Taken0 = PackageRules.Taken; m_Pkg0 = PackageRules.Count(pk);
                    var spot = pd.packages[m_PkgId].P;
                    Teleport(A, spot - new float3(0, 0, 3f), new float3(0, 0, 1));   // the spots sit on the sidewalks along z
                    Step(tick);
                }
                else if (m_Step == 1 && t > 240) { Move(m_NidA, new float2(0, 1)); Step(tick); }   // settle after the teleport (the run's
                else if (m_Step == 2)                                                              // gate wants >100 player compares)
                {
                    if (PackageRules.Count(em.GetComponentData<PackageState>(A)) != m_Pkg0 || t > 240) { Move(m_NidA, 0); Step(tick); }
                }
                else if (m_Step == 3)
                {
                    int got = em.GetComponentData<Cash>(A).Value - m_Cash0;
                    string want = GameLoopHud.PackageLine(m_Pkg0 + 1, pd.packages.Length), hud = null;
                    foreach (var w in World.All)
                    {
                        if (!w.IsCreated || !w.IsClient()) continue;
                        using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<GhostOwner>(), ComponentType.ReadOnly<PackageState>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
                        using var o = q.ToComponentDataArray<GhostOwner>(Allocator.Temp);
                        if (o.Length > 0 && o[0].NetworkId == m_NidA) { hud = GameLoopHud.PackageLine(w); break; }
                    }
                    if ((hud == want && t > 180 && Ladder3.PlayerCompared > 150) || t > 1500)   // hold until the run has its >100 player compares (a loaded box runs few frames)
                    {
                        var at = em.GetComponentData<LocalTransform>(A).Position;
                        Close(m_Pkg0 == 0 && got == 25 && hud == "Package 1/20" && PackageRules.Taken == m_Taken0 + 1,
                            $"package {m_PkgId} cash +{got}, A's HUD [{hud}] (want [{want}]), taken {PackageRules.Taken - m_Taken0}, A at {at}");
                    }
                }
                break;
            }
            case "ammo_pickup":        // #16: A holds the rifle with reserve 0, a rifle pickup 2.5 m ahead; A walks over it: the server's
            {                          // rifle reserve 0 -> 60, pickups near A 1 -> 0, and A's own client gun line (ViceUI) shows the 60
                const float near = 4f;
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Rifle, 0, 0);
                    var g0 = em.GetComponentData<Gun>(A); g0.SetReserve(GunSlot.Rifle, 0); em.SetComponentData(A, g0);
                    m_Taken0 = AmmoRules.Taken;
                    m_Pick = AmmoRules.Spawn(em, SystemAPI.GetSingleton<GamePrefabs>().WeaponPickup, m_Base + m_Fwd * 2.5f + new float3(0, 0.6f, 0), GunSlot.Rifle, true, 60);
                    Step(tick);
                }
                else if (m_Step == 1 && t > 30)
                {
                    m_Res0 = gA.Reserve(GunSlot.Rifle); m_Near0 = AmmoRules.CountNear(em, em.GetComponentData<LocalTransform>(A).Position, near);
                    Move(m_NidA, m_Fwd.xz); Step(tick);
                }
                else if (m_Step == 2)
                {
                    if (gA.Reserve(GunSlot.Rifle) != m_Res0 || t > 240) { Move(m_NidA, 0); Step(tick); }
                }
                else if (m_Step == 3)
                {
                    string line = null;
                    foreach (var w in World.All)
                    {
                        if (!w.IsCreated || !w.IsClient()) continue;
                        using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<GhostOwner>(), ComponentType.ReadOnly<Gun>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
                        using var o = q.ToComponentDataArray<GhostOwner>(Allocator.Temp);
                        using var gs = q.ToComponentDataArray<Gun>(Allocator.Temp);
                        if (o.Length > 0 && o[0].NetworkId == m_NidA) { line = AmmoRules.GunLine(GunSlot.Rifle, gs[0]); break; }
                    }
                    bool shows = line != null && line.EndsWith("  60");
                    if ((shows && t > 30 && Ladder3.PlayerCompared > 150) || t > 1500)   // the run gate wants >100 player compares
                    {
                        var at = em.GetComponentData<LocalTransform>(A).Position;
                        int res = gA.Reserve(GunSlot.Rifle), nearNow = AmmoRules.CountNear(em, at, near);
                        bool ok = m_Res0 == 0 && res == 60 && m_Near0 == 1 && nearNow == 0 && AmmoRules.Taken == m_Taken0 + 1 && gA.Slot == GunSlot.Rifle && shows;
                        var g1 = gA; g1.SetReserve(GunSlot.Rifle, AmmoRules.TestReserve); em.SetComponentData(A, g1);   // the test loadout back
                        Close(ok, $"rifle reserve {m_Res0} -> {res}, pickups near A {m_Near0} -> {nearNow}, taken {AmmoRules.Taken - m_Taken0}, A's gun line [{line}], A at {at}");
                    }
                }
                break;
            }
            case "pay_spray":          // #23: A drives a damaged car (health 20 %) with 2 stars and $500, no cops, into the lab's spray
            {                          // marker and stops 2 s: stars 0, cash 400, car health 100 % (SpraySystem, the server rule)
                var pd = GameLoopData.Get;
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    m_SprayAt = float3.zero; float sd = 1e9f;
                    foreach (var sp in pd.sprays) if (CityLayout.InLab(sp.P) && math.distance(sp.P.xz, m_Base.xz) < sd) { sd = math.distance(sp.P.xz, m_Base.xz); m_SprayAt = sp.P; }
                    if (sd > 1e8f) { Close(false, $"no spray marker in the lab ({pd.sprays.Length} markers)"); break; }
                    float bd = 1e9f; m_Car = Entity.Null;
                    foreach (var (cx, vc, ce) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<ViceCar>>().WithEntityAccess())
                    {
                        if (vc.ValueRO.Driver != Entity.Null || vc.ValueRO.Passenger != Entity.Null || CarWreck.Seats(em, ce) != 2 || em.HasComponent<AutoPilot>(ce)) continue;
                        float d = math.distance(cx.ValueRO.Position, m_Base);
                        if (d < bd) { bd = d; m_Car = ce; }
                    }
                    if (m_Car == Entity.Null) { Close(false, "no free car"); break; }
                    var start = new float3(m_SprayAt.x, 0.16f + Lanes.CarRide, m_SprayAt.z - 12f);   // 12 m short of the marker, facing it (+z)
                    em.SetComponentData(m_Car, LocalTransform.FromPositionRotation(start, quaternion.identity));
                    em.SetComponentData(m_Car, new Unity.Physics.PhysicsVelocity());
                    var ch = CarHealth.New; ch.Health = CarWreck.Row.health * 0.2f; ch.State = CarFire.Smoking; em.SetComponentData(m_Car, ch);
                    em.SetComponentData(A, new Cash { Value = 500 });
                    em.SetComponentData(A, new Wanted { Stars = 2 });   // the charnet run has no Life layer: no cops, the stars set directly
                    m_SpraySeq0 = em.GetComponentData<SprayState>(A).Seq; m_Sprays0 = SprayRules.Sprays;
                    Teleport(A, start + new float3(-3f, 0.2f - Lanes.CarRide, -1f), new float3(0, 0, 1));
                    Step(tick);
                }
                else if (m_Step == 1 && t > 45) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t > 175)
                {
                    if (em.GetComponentData<ViceCar>(m_Car).Driver != A) { Close(false, $"A never got in (seated {em.GetComponentData<ThirdPersonCharacterControl>(A).Seated})"); break; }
                    m_Note = $"in: stars {em.GetComponentData<Wanted>(A).Stars} cash {em.GetComponentData<Cash>(A).Value} health {em.GetComponentData<CarHealth>(m_Car).Health:0}";
                    var w = m_Want[m_NidA]; w.Throttle = 0.4f; w.Steer = 0; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step >= 3)
                {
                    var cp = em.GetComponentData<LocalTransform>(m_Car).Position;
                    float v = math.length(em.GetComponentData<Unity.Physics.PhysicsVelocity>(m_Car).Linear), dz = cp.z - m_SprayAt.z;
                    if (m_Step == 3 && (dz > -3f || t > 600)) { m_Note += $"; brake at {dz:0.0} m, {v:0.0} m/s"; var w = m_Want[m_NidA]; w.Throttle = -1; m_Want[m_NidA] = w; Step(tick); }
                    else if (m_Step == 4 && (v < 0.3f || t > 240)) { m_Note += $"; stopped {math.distance(cp.xz, m_SprayAt.xz):0.0} m from the marker"; var w = m_Want[m_NidA]; w.Throttle = 0; m_Want[m_NidA] = w; Step(tick); }
                    else if (m_Step == 5)
                    {
                        var sp = em.GetComponentData<SprayState>(A);
                        if ((sp.Seq != m_SpraySeq0 && t > 30 && Ladder3.PlayerCompared > 150) || t > 1500)
                        {
                            int stars = em.GetComponentData<Wanted>(A).Stars, cash = em.GetComponentData<Cash>(A).Value;
                            float hp = em.GetComponentData<CarHealth>(m_Car).Health / CarWreck.Row.health * 100f;
                            bool ok = sp.Result == SprayResult.Done && stars == 0 && cash == 400 && math.abs(hp - 100f) < 0.01f && SprayRules.Sprays == m_Sprays0 + 1;
                            m_Note += $"; spray result {sp.Result} after {t} ticks: stars {stars}, cash {cash}, car health {hp:0} %, sprays {SprayRules.Sprays - m_Sprays0}";
                            em.SetComponentData(A, new Wanted()); em.SetComponentData(A, new Cash());
                            var w = m_Want[m_NidA]; w.Throttle = 0; w.Interacts++; m_Want[m_NidA] = w;   // A gets out
                            m_SprayOk = ok; Step(tick);
                        }
                    }
                    else if (m_Step == 6 && ((em.GetComponentData<ThirdPersonCharacterControl>(A).Seated == 0 && em.GetComponentData<ThirdPersonCharacterControl>(A).Act == 0 && t > 10) || t > 600))
                    {   // the next beat's Place cannot move a seated A or one in its CarOut act (it rides the car / the act moves it): close once A stands free
                        var ca6 = em.GetComponentData<ThirdPersonCharacterControl>(A);
                        bool outOk = ca6.Seated == 0 && ca6.Act == 0 && em.GetComponentData<ViceCar>(m_Car).Driver != A;
                        Close(m_SprayOk && outOk, m_Note + (outOk ? "; A got out" : "; A still in the car"));
                    }
                }
                break;
            }
            case "gun_shop":           // #22: A with 1000 cash and rifle reserve 0, a shop marker 1.5 m to A's side; A's client UI presses F,
            {                          // Down to rifle ammo and Enter on a virtual keyboard (ShopPokeRpc -> ViceUI.ShopPokeKeys -> ShopKeys ->
                var sd = GameLoopData.Get; // one ShopBuyRpc), then Esc: the server's cash 900 and rifle reserve 60, A's client ghost shows both + "Bought"
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Rifle, 0, 0);
                    m_ShopItem = System.Array.FindIndex(sd.shopItems, it => it.kind == "ammo" && it.slot == GunSlot.Rifle);
                    if (m_ShopItem < 0) { Close(false, "no rifle ammo in gameloop.json shopItems"); break; }
                    em.SetComponentData(A, new Cash { Value = 1000 });
                    var g0 = em.GetComponentData<Gun>(A); g0.SetReserve(GunSlot.Rifle, 0); em.SetComponentData(A, g0);
                    m_Sold0 = ShopRules.Sold; m_Opens0 = ViceUI.ShopOpens; m_Buys0 = ViceUI.ShopBuys; ViceUI.ShopPokeResult = "";
                    var side = new float3(m_Fwd.z, 0, -m_Fwd.x);
                    m_Shop = ShopRules.Spawn(em, SystemAPI.GetSingleton<GamePrefabs>().Shop, m_Base + side * 1.5f, -1);
                    Step(tick);
                }
                else if (m_Step == 1 && t > 60)   // the marker has reached A's client
                {
                    Entity connA = Entity.Null;
                    foreach (var (nid, conn) in SystemAPI.Query<RefRO<NetworkId>>().WithAll<NetworkStreamInGame>().WithEntityAccess())
                        if (nid.ValueRO.Value == m_NidA) connA = conn;
                    if (connA == Entity.Null) { Close(false, "no connection for A"); break; }
                    var r = em.CreateEntity();   // outside the query loop: a structural change
                    em.AddComponentData(r, new ShopPokeRpc { Item = m_ShopItem });
                    em.AddComponentData(r, new SendRpcCommandRequest { TargetConnection = connA });
                    Step(tick);
                }
                else if (m_Step == 2)
                {
                    if ((ShopRules.Sold != m_Sold0 && ViceUI.ShopPokeResult != "") || t > 600) Step(tick);   // bought and the list closed
                }
                else if (m_Step == 3)
                {
                    int cCash = -1, cRes = -1; string msg = null; int sent = -1;
                    foreach (var w in World.All)
                    {
                        if (!w.IsCreated || !w.IsClient()) continue;
                        using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<GhostOwner>(), ComponentType.ReadOnly<Gun>(), ComponentType.ReadOnly<Cash>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
                        using var o = q.ToComponentDataArray<GhostOwner>(Allocator.Temp);
                        if (o.Length == 0 || o[0].NetworkId != m_NidA) continue;
                        using var gs = q.ToComponentDataArray<Gun>(Allocator.Temp);
                        using var cs = q.ToComponentDataArray<Cash>(Allocator.Temp);
                        cCash = cs[0].Value; cRes = gs[0].Reserve(GunSlot.Rifle);
                        var sys = w.GetExistingSystemManaged<ShopClientSystem>();
                        if (sys != null) { msg = sys.Message; sent = sys.Sent; }
                        break;
                    }
                    bool client = cCash == 900 && cRes == 60 && msg == "Bought Rifle ammo";
                    if ((client && t > 30 && Ladder3.PlayerCompared > 150) || t > 1500)   // the run gate wants >100 player compares
                    {
                        int cash = em.GetComponentData<Cash>(A).Value, res = em.GetComponentData<Gun>(A).Reserve(GunSlot.Rifle);
                        int opens = ViceUI.ShopOpens - m_Opens0, buys = ViceUI.ShopBuys - m_Buys0;
                        bool keys = ViceUI.ShopPokeResult == "ok" && opens == 1 && buys == 1 && !ViceUI.ShopOpen;   // through the list's own keys
                        bool ok = cash == 900 && res == 60 && ShopRules.Sold == m_Sold0 + 1 && client && sent == 1 && keys;
                        var g1 = em.GetComponentData<Gun>(A); g1.SetReserve(GunSlot.Rifle, AmmoRules.TestReserve); em.SetComponentData(A, g1);   // the test loadout back
                        if (em.Exists(m_Shop)) em.DestroyEntity(m_Shop);
                        Close(ok, $"server cash 1000 -> {cash}, rifle reserve 0 -> {res}, sold {ShopRules.Sold - m_Sold0}; A's client cash {cCash} reserve {cRes} reply [{msg}] requests sent {sent}; keys [{ViceUI.ShopPokeTrace.Trim()}] -> {ViceUI.ShopPokeResult}, list opened {opens} bought {buys}");
                    }
                }
                break;
            }
            case "views":              // each view replicates to the server's Gun
                if (m_Step == 0) { Place(6f); SetView(ViewMode.First); Step(tick); }
                else if (m_Step == 1 && t > 30) { if (gA.View != ViewMode.First) { Close(false, "first not seen"); break; } SetView(ViewMode.Top); Step(tick); }
                else if (m_Step == 2 && t > 30) { bool ok = gA.View == ViewMode.Top; SetView(ViewMode.Third); Close(ok, ok ? "third/first/top" : "top not seen"); }
                break;
            case "push":               // A faces the lab crate's west side and presses F: grabs it; pushes it east ~1.8 m, pulls it back
            {                          // ~0.7 m, F lets go; the crate (a server ghost) follows A's hands
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                Entity crate = Entity.Null;
                foreach (var (_, e) in SystemAPI.Query<RefRO<PushCrate>>().WithEntityAccess()) crate = e;
                if (crate == Entity.Null) { Close(false, "no crate"); break; }
                float3 cp = em.GetComponentData<LocalTransform>(crate).Position;
                if (m_Step == 0)
                {
                    if (em.GetComponentData<MeleeBody>(A).Dead != 0) break;
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    em.SetComponentData(crate, LocalTransform.FromPosition(LabPropsSystem.CrateAt));
                    Teleport(A, LabPropsSystem.CrateAt + new float3(-1.4f, 0.6f - LabPropsSystem.CrateAt.y, 0), new float3(1, 0, 0));
                    var w = m_Want[m_NidA]; w.AimYaw = 90f; m_Want[m_NidA] = w;
                    m_Trace = ""; Step(tick);
                }
                else if (m_Step == 1 && t > 40) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && (ca.Push != 0 && t > 30 || t > 200))
                {
                    m_P0 = cp; m_Note = $"grab: push {ca.Push} gap {math.distance(pa.xz, cp.xz):0.00}";
                    if (ca.Push == 0) { Close(false, m_Note); break; }
                    Move(m_NidA, new float2(1, 0)); Step(tick);
                }
                else if (m_Step == 3 && t > 120) { m_Note += $"; pushed {cp.x - m_P0.x:0.00} m"; m_P0.y = cp.x; Move(m_NidA, new float2(-1, 0)); Step(tick); }
                else if (m_Step == 4 && t > 90)
                {   // the stick reaches the server ~20 ticks later (40 ms each way + the command buffer)
                    Move(m_NidA, 0);
                    float pushed = m_P0.y - m_P0.x, pulled = m_P0.y - cp.x;
                    m_Note += $"; pulled {pulled:0.00} m gap {math.distance(pa.xz, cp.xz):0.00}";
                    m_Ok = pushed > 1.2f && pushed < 2.3f && pulled > 0.6f && pulled < 1.3f && math.abs(math.distance(pa.xz, cp.xz) - CharAct.PushHold) < 0.2f;
                    var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 5 && t > 40) Close(m_Ok && ca.Push == 0, m_Note + $"; let go push {ca.Push}");
                break;
            }
            case "car_passenger":      // A presses G at the parked car: right-door entry, seated as the passenger; B gets in to drive
            {                          // (both seated); A's G cannot shuffle while B drives; B gets out; G again: A slides over and drives; F: out
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                var cb = em.GetComponentData<ThirdPersonCharacterControl>(B);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                ViceCar vc = m_Car != Entity.Null && em.Exists(m_Car) ? em.GetComponentData<ViceCar>(m_Car) : default;
                if (m_Step == 0)
                {
                    if (em.GetComponentData<MeleeBody>(A).Dead != 0 || em.GetComponentData<MeleeBody>(B).Dead != 0) break;
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    if (m_Car == Entity.Null || !em.Exists(m_Car)) { Close(false, "no car"); break; }
                    if (ca.Seated != 0) { var w0 = m_Want[m_NidA]; w0.Interacts++; m_Want[m_NidA] = w0; break; }   // still in from the last beat
                    if (vc.Driver != Entity.Null) break;
                    ParkCar();
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    float3 f = math.rotate(c.Rotation, new float3(0, 0, 1)); f.y = 0; f = math.normalizesafe(f);
                    var flat = quaternion.LookRotationSafe(f, math.up());
                    Teleport(A, c.Position + math.rotate(flat, new float3(2.6f, 0, -0.5f)) + new float3(0, 0.2f - Lanes.CarRide, 0), f);
                    Teleport(B, c.Position + math.rotate(flat, new float3(-2.6f, 0, -0.5f)) + new float3(0, 0.2f - Lanes.CarRide, 0), f);
                    m_Seen = 0; Step(tick);
                }
                else if (m_Step == 1 && t > 45) { var w = m_Want[m_NidA]; w.Passengers++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && (ca.Seated != 0 || t > 400))
                {
                    float3 local = math.rotate(math.inverse(em.GetComponentData<LocalTransform>(m_Car).Rotation), em.GetComponentData<LocalTransform>(A).Position - em.GetComponentData<LocalTransform>(m_Car).Position);
                    m_Note = $"in: acts 0x{m_Seen:x} seated {ca.Seated} side {ca.SeatSide} passenger {vc.Passenger == A} seat x {local.x:0.00}";
                    if (ca.Seated == 0 || ca.SeatSide != 1 || vc.Passenger != A || local.x < 0.2f) { Close(false, m_Note); break; }
                    var w = m_Want[m_NidB]; w.Interacts++; m_Want[m_NidB] = w; Step(tick);
                }
                else if (m_Step == 3 && (cb.Seated != 0 || t > 400))
                {
                    m_Note += $"; B drives {vc.Driver == B} seated {cb.Seated} A still {ca.Seated}";
                    if (cb.Seated == 0 || vc.Driver != B || ca.Seated == 0) { Close(false, m_Note); break; }
                    var w = m_Want[m_NidA]; w.Passengers++; m_Want[m_NidA] = w; Step(tick);   // no shuffle: the seat is taken
                }
                else if (m_Step == 4 && t > 60)
                {
                    m_Note += $"; blocked shuffle side {ca.SeatSide} driver B {vc.Driver == B}";
                    if (ca.SeatSide != 1 || vc.Driver != B) { Close(false, m_Note); break; }
                    var w = m_Want[m_NidB]; w.Interacts++; m_Want[m_NidB] = w; Step(tick);
                }
                else if (m_Step == 5 && (cb.Seated == 0 && cb.Act == 0 || t > 300))
                {
                    m_Note += $"; B out {cb.Seated == 0} driver free {vc.Driver == Entity.Null}";
                    if (cb.Seated != 0 || vc.Driver != Entity.Null) { Close(false, m_Note); break; }
                    m_Seen = 0; var w = m_Want[m_NidA]; w.Passengers++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 6 && (ca.SeatSide == 0 && ca.Act == 0 && (m_Seen & (1 << CharAct.Shuffle)) != 0 || t > 200))
                {
                    float3 local = math.rotate(math.inverse(em.GetComponentData<LocalTransform>(m_Car).Rotation), em.GetComponentData<LocalTransform>(A).Position - em.GetComponentData<LocalTransform>(m_Car).Position);
                    m_Note += $"; shuffle acts 0x{m_Seen:x} side {ca.SeatSide} driver A {vc.Driver == A} seat x {local.x:0.00}";
                    if (ca.SeatSide != 0 || vc.Driver != A || local.x > -0.2f) { Close(false, m_Note); break; }
                    Step(tick);
                }
                else if (m_Step == 7 && t > 25) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }   // past the exit grace
                else if (m_Step == 8 && t > 150) Close(ca.Seated == 0 && vc.Driver == Entity.Null && vc.Passenger == Entity.Null, m_Note + $"; out seated {ca.Seated}");
                break;
            }
            case "car_jack_npc":       // the parked car becomes stopped traffic (AutoPilot, no driver body): A's F throws its driver
            {                          // out as a pedestrian at the door (shoved down) and gets in (slice 9 traffic jack)
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (m_Step == 0)
                {
                    if (em.GetComponentData<MeleeBody>(A).Dead != 0) break;
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    if (m_Car == Entity.Null || !em.Exists(m_Car)) { Close(false, "no car"); break; }
                    if (em.GetComponentData<ViceCar>(m_Car).Driver != Entity.Null) { Close(false, "car has a driver"); break; }
                    ParkCar();
                    if (!em.HasComponent<AutoPilot>(m_Car)) em.AddComponentData(m_Car, new AutoPilot { Order = 5 });
                    var c = em.GetComponentData<LocalTransform>(m_Car);
                    float3 f = math.rotate(c.Rotation, new float3(0, 0, 1)); f.y = 0; f = math.normalizesafe(f);
                    var flat = quaternion.LookRotationSafe(f, math.up());
                    Teleport(A, c.Position + math.rotate(flat, new float3(-3f, 0, -1f)) + new float3(0, 0.2f - Lanes.CarRide, 0), f);
                    m_Peds0 = SystemAPI.QueryBuilder().WithAll<PedWalker>().Build().CalculateEntityCount();
                    Step(tick);
                }
                else if (m_Step == 1 && t > 45) { m_Seen = 0; var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && (ca.Seated != 0 || t > 400))
                {
                    int peds = SystemAPI.QueryBuilder().WithAll<PedWalker>().Build().CalculateEntityCount() - m_Peds0;
                    bool seated = ca.Seated != 0 && em.GetComponentData<ViceCar>(m_Car).Driver == A;
                    m_Note = $"acts 0x{m_Seen:x} seated {seated} thrown-out peds {peds} autopilot {em.HasComponent<AutoPilot>(m_Car)}";
                    m_Ok = seated && peds == 1;
                    Step(tick);
                }
                else if (m_Step == 3 && t > 60) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }   // past the exit grace
                else if (m_Step == 4 && t > 150) Close(m_Ok && ca.Seated == 0, m_Note + $"; out seated {ca.Seated}");
                break;
            }
            case "car_model":          // ticket #12: the lab's one traffic row (charnet runs one) stays a row (no range promotion), stopped
            {                          // on a straight lane, A's client draws it; A 3 m beside its door presses F: the row is promoted to a
                                       // physics car by that F (PlayerInteractSystem.TakeRow), A jacks it and drives it 40 m. A's client draws
                                       // one model id for the row and the physics car over the whole beat (0 mismatches), never the CarBox
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                var traffic = World.GetExistingSystemManaged<TrafficSystem>();
                if (m_Step >= 1 && m_Step <= 4 && m_RowIdx >= 0 && m_Car == Entity.Null && traffic?.Promoter != null && !traffic.Promoter.Cars.ContainsKey(m_RowIdx))
                {   // a stopped traffic car: the row holds still until F promotes it (the IDM restarts a stopped row, so the hold
                    var hr = traffic.Sim.Rows[m_RowIdx]; hr.V = 0; hr.A = 0; hr.S = 12f; traffic.Sim.Rows[m_RowIdx] = hr;   // pins S too, and
                    if (em.Exists(m_Row) && em.HasComponent<TrafficRow>(m_Row))                                                  // keys the ghost at rest)
                    {
                        var key = em.GetComponentData<TrafficRow>(m_Row);
                        if (key.Speed != 0 || key.S0 != 12f || key.Lane != hr.Lane)
                        { key.Lane = (ushort)hr.Lane; key.Next = (short)hr.Next; key.S0 = 12f; key.Speed = 0; key.Tick0 = tick; key.Key = tick; em.SetComponentData(m_Row, key); }
                    }
                }
                if (m_Step == 4 && m_Car == Entity.Null)
                {
                    var sc = em.GetComponentData<PlayerSeat>(A).Car;
                    if (sc != Entity.Null && em.Exists(sc)) { m_Car = sc; m_PromoteTick = tick; m_DummyGone = !em.Exists(m_Row) || !em.HasComponent<TrafficRow>(m_Row); m_CarColor = em.GetComponentData<ViceCar>(m_Car).Color; }
                }
                if (m_Step >= 4 && m_CarGhost == 0 && m_Car != Entity.Null && em.Exists(m_Car) && em.HasComponent<GhostInstance>(m_Car))
                {   // the promoted car's ghost id, from the first server tick it has one (before A's client can spawn it): every client frame
                    m_CarGhost = em.GetComponentData<GhostInstance>(m_Car).ghostId;   // that draws the car is sampled, the promotion handoff included
                    if (m_CarGhost != 0) { m_CarIdTick = (int)(tick - m_PromoteTick); m_CarEarly = ClientHasGhost(m_CarGhost); }
                }
                if (m_Step > 1) SampleModel();
                if (m_Step == 0)
                {
                    if (em.GetComponentData<MeleeBody>(A).Dead != 0) break;
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    if (traffic?.Promoter == null) { Close(false, "no traffic"); break; }
                    m_Radii = new float2(traffic.Promoter.PromoteRadius, traffic.Promoter.DemoteRadius);
                    traffic.Promoter.PromoteRadius = traffic.Promoter.DemoteRadius = 0f;   // every car back to a row; none promoted by range
                    m_RowGhost = 0; m_CarGhost = 0; m_Model0 = -1; m_ModelBad = 0; m_RowSamples = 0; m_CarSamples = 0; m_BadNote = ""; m_Note = ""; m_CarModel = -1; m_CarMesh = ""; m_DistF = -1; m_SeatedF = false; m_CarIdTick = -1; m_CarEarly = false; m_CarFirst = -1; m_RowLast = -1; m_PromoteTick = 0;
                    m_Car = Entity.Null; m_RowIdx = -1; m_CarBeforeF = true; m_DummyGone = false; m_CarColor = 255; m_RowSpeedF = -1; m_RowCreep = -1;
                    Step(tick);
                }
                else if (m_Step == 1)
                {   // the lane row (not parked) on the wire, put on a straight lane near A (test setup: a known clear street to drive)
                    m_Row = Entity.Null;
                    foreach (var (tr, gi, re) in SystemAPI.Query<RefRO<TrafficRow>, RefRO<GhostInstance>>().WithEntityAccess())
                        if (tr.ValueRO.Next != TrafficGraph.ParkedNext && gi.ValueRO.ghostId != 0 && !traffic.Promoter.Cars.ContainsKey(tr.ValueRO.Row)) { m_Row = re; break; }
                    if (m_Row != Entity.Null)
                    {
                        m_RowGhost = em.GetComponentData<GhostInstance>(m_Row).ghostId;
                        var row0 = em.GetComponentData<TrafficRow>(m_Row);
                        m_RowIdx = row0.Row; m_RowColor = row0.Color;
                        int lane = StraightLaneNear(traffic, m_Base);
                        if (lane < 0) { Close(false, "no straight 60 m lane"); break; }
                        var r = traffic.Sim.Rows[m_RowIdx];
                        ref var g = ref traffic.Sim.Graph.Value;
                        if (r.Spot >= 0) { traffic.Sim.SpotTaken[r.Spot] = 0; r.Spot = -1; }
                        r.Lane = lane; r.S = 12f; r.V = 0; r.A = 0; r.LatOff = 0; r.Wait = 0;
                        r.Next = RowRng.PickNext(ref g, lane, ref r.Rng);
                        traffic.Sim.Rows[m_RowIdx] = r;
                        m_Note = $"row {m_RowIdx} on lane {lane}";
                        Step(tick);
                    }
                    else if (t > 400) Close(false, $"no lane row on the wire (rows {traffic.Sim.Rows.Length}, promoted {traffic.Promoter.Cars.Count})");
                }
                else if (m_Step == 2)
                {   // A's client draws the stopped row: A 3 m beside its driver door (the other side if that one is blocked)
                    if (m_Model0 >= 0 && m_RowSamples >= 10 && t > 60)
                    {
                        var r = traffic.Sim.Rows[m_RowIdx];
                        ref var g = ref traffic.Sim.Graph.Value;
                        LaneMath.Pose(ref g, r.Lane, r.S, out var front, out var tg);
                        tg.y = 0; tg = math.normalizesafe(tg);
                        m_RowPos = front - tg * TrafficGraph.HalfLen; m_RowPos.y = m_Base.y;
                        var flat = quaternion.LookRotationSafe(tg, math.up());
                        float3 spot = m_RowPos + math.rotate(flat, new float3(-3f, 0, -1f));
                        if (!SpotClear(m_RowPos, spot)) spot = m_RowPos + math.rotate(flat, new float3(3f, 0, -1f));
                        Teleport(A, spot + new float3(0, 0.2f, 0), tg);
                        m_Note += $"; row model {m_Model0} ({m_ModelMesh}) colour {m_RowColor}";
                        Step(tick);
                    }
                    else if (t > 300) Close(false, m_Note + $": A's client never drew the row (samples {m_RowSamples}, model {m_Model0})");
                }
                else if (m_Step == 3 && t > 45)
                {   // F: the row is still a row (no physics car) and stopped
                    m_DistF = math.distance(em.GetComponentData<LocalTransform>(A).Position.xz, m_RowPos.xz);
                    m_CarBeforeF = traffic.Promoter.Cars.ContainsKey(m_RowIdx) || em.GetComponentData<PlayerSeat>(A).Car != Entity.Null || !em.Exists(m_Row) || !em.HasComponent<TrafficRow>(m_Row);
                    bool rowThere = em.Exists(m_Row) && em.HasComponent<TrafficRow>(m_Row);
                    m_RowSpeedF = rowThere ? em.GetComponentData<TrafficRow>(m_Row).Speed : -1;
                    if (rowThere) { TrafficGraph.CarPose(em.GetComponentData<TrafficRow>(m_Row), tick, out var rp, out _, out _); m_RowCreep = math.distance(rp.xz, m_RowPos.xz); }
                    m_Note += $"; at F: A to row {m_DistF:0.0} m, row speed {m_RowSpeedF:0.00}, crept {m_RowCreep:0.00} m";
                    m_Seen = 0; var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 4 && (ca.Seated != 0 || t > 400))
                {
                    if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                    bool seated = m_Car != Entity.Null && em.Exists(m_Car) && ca.Seated != 0 && em.GetComponentData<ViceCar>(m_Car).Driver == A;
                    if (!seated)
                    {
                        Close(false, m_Note + $"; not seated (act {ca.Act}, car {m_Car}, A at {em.GetComponentData<LocalTransform>(A).Position}, row at {m_RowPos}, row exists {em.Exists(m_Row)}, promoted {traffic.Promoter.Cars.ContainsKey(m_RowIdx)})");
                        break;
                    }
                    m_P0 = em.GetComponentData<LocalTransform>(m_Car).Position; m_SeatedF = true;
                    var w = m_Want[m_NidA]; w.Throttle = 1; w.Steer = 0; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 5)
                {
                    m_Moved = math.distance(em.GetComponentData<LocalTransform>(m_Car).Position.xz, m_P0.xz);
                    if (m_Moved >= 40f || t > 600)
                    {
                        m_Note += $"; drove {m_Moved:0.0} m in {t} ticks";
                        var w = m_Want[m_NidA]; w.Throttle = -1; m_Want[m_NidA] = w; Step(tick);
                    }
                }
                else if (m_Step == 6 && t > 60)
                {   // stopped: out again (the next beat starts on foot)
                    em.SetComponentData(m_Car, new Unity.Physics.PhysicsVelocity());
                    m_Ok = m_Moved >= 40f && m_Model0 >= 0 && m_CarSamples >= 30;
                    m_Note += $"; car samples at stop {m_CarSamples}";
                    var w = m_Want[m_NidA]; w.Throttle = 0; w.Interacts++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 7 && t > 900)   // standing a while after (the net check's player samples); mismatches counted to the beat's end
                {   // one verdict per play line (start -> action -> outcome), each with its observed value
                    string Ok(bool b) => b ? "ok" : "FAIL";
                    bool near = m_DistF >= 2.5f && m_DistF <= 4f && math.abs(m_RowSpeedF) < 0.2f && m_RowCreep < 0.1f, drove = m_Moved >= 40f, same = m_Model0 >= 0 && m_CarModel == m_Model0;
                    bool byF = !m_CarBeforeF && m_DummyGone && m_CarColor == m_RowColor;
                    bool mesh = m_ModelMesh.Length > 0 && m_CarMesh.Length > 0 && !m_ModelMesh.Contains("CarBox") && !m_CarMesh.Contains("CarBox");
                    bool clean = m_ModelBad == 0 && m_RowSamples >= 10 && m_CarSamples >= 30;
                    bool handoff = m_CarIdTick >= 0 && !m_CarEarly && m_CarFirst >= 0;   // car ghost id known before A's client spawned it: no unsampled frame
                    string steps = $"STEPS setup: stopped row car (speed {m_RowSpeedF:0.00}, crept {m_RowCreep:0.00} m since A was placed) {m_DistF:0.0} m beside A, no physics car [{Ok(near && !m_CarBeforeF)}]; " +
                                   $"F: promoted the row (dummy gone {m_DummyGone}, car colour {m_CarColor} = row {m_RowColor}) and A seated in it (physics ghost {m_CarGhost}) [{Ok(byF && m_SeatedF)}]; " +
                                   $"drive: {m_Moved:0.0} m [{Ok(drove)}]; model on A's client: row {m_Model0} -> car {m_CarModel} [{Ok(same)}]; " +
                                   $"mesh: row {m_ModelMesh} car {m_CarMesh} [{Ok(mesh)}]; mismatches {m_ModelBad} over row {m_RowSamples} + car {m_CarSamples} samples [{Ok(clean)}]; out seated {ca.Seated} [{Ok(ca.Seated == 0)}]; " +
                                   $"promotion handoff on A's client: car ghost id at F-promote +{m_CarIdTick} ticks (client had it already: {m_CarEarly}), row last drawn +{m_RowLast}, car first drawn +{m_CarFirst} [{Ok(handoff)}]";
                    Close(m_Ok && m_SeatedF && near && byF && drove && same && mesh && clean && handoff && ca.Seated == 0, steps + " | " + m_Note + (m_BadNote != "" ? "; first mismatch: " + m_BadNote : ""));
                }
                break;
            }
            case "climb":              // A jumps at the climbable wall: clings; climbs up, shimmies right, climbs past the top: pulls up onto it
            {
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (ca.Climb != 0) m_Seen |= 1 << 30;
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                float3 cw = LabPropsSystem.ClimbWall, cs = LabPropsSystem.ClimbWallSize;
                float face = cw.z - cs.z / 2;
                if (m_Step == 0)
                {
                    if (em.GetComponentData<MeleeBody>(A).Dead != 0) break;
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    Teleport(A, new float3(cw.x - 1f, 0.6f, face - 0.7f), new float3(0, 0, 1)); m_Seen = 0; Step(tick);
                }
                else if (m_Step == 1 && t > 40) { var w = m_Want[m_NidA]; w.AimYaw = 0; w.Jumps++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t > 30)
                {
                    m_Note = $"cling: climb {ca.Climb} gap {face - pa.z:0.00}";
                    if (ca.Climb == 0) { Close(false, m_Note); break; }
                    Move(m_NidA, new float2(0, 1f)); Step(tick);
                }
                else if (m_Step == 3 && (pa.y > 1.6f || t > 200)) { m_Note += $"; up y {pa.y:0.00}"; Move(m_NidA, new float2(1f, 0)); m_Dive = pa; Step(tick); }
                else if (m_Step == 4 && t > 90) { m_Note += $"; side {pa.x - m_Dive.x:0.00} m"; Move(m_NidA, new float2(0, 1f)); Step(tick); }
                else if (m_Step == 5 && (ca.Act == CharAct.PullUp || t > 400)) { Move(m_NidA, 0); Step(tick); }   // stop: the top is only 1.2 m deep
                else if (m_Step == 6 && t > 100)
                {
                    Move(m_NidA, 0);
                    bool grounded = em.GetComponentData<KinematicCharacterBody>(A).IsGrounded;
                    Close(ca.Climb == 0 && (m_Seen & (1 << CharAct.PullUp)) != 0 && pa.y > cw.y + cs.y / 2 - 0.1f && grounded && m_Note.Contains("side") && pa.x - m_Dive.x > 0.5f,
                        m_Note + $"; top: acts 0x{m_Seen & 0xffff:x} y {pa.y:0.00} grounded {grounded}");
                }
                break;
            }
            case "zipline":            // A on the tower top under the cable start jumps: rides it across the street, lets go at the end
            {
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Zip != 0) m_Seen |= 1;
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                float3 za = CharAct.ZipA[0], zb = CharAct.ZipB[0];
                if (m_Step == 0)
                {
                    if (em.GetComponentData<MeleeBody>(A).Dead != 0) break;
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    Teleport(A, new float3(za.x, LabPropsSystem.Tower.y + LabPropsSystem.TowerSize.y / 2 + 0.05f, za.z), math.normalizesafe(new float3(zb.x - za.x, 0, zb.z - za.z)));
                    m_Seen = 0; Step(tick);
                }
                else if (m_Step == 1 && t > 40) { var w = m_Want[m_NidA]; w.Jumps++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t > 30)
                {
                    m_Note = $"grab: zip {ca.Zip} y {pa.y:0.00}";
                    if (ca.Zip == 0) { Close(false, m_Note); break; }
                    Step(tick);
                }
                else if (m_Step == 3 && (ca.Zip == 0 || t > 600)) { m_Note += $"; off after {t} ticks at x {pa.x:0.0}"; Step(tick); }
                else if (m_Step == 4 && t > 90)
                {
                    bool grounded = em.GetComponentData<KinematicCharacterBody>(A).IsGrounded;
                    Close(ca.Zip == 0 && pa.x > zb.x - 3f && grounded && ca.Knocked == 0, m_Note + $"; end x {pa.x:0.0} y {pa.y:0.00} grounded {grounded} knocked {ca.Knocked}");
                }
                break;
            }
            case "parachute":          // A drops from 60 m, jumps while falling: the canopy opens; glides forward, sinks slowly, lands on its feet
            {
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (ca.Para != 0) m_Seen |= 1 << 30;
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                var kb = em.GetComponentData<KinematicCharacterBody>(A);
                if (m_Step == 0)
                {
                    if (em.GetComponentData<MeleeBody>(A).Dead != 0) break;
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    Teleport(A, m_Base + new float3(0, 60f, 0), m_Fwd); m_Seen = 0; Step(tick);
                }
                else if (m_Step == 1 && (kb.RelativeVelocity.y < -8f || t > 180)) { var w = m_Want[m_NidA]; w.Jumps++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t > 40)
                {
                    m_Note = $"open: para {ca.Para} y {pa.y - m_Base.y:0.0}";
                    if (ca.Para == 0) { Close(false, m_Note); break; }
                    Move(m_NidA, new float2(0, 1f)); m_Dive = pa; Step(tick);
                }
                else if (m_Step == 3 && t > 60)
                {
                    m_Note += $"; glide {math.distance(pa.xz, m_Dive.xz):0.0} m/s sink {m_Dive.y - pa.y:0.0} m/s";
                    Move(m_NidA, 0); Step(tick);
                }
                else if (m_Step == 4 && ((kb.IsGrounded && ca.Para == 0) || t > 900))
                {
                    bool hard = (m_Seen & ((1 << CharAct.HardLand) | (1 << CharAct.LandRoll))) != 0;
                    Close(ca.Para == 0 && kb.IsGrounded && ca.Knocked == 0 && !hard && math.distance(pa.xz, m_Dive.xz) > 3f,
                        m_Note + $"; landed grounded {kb.IsGrounded} para {ca.Para} knocked {ca.Knocked} hard {hard} after {t} ticks");
                }
                break;
            }
            case "pickup":             // A (hurt) presses F beside a health pack: steps to it, bends, healed; F again (hurt): it is gone
            {
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                float3 hp = LabPropsSystem.Health[0];
                if (m_Step == 0)
                {
                    if (em.GetComponentData<MeleeBody>(A).Dead != 0) break;
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    Teleport(A, hp + new float3(1.1f, 0.45f, 0), new float3(-1, 0, 0));
                    var b = em.GetComponentData<MeleeBody>(A); b.Health = 40f; em.SetComponentData(A, b);
                    m_Seen = 0; Step(tick);
                }
                else if (m_Step == 1 && t > 40) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && t > 100)
                {
                    float h = em.GetComponentData<MeleeBody>(A).Health;
                    float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                    m_Note = $"acts 0x{m_Seen:x} health {h:0} gap {math.distance(pa.xz, hp.xz):0.00}";
                    m_Ok = (m_Seen & (1 << CharAct.Pickup)) != 0 && h >= 99f;
                    var b = em.GetComponentData<MeleeBody>(A); b.Health = 40f; em.SetComponentData(A, b);
                    m_Seen = 0; var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 3 && t > 100)
                {
                    float h = em.GetComponentData<MeleeBody>(A).Health;
                    Close(m_Ok && (m_Seen & (1 << CharAct.Pickup)) == 0 && h < 99f, m_Note + $"; again: acts 0x{m_Seen:x} health {h:0}");
                }
                break;
            }
            case "takedown":           // B stands with its back to A; A crouches, punches: the paired takedown, B dies
            {
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (m_Step == 0)
                {
                    if (em.GetComponentData<MeleeBody>(B).Dead != 0) break;    // wait for a respawn
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    Teleport(A, m_Base, m_Fwd); Teleport(B, m_Base + m_Fwd * 1.1f, m_Fwd);
                    SetCrouch(m_NidA, 1); m_Seen = 0; m_Kills0 = GunServerSystem.Kills; Step(tick);
                }
                else if (m_Step == 1 && t > 60)
                {
                    if (ca.Crouched == 0) { Close(false, "A never crouched"); break; }
                    Press(1); Step(tick);
                }
                else if (m_Step == 2 && (em.GetComponentData<MeleeBody>(B).Dead != 0 || t > 240))
                {
                    var cb = em.GetComponentData<ThirdPersonCharacterControl>(B);
                    float3 pa = em.GetComponentData<LocalTransform>(A).Position, pb = em.GetComponentData<LocalTransform>(B).Position;
                    m_Note = $"acts 0x{m_Seen:x} B dead {em.GetComponentData<MeleeBody>(B).Dead} after {t} ticks, gap {math.distance(pa.xz, pb.xz):0.00}";
                    SetCrouch(m_NidA, 0); Step(tick);
                    m_Ok = (m_Seen & (1 << CharAct.Takedown)) != 0 && em.GetComponentData<MeleeBody>(B).Dead != 0;
                }
                else if (m_Step == 3 && t > 80) Close(m_Ok && em.GetComponentData<ThirdPersonCharacterControl>(A).Act == 0, m_Note + $"; A act after {em.GetComponentData<ThirdPersonCharacterControl>(A).Act}");
                break;
            }
            case "swim":               // A walks off the pool's south wall into the water: swims at the surface; crouch dives, crouch
            {                          // again comes up; swims to the north wall and jumps: climbs out onto its top
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (ca.Swim != 0) m_Seen |= 1 << (16 + ca.Swim);
                float3 pc = LabPropsSystem.PoolC;
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Fists, 0, 0); Teleport(A, new float3(pc.x, LabPropsSystem.PoolWall + 0.1f, pc.z - 3.4f), new float3(0, 0, 1)); m_Seen = 0; Step(tick); }
                else if (m_Step == 1 && t > 40) { var w = m_Want[m_NidA]; w.AimYaw = 0; w.Move = new float2(0, 0.6f); m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && (ca.Swim == 1 || t > 200))
                {
                    Move(m_NidA, 0);
                    m_Note = $"in: swim {ca.Swim} y {pa.y:0.00}";
                    if (ca.Swim != 1) { Close(false, m_Note); break; }
                    SetCrouch(m_NidA, 1); Step(tick);
                }
                else if (m_Step == 3 && (ca.Swim == 2 && pa.y < LabPropsSystem.PoolWater - 2.5f || t > 240))
                {
                    m_Note += $"; dive: swim {ca.Swim} y {pa.y:0.00}";
                    SetCrouch(m_NidA, 0);
                    if (ca.Swim != 2) { Close(false, m_Note); break; }
                    Step(tick);
                }
                else if (m_Step == 4 && (ca.Swim == 1 && pa.y > LabPropsSystem.PoolWater - 1.5f || t > 300))
                {
                    m_Note += $"; up: swim {ca.Swim} y {pa.y:0.00}";
                    if (ca.Swim != 1) { Close(false, m_Note); break; }
                    Move(m_NidA, new float2(0, 0.8f)); Step(tick);
                }
                else if (m_Step == 5 && (pa.z > pc.z + 2.3f || t > 400)) { Move(m_NidA, 0); var w = m_Want[m_NidA]; w.Jumps++; m_Want[m_NidA] = w; Step(tick); }   // stop: the pull-up must not walk off the far side
                else if (m_Step == 6 && t > 120)
                {
                    Move(m_NidA, 0);
                    bool grounded = em.GetComponentData<KinematicCharacterBody>(A).IsGrounded;
                    Close(ca.Swim == 0 && (m_Seen & (1 << CharAct.PullUp)) != 0 && pa.y > LabPropsSystem.PoolWall - 0.1f && grounded,
                        m_Note + $"; out: acts 0x{m_Seen & 0xffff:x} swim {ca.Swim} y {pa.y:0.00} z {pa.z - pc.z:0.00} grounded {grounded}");
                }
                break;
            }
            case "ladder":             // A walks into the tower's ladder: mounts, climbs 5 m, steps off on top; walks back off the
            {                          // top edge: mounts from the top, climbs down, steps off at the bottom
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                float3 la = LabPropsSystem.LadderAt;
                float3 pa = em.GetComponentData<LocalTransform>(A).Position;
                bool grounded = em.GetComponentData<KinematicCharacterBody>(A).IsGrounded;
                if (m_Step == 0) { Place(8f); AimAt(GunSlot.Fists, 0, 0); Teleport(A, new float3(la.x, 0.6f, la.z - 1.6f), new float3(0, 0, 1)); m_Seen = 0; Step(tick); }
                else if (m_Step == 1 && t > 40) { var w = m_Want[m_NidA]; w.AimYaw = 0; w.Move = new float2(0, 0.7f); m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 2 && (pa.y > 4.8f && grounded && ca.Act == 0 && ca.Ladder == 0 || t > 400))
                {
                    Move(m_NidA, 0);
                    m_Note = $"up: acts 0x{m_Seen:x} y {pa.y:0.00} grounded {grounded} ladder {ca.Ladder}";
                    if (pa.y < 4.8f || (m_Seen & (1 << CharAct.LadderOn)) == 0 || (m_Seen & (1 << CharAct.LadderOff)) == 0) { Close(false, m_Note); break; }
                    m_Seen = 0; Step(tick);
                }
                else if (m_Step == 3 && t > 30) { Move(m_NidA, new float2(0, -0.5f)); Step(tick); }
                else if (m_Step == 4 && (ca.Ladder != 0 && ca.Act == 0 || t > 300))
                {
                    m_Note += $"; top mount acts 0x{m_Seen:x} ladder {ca.Ladder} y {pa.y:0.00}";
                    if (ca.Ladder == 0) { Move(m_NidA, 0); Close(false, m_Note); break; }
                    Move(m_NidA, new float2(0, -0.7f)); Step(tick);
                }
                else if (m_Step == 5 && (ca.Ladder == 0 || t > 400))
                {
                    Move(m_NidA, 0);
                    m_Note += $"; down: ladder {ca.Ladder} y {pa.y:0.00}";
                    if (ca.Ladder != 0 || pa.y > 0.5f) { Close(false, m_Note); break; }
                    Step(tick);
                }
                else if (m_Step == 6 && t > 40) Close(grounded && pa.y < 0.5f && ca.Ladder == 0, m_Note + $"; grounded {grounded}");
                break;
            }
            case "car_moving":         // A's car rolls at 3 m/s (server push); A presses use beside it: the door walk follows the
            {                          // car and A ends seated in it, the car having moved on; then stop, use again = out
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (m_Car == Entity.Null || !em.Exists(m_Car)) { Close(false, "no car"); break; }
                var c = em.GetComponentData<LocalTransform>(m_Car);
                float3 f = math.rotate(c.Rotation, new float3(0, 0, 1)); f.y = 0; f = math.normalizesafe(f);
                bool push = m_Step >= 1 && m_Step <= 2;
                if (push) { var v = em.GetComponentData<Unity.Physics.PhysicsVelocity>(m_Car); v.Linear = f * 3f + new float3(0, v.Linear.y, 0); v.Angular = 0; em.SetComponentData(m_Car, v); }
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    if (ca.Seated != 0) { var w0 = m_Want[m_NidA]; w0.Interacts++; m_Want[m_NidA] = w0; }
                    ParkCar(); Step(tick);
                }
                else if (m_Step == 1 && t > 120)
                {
                    var flat = quaternion.LookRotationSafe(f, math.up());
                    Teleport(A, c.Position + math.rotate(flat, new float3(-2.6f, 0, 1.5f)) + new float3(0, 0.2f - Lanes.CarRide, 0), f);
                    m_P0 = c.Position; m_Seen = 0; Step(tick);
                }
                else if (m_Step == 2 && t > 20) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 3 && t > 200)
                {
                    bool seated = ca.Seated != 0 && em.GetComponentData<ViceCar>(m_Car).Driver == A;
                    float moved = math.distance(c.Position.xz, m_P0.xz);
                    m_Note = $"acts 0x{m_Seen:x} seated {seated} car moved {moved:0.0} m";
                    var v = em.GetComponentData<Unity.Physics.PhysicsVelocity>(m_Car); v.Linear = 0; em.SetComponentData(m_Car, v);
                    if (!seated || moved < 3f) { Close(false, m_Note); break; }
                    Step(tick);
                }
                else if (m_Step == 4 && t > 60) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick); }
                else if (m_Step == 5 && t > 120) Close(ca.Seated == 0, m_Note + $"; out seated {ca.Seated}");
                break;
            }
            case "car_jack":           // B sits in A's car; A presses use at the driver door: B is kicked out (Jacked act, then down),
            {                          // A ends in the driver seat
                var ca = em.GetComponentData<ThirdPersonCharacterControl>(A);
                var cb = em.GetComponentData<ThirdPersonCharacterControl>(B);
                if (ca.Act != 0) m_Seen |= 1 << ca.Act;
                if (cb.Act != 0) m_Seen |= 1 << (cb.Act + 16);
                if (cb.Knocked != 0) m_Seen |= 1 << 30;
                if (m_Step == 4 && t % 20 == 0 && m_Car != Entity.Null && em.Exists(m_Car))
                {
                    var cx0 = em.GetComponentData<LocalTransform>(m_Car);
                    float3 bl = math.rotate(math.inverse(cx0.Rotation), em.GetComponentData<LocalTransform>(B).Position - cx0.Position);
                    float3 bw = em.GetComponentData<LocalTransform>(B).Position;
                    m_Trace += $" {t}:{bl.x:0.0},{bl.z:0.0}/a{cb.Act}k{cb.Knocked} car {cx0.Position.x:0.0},{cx0.Position.z:0.0} B {bw.x:0.0},{bw.z:0.0}";
                }
                if (m_Car == Entity.Null || !em.Exists(m_Car)) { Close(false, "no car"); break; }
                var c = em.GetComponentData<LocalTransform>(m_Car);
                float3 f = math.rotate(c.Rotation, new float3(0, 0, 1)); f.y = 0; f = math.normalizesafe(f);
                var flat = quaternion.LookRotationSafe(f, math.up());
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0); ParkCar(); c = em.GetComponentData<LocalTransform>(m_Car);
                    Teleport(B, c.Position + math.rotate(flat, new float3(-2.2f, 0, 0)) + new float3(0, 0.2f - Lanes.CarRide, 0), f);
                    Step(tick);
                }
                else if (m_Step == 1 && t > 40) { m_Want.TryGetValue(m_NidB, out var w); w.Interacts++; m_Want[m_NidB] = w; Step(tick); }
                else if (m_Step == 2 && t > 200)
                {
                    if (cb.Seated == 0 || em.GetComponentData<ViceCar>(m_Car).Driver != B) { Close(false, $"B never got in: seated {cb.Seated}"); break; }
                    Teleport(A, c.Position + math.rotate(flat, new float3(-3f, 0, -1.5f)) + new float3(0, 0.2f - Lanes.CarRide, 0), f);
                    m_Seen = 0; Step(tick);
                }
                else if (m_Step == 3 && t > 40) { var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; m_Trace = ""; Step(tick); }
                else if (m_Step == 4 && t > 300)
                {
                    bool seated = ca.Seated != 0 && em.GetComponentData<ViceCar>(m_Car).Driver == A;
                    float bd = math.distance(em.GetComponentData<LocalTransform>(B).Position.xz, c.Position.xz);
                    bool jacked = (m_Seen & (1 << (CharAct.Jacked + 16))) != 0, down = (m_Seen & (1 << 30)) != 0;
                    m_Note = $"A acts 0x{m_Seen & 0xffff:x} seated {seated}; B jacked {jacked} down {down} seated {cb.Seated} at {bd:0.0} m trace{m_Trace}";
                    if (!seated || !jacked || cb.Seated != 0 || bd < 1f) { Close(false, m_Note); break; }
                    var w = m_Want[m_NidA]; w.Interacts++; m_Want[m_NidA] = w; Step(tick);
                }
                else if (m_Step == 5 && t > 120) Close(ca.Seated == 0, m_Note + $"; A out {ca.Seated == 0}");
                break;
            }
            case "car_wreck":          // #15: B sits in a parked car 12 m in front of A; A fires launcher rounds at it until it
            {                          // explodes: 1 explosion for that car, B thrown out and knocked down once, the wreck refuses F
                var cb = em.GetComponentData<ThirdPersonCharacterControl>(B);
                bool kn = cb.Knocked != 0;
                if (kn && !m_WasKnocked && m_Step < 8) m_Knocks++;   // counted until the harness moves B to the wreck for the F try
                m_WasKnocked = kn;
                if (m_Step > 0 && (m_Wreck == Entity.Null || !em.Exists(m_Wreck))) { Close(false, m_Note + $"; the car is gone at step {m_Step}"); break; }
                var wc = m_Step > 0 ? em.GetComponentData<LocalTransform>(m_Wreck) : default;
                float3 wf = math.rotate(wc.Rotation, new float3(0, 0, 1)); wf.y = 0; wf = math.normalizesafe(wf, new float3(1, 0, 0));
                var wflat = quaternion.LookRotationSafe(wf, math.up());
                int booms = 0; for (int i = m_Ex0; i < CarWreckSystem.Exploded.Count; i++) if (CarWreckSystem.Exploded[i] == m_Wreck) booms++;
                if (m_Step == 0)
                {
                    Place(8f); AimAt(GunSlot.Fists, 0, 0);
                    float bd = 1e9f; m_Wreck = Entity.Null;
                    foreach (var (cx, vc, ce) in SystemAPI.Query<RefRO<LocalTransform>, RefRO<ViceCar>>().WithEntityAccess())
                    {
                        if (vc.ValueRO.Driver != Entity.Null || vc.ValueRO.Passenger != Entity.Null || CarWreck.Seats(em, ce) != 2 || em.HasComponent<AutoPilot>(ce)) continue;
                        float d = math.distance(cx.ValueRO.Position, m_Base);
                        if (d < bd) { bd = d; m_Wreck = ce; }
                    }
                    if (m_Wreck == Entity.Null) { Close(false, "no free car"); break; }
                    float3 side = new float3(m_Fwd.z, 0, -m_Fwd.x);   // parked across A's line of fire
                    em.SetComponentData(m_Wreck, LocalTransform.FromPositionRotation(m_Base + m_Fwd * 12f + new float3(0, Lanes.CarRide, 0), quaternion.LookRotationSafe(side, math.up())));
                    em.SetComponentData(m_Wreck, new Unity.Physics.PhysicsVelocity());
                    em.SetComponentData(m_Wreck, CarHealth.New);
                    if (!em.HasComponent<CarCalm>(m_Wreck)) em.AddComponentData(m_Wreck, new CarCalm());   // like a released traffic / spawned car: under TrafficSystem's abandoned-car cleanup (60 m, 6 s calm)
                    m_Ex0 = CarWreckSystem.Exploded.Count; m_Presses = 0; m_Knocks = 0; m_Trace = ""; m_BOut = false;
                    Step(tick);
                }
                else if (m_Step == 1 && t > 30)
                {
                    Teleport(B, wc.Position + math.rotate(wflat, new float3(-2.2f, 0, 0)) + new float3(0, 0.2f - Lanes.CarRide, 0), wf);
                    Step(tick);
                }
                else if (m_Step == 2 && t > 40) { m_Want.TryGetValue(m_NidB, out var w); w.Interacts++; m_Want[m_NidB] = w; Step(tick); }
                else if (m_Step == 3 && t > 200)
                {
                    if (cb.Seated == 0 || em.GetComponentData<ViceCar>(m_Wreck).Driver != B) { Close(false, $"B never got in: seated {cb.Seated}"); break; }
                    m_Knocks = 0; m_WasKnocked = kn; AimAt(GunSlot.Launcher, 1, -0.9f); Step(tick);   // equipped before the first press
                }
                else if (m_Step == 4)
                {   // a launcher round about once a second, aimed low at the seated B (the car body), until the car burns
                    var ch = em.GetComponentData<CarHealth>(m_Wreck);
                    if (ch.State >= CarFire.Burning) { AimAt(GunSlot.Fists, 0, 0); m_Note = $"burning after {m_Presses} rounds (health{m_Trace})"; Step(tick); }
                    else if (m_Presses >= 8 && t > 300) Close(false, $"{m_Presses} rounds, health {ch.Health:0} state {ch.State}");
                    else if (m_Presses < 8 && t > 60) { m_Trace += $" {ch.Health:0}@{wc.Position.x:0.0},{wc.Position.z:0.0}"; AimAt(GunSlot.Launcher, 1, -0.9f); Press(1); m_Presses++; m_StepTick = tick; }
                }
                else if (m_Step == 5)
                {
                    if (booms > 0) { m_Note += $"; boom car {wc.Position.x:0.0},{wc.Position.y:0.0},{wc.Position.z:0.0} B {em.GetComponentData<LocalTransform>(B).Position} A {em.GetComponentData<LocalTransform>(A).Position}"; Step(tick); }
                    else if (t > 400) Close(false, m_Note + $"; no explosion (state {em.GetComponentData<CarHealth>(m_Wreck).State})");
                }
                else if (m_Step == 6 && t > 60)
                {
                    float bd = math.distance(em.GetComponentData<LocalTransform>(B).Position.xz, wc.Position.xz);
                    float3 bl = math.rotate(math.inverse(wflat), em.GetComponentData<LocalTransform>(B).Position - wc.Position);   // B in the car's frame
                    m_OutSide = math.abs(bl.x) - 0.876f; m_OutEnd = math.abs(bl.z) - 2.0875f;   // m past the hull's side / end (car half extents)
                    m_BOut = cb.Seated == 0 && em.GetComponentData<PlayerSeat>(B).Car == Entity.Null && (m_OutSide > 0.2f || m_OutEnd > 0.2f);
                    m_Note += $" car now {wc.Position.x:0.0},{wc.Position.y:0.0},{wc.Position.z:0.0} B now {em.GetComponentData<LocalTransform>(B).Position}";
                    var vc = em.GetComponentData<ViceCar>(m_Wreck);
                    m_Note += $"; explosions {booms}, B seated {cb.Seated} seat {em.GetComponentData<PlayerSeat>(B).Car != Entity.Null} out {bd:0.0} m (past side {m_OutSide:0.00} end {m_OutEnd:0.00}) outside {m_BOut} knockdowns {m_Knocks}, driver {vc.Driver != Entity.Null}";
                    if (!m_BOut || vc.Driver != Entity.Null || m_Knocks < 1) { Close(false, m_Note); break; }
                    Step(tick);
                }
                else if (m_Step == 7 && ((!kn && math.length(em.GetComponentData<Unity.Physics.PhysicsVelocity>(m_Wreck).Linear) < 0.5f) || t > 900))
                {   // B up again and the wreck at rest (blasts roll it): B at the wreck's driver door, F
                    Teleport(B, wc.Position + math.rotate(wflat, new float3(-2.2f, 0, 0)) + new float3(0, 0.2f - Lanes.CarRide, 0), wf);
                    Step(tick);
                }
                else if (m_Step == 8 && t > 30) { m_Want.TryGetValue(m_NidB, out var w); w.Interacts++; m_Want[m_NidB] = w; Step(tick); }
                else if (m_Step == 9 && t > 150)
                {
                    var vc = em.GetComponentData<ViceCar>(m_Wreck);
                    int seats = CarWreck.Seats(em, m_Wreck);
                    bool refused = cb.Seated == 0 && cb.Act != CharAct.CarIn && vc.Driver == Entity.Null && em.GetComponentData<PlayerSeat>(B).Car == Entity.Null;
                    m_Note += $"; F at the wreck: refused {refused} seats {seats}; explosions {booms} knockdowns {m_Knocks}";
                    if (!(booms == 1 && m_Knocks == 1 && m_BOut && refused && seats == 0 && em.GetComponentData<CarHealth>(m_Wreck).State == CarFire.Wrecked)) { Close(false, m_Note); break; }
                    // retention: both players 100 m off (past the 60 m abandoned-car cleanup, inside removeRadius 150 m)
                    m_Removed0 = CarWreckSystem.Removed;
                    if (!GroundAt(wc.Position, out var far)) { Close(false, m_Note + $"; no open ground 100-130 m from the wreck at {wc.Position}"); break; }
                    float3 fd = math.normalizesafe(new float3(wc.Position.x - far.x, 0, wc.Position.z - far.z));
                    Teleport(A, far + new float3(0, 0.6f, 0), fd);
                    Teleport(B, far + new float3(fd.z * 2f, 0.6f, -fd.x * 2f), fd);
                    Step(tick);
                }
                else if (m_Step == 10 && t > 720)
                {   // 12 s: twice the abandoned-car calm time (6 s)
                    float da = math.distance(em.GetComponentData<LocalTransform>(A).Position, wc.Position), db = math.distance(em.GetComponentData<LocalTransform>(B).Position, wc.Position);
                    bool kept = em.Exists(m_Wreck) && em.GetComponentData<CarHealth>(m_Wreck).State == CarFire.Wrecked && CarWreckSystem.Removed == m_Removed0;
                    Close(kept && math.min(da, db) > 60f && math.min(da, db) < CarWreck.Row.removeRadius,
                        m_Note + $"; wreck kept 12 s with players {math.min(da, db):0} m away: {kept}");
                }
                break;
            }
            case "moving_target":      // A still, B runs across; A's client aims at B where it sees it: lag comp must land most shots
            case "moving_shooter":     // A strafes (aim-walk spread), B still: about half land
                bool tgt = k_Beats[m_Beat] == "moving_target";
                if (m_Step == 0) { if (bKnocked && t < 900) break; Place(14f); AimAt(GunSlot.Rifle, 1, 0); m_P0 = em.GetComponentData<LocalTransform>(tgt ? B : A).Position; Step(tick); }
                else if (m_Step == 1 && t > 30)
                {
                    float2 right = new float2(m_Fwd.z, -m_Fwd.x);
                    if (tgt) Move(m_NidB, right * 0.5f); else Move(m_NidA, right);
                    var wa = m_Want[m_NidA]; wa.Track = 1; m_Want[m_NidA] = wa;                           // the client aims at what it sees
                    Hold(true); Step(tick);
                }
                else if (m_Step == 2 && t <= 300) { var hb = em.GetComponentData<MeleeBody>(B); hb.Health = 1e5f; em.SetComponentData(B, hb); }   // stays up: every hit counts
                else if (m_Step == 2)
                {
                    Hold(false); Move(m_NidA, 0); Move(m_NidB, 0); { var wa = m_Want[m_NidA]; wa.Track = 0; m_Want[m_NidA] = wa; }
                    int s = GunServerSystem.Shots - m_Shots0, h = GunServerSystem.ShotHits - m_ShotHits0;
                    float moved = math.distance(em.GetComponentData<LocalTransform>(tgt ? B : A).Position, m_P0);
                    Close(s > 20 && h <= s && h * 100 >= s * (tgt ? 70 : 35) && moved > 2f, $"shots {s} hits {h} moved {moved:0.0} m");
                }
                break;
        }
    }

    bool m_CarBeforeF, m_DummyGone;
    byte m_CarColor;
    float m_RowSpeedF, m_RowCreep;
    float3 m_RowPos;

    /// A road lane (not a junction connector) near p that runs straight for 60 m: the stopped row's spot and the 40 m drive.
    int StraightLaneNear(TrafficSystem traffic, float3 p)
    {
        ref var g = ref traffic.Sim.Graph.Value;
        int best = -1; float bd = float.MaxValue;
        for (int l = 0; l < g.Lanes.Length; l++)
        {
            if (g.Lanes[l].Junction >= 0 || g.Lanes[l].Length < 60f || g.Lanes[l].SuccN == 0) continue;
            LaneMath.Pose(ref g, l, 8f, out var a, out var ta);
            LaneMath.Pose(ref g, l, 58f, out _, out var tb);
            if (math.dot(math.normalizesafe(ta.xz), math.normalizesafe(tb.xz)) < 0.995f) continue;
            float d = math.distance(a.xz, p.xz);
            if (d < bd) { bd = d; best = l; }
        }
        return best;
    }

    /// Nothing but the row's own dummy between the row and the spot (chest height), and floor under the spot.
    bool SpotClear(float3 from, float3 spot)
    {
        var cw = SystemAPI.GetSingleton<Unity.Physics.PhysicsWorldSingleton>();
        var hits = new NativeList<Unity.Physics.RaycastHit>(8, Allocator.Temp);
        cw.CastRay(new Unity.Physics.RaycastInput { Start = from + new float3(0, 1f, 0), End = spot + new float3(0, 1f, 0) + math.normalizesafe(spot - from) * 0.5f, Filter = Unity.Physics.CollisionFilter.Default }, ref hits);
        foreach (var h in hits) if (!EntityManager.HasComponent<TrafficRow>(h.Entity) && h.Entity != A) return false;
        if (!cw.CastRay(new Unity.Physics.RaycastInput { Start = spot + new float3(0, 2f, 0), End = spot - new float3(0, 2f, 0), Filter = Unity.Physics.CollisionFilter.Default }, out var fl)) return false;
        return math.abs(fl.Position.y - spot.y) < 0.6f;
    }

    // ---- car_model beat: what A's client draws for the row ghost and then the car ghost (model id, render mesh)
    Entity m_Row;
    int m_RowGhost, m_CarGhost, m_RowIdx, m_Model0, m_ModelBad, m_RowSamples, m_CarSamples, m_CarModel;
    int m_CarIdTick, m_CarFirst, m_RowLast;   // ticks after the promotion: car ghost id known, car first drawn, row last drawn on A's client
    uint m_PromoteTick;
    bool m_CarEarly;
    float m_DistF;
    bool m_SeatedF;
    string m_CarMesh = "";
    byte m_RowColor;
    float2 m_Radii;
    string m_ModelMesh = "", m_BadNote = "";
    World m_ClientA;
    void SampleModel()
    {
        if (m_ClientA == null || !m_ClientA.IsCreated)
        {
            m_ClientA = null;
            foreach (var w in World.All)
            {
                if (!w.IsCreated || !w.IsClient()) continue;
                using var nq = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<NetworkId>());
                if (nq.CalculateEntityCount() == 1 && nq.GetSingleton<NetworkId>().Value == m_NidA) m_ClientA = w;
            }
            if (m_ClientA == null) return;
        }
        using var q = m_ClientA.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<GhostInstance>(), ComponentType.ReadOnly<Unity.Rendering.MaterialMeshInfo>());
        using var gis = q.ToComponentDataArray<GhostInstance>(Allocator.Temp);
        using var mmis = q.ToComponentDataArray<Unity.Rendering.MaterialMeshInfo>(Allocator.Temp);
        var meshes = VisualAssets.Array.MeshReferences;
        bool rowSeen = false;
        for (int i = 0; i < gis.Length; i++)
        {
            if (gis[i].ghostId == m_RowGhost) rowSeen = true;
            bool row = gis[i].ghostId == m_RowGhost, car = m_CarGhost != 0 && gis[i].ghostId == m_CarGhost;
            if (!row && !car) continue;
            int model = VisualAssets.ShownModel(mmis[i]);
            int mi = VisualAssets.MeshIndex(mmis[i]);
            string name = mi >= 0 && mi < meshes.Length && meshes[mi].Value != null ? meshes[mi].Value.name : "none";
            if (row && m_Model0 < 0) { m_Model0 = model; m_ModelMesh = name; }
            if (car && m_CarModel < 0) { m_CarModel = model; m_CarMesh = name; }
            int since = m_PromoteTick != 0 ? (int)(SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick - m_PromoteTick) : -1;
            if (row) { m_RowSamples++; if (since >= 0) m_RowLast = since; }
            else { m_CarSamples++; if (m_CarFirst < 0) m_CarFirst = since; }
            if (model != m_Model0 || model < 0 || name == "CarBox")
            {
                m_ModelBad++;
                if (m_BadNote == "") m_BadNote = $"{(row ? "row" : "car")} model {model} mesh {name}";
            }
        }
        if (!rowSeen && m_Model0 >= 0) m_RowGhost = -1;   // the row ghost is gone on the client: its id may be reused by another ghost
    }

    bool ClientHasGhost(int ghostId)
    {
        if (m_ClientA == null || !m_ClientA.IsCreated) return false;
        using var q = m_ClientA.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<GhostInstance>());
        using var gis = q.ToComponentDataArray<GhostInstance>(Allocator.Temp);
        for (int i = 0; i < gis.Length; i++) if (gis[i].ghostId == ghostId) return true;
        return false;
    }

    // ---- helpers
    void Step(uint tick) { m_Step++; m_StepTick = tick; }

    void Next(uint tick)
    {
        m_Beat++; m_Step = 0; m_StepTick = tick;
        while (m_Beat < k_Beats.Length && !Wanted(k_Beats[m_Beat])) { m_Out.Add((k_Beats[m_Beat], "skip", "")); m_Beat++; }
        m_Shots0 = GunServerSystem.Shots; m_ShotHits0 = GunServerSystem.ShotHits; m_Kills0 = GunServerSystem.Kills;
        m_Boom0 = GunServerSystem.Explosions; m_Blast0 = GunServerSystem.BlastHits;
        if (m_Beat >= k_Beats.Length)
        {
            if (Ladder3.PlayerCompared > 100) Finish(null);
            else m_DrainUntil = UnityEngine.Time.realtimeSinceStartup + 60f;
        }
    }
    float m_DrainUntil = -1;

    /// Open flat ground 100-130 m from p (the scenario floor's height, no car on it), tried in 16 directions per distance.
    bool GroundAt(float3 p, out float3 at)
    {
        var cw = SystemAPI.GetSingleton<Unity.Physics.PhysicsWorldSingleton>();
        for (int k = 0; k < 64; k++)
        {
            float a = (k % 16) * math.PI / 8f, dist = 100f + (k / 16) * 10f;
            float3 c = new float3(p.x + math.cos(a) * dist, m_Base.y + 30f, p.z + math.sin(a) * dist);
            if (!cw.CastRay(new Unity.Physics.RaycastInput { Start = c, End = c - new float3(0, 60f, 0), Filter = Unity.Physics.CollisionFilter.Default }, out var h)) continue;
            if (math.abs(h.Position.y - m_Base.y) > 1.5f || EntityManager.HasComponent<ViceCar>(h.Entity) || h.SurfaceNormal.y < 0.9f) continue;
            at = h.Position; return true;
        }
        at = default; return false;
    }

    string Probe(float3 from, float3 d)
    {
        var cw = SystemAPI.GetSingleton<Unity.Physics.PhysicsWorldSingleton>();
        var hits = new Unity.Collections.NativeList<Unity.Physics.RaycastHit>(8, Unity.Collections.Allocator.Temp);
        cw.CastRay(new Unity.Physics.RaycastInput { Start = from, End = from + d, Filter = Unity.Physics.CollisionFilter.Default }, ref hits);
        string s = $" [{from.x:0.00},{from.y:0.00},{from.z:0.00}]";
        foreach (var h in hits)
        {
            var b = cw.PhysicsWorld.Bodies[h.RigidBodyIndex]; var ab = b.CalculateAabb();
            s += $" {EntityManager.GetName(h.Entity)}#{h.RigidBodyIndex}/{cw.PhysicsWorld.NumDynamicBodies} f{h.Fraction:0.00} resp {h.Material.CollisionResponse} aabb {ab.Min} {ab.Max} filt {b.Collider.Value.GetCollisionFilter().BelongsTo:x} comps {string.Join(",", EntityManager.GetComponentTypes(h.Entity))}";
        }
        return s;
    }

    void Close(bool ok, string note)
    {
        if (k_Beats[m_Beat] == "car_model" && m_Radii.y > 0)
        {   // the lab's traffic promotes by range again
            var traffic = World.GetExistingSystemManaged<TrafficSystem>();
            if (traffic?.Promoter != null) { traffic.Promoter.PromoteRadius = m_Radii.x; traffic.Promoter.DemoteRadius = m_Radii.y; }
            m_Radii = 0;
        }
        m_Out.Add((k_Beats[m_Beat], ok ? "pass" : "fail", note));
        if (!ok && m_Want.ContainsKey(m_NidA)) { Move(m_NidA, 0); SetCrouch(m_NidA, 0); var ws = m_Want[m_NidA]; ws.Sprint = 0; m_Want[m_NidA] = ws; }   // a failed beat leaves nothing held for the next
        Debug.Log($"[Vice] CHARNET beat {k_Beats[m_Beat]}: {(ok ? "pass" : "fail")} {note}");
        Next(SystemAPI.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick);
    }

    /// A aims its eye ray at B's chest (+ dy m), B unarmed and still.
    string m_Note = "", m_Trace = "";
    bool m_Ok;
    Entity m_Car, m_Veh;
    float m_LeanMax, m_UpMin, m_Yaw0, m_Moved, m_Turned, m_DyMin, m_DyMax;
    int m_Resp0, m_Cash0, m_Taken0;
    int m_PkgId, m_Pkg0;
    int m_Res0, m_Near0;
    float3 m_SprayAt; byte m_SpraySeq0; int m_Sprays0; bool m_SprayOk;   // pay_spray
    int m_ShopItem, m_Sold0, m_Opens0, m_Buys0;   // gun_shop (#22)
    Entity m_Shop;
    Entity m_Pick;
    Entity m_Wreck;                       // car_wreck
    int m_Removed0;
    bool m_BOut; float m_OutSide, m_OutEnd; // car_wreck: B measured outside the hull after the explosion (before the F try)
    int m_Knocks, m_Presses, m_Ex0;
    bool m_WasKnocked;
    int m_Seen;
    void SetCrouch(int nid, byte on) { m_Want.TryGetValue(nid, out var w); w.Crouch = on; m_Want[nid] = w; }

    void AimAt(byte slot, byte aim, float dy, bool bCrouched = false, bool aCrouched = false)
    {
        var em = EntityManager;
        float3 pa = em.GetComponentData<LocalTransform>(A).Position, pb = em.GetComponentData<LocalTransform>(B).Position;
        float3 target = pb + new float3(0, 1.25f + dy, 0);
        float yaw = math.degrees(math.atan2(target.x - pa.x, target.z - pa.z)), pitch = 0;
        for (int i = 0; i < 3; i++)
        {
            float3 d = target - GunDefs.Eye(pa, yaw, ViewMode.Third, aim != 0, aCrouched);
            yaw = math.degrees(math.atan2(d.x, d.z));
            pitch = math.degrees(math.atan2(d.y, math.length(d.xz)));
        }
        m_Want.TryGetValue(m_NidA, out var w);
        w.AimYaw = yaw; w.AimPitch = pitch; w.Weapon = slot; w.Aim = aim; w.Fire = 0;
        m_Want[m_NidA] = w;
        m_Want.TryGetValue(m_NidB, out var wb);
        wb.Weapon = GunSlot.Fists; wb.AimYaw = yaw + 180f; m_Want[m_NidB] = wb;
    }

    float3 m_P0, m_P1;
    uint m_SprintT0, m_SprintT1;   // sprint beat: walk / sprint stretch start ticks
    void Move(int nid, float2 m) { m_Want.TryGetValue(nid, out var w); w.Move = m; m_Want[nid] = w; }
    void Press(int n) { var w = m_Want[m_NidA]; w.Presses += n; m_Want[m_NidA] = w; }
    void Hold(bool on) { var w = m_Want[m_NidA]; w.Fire = (byte)(on ? 1 : 0); m_Want[m_NidA] = w; }
    void SetView(byte v) { m_Want.TryGetValue(m_NidA, out var w); w.View = v; w.Fire = 0; m_Want[m_NidA] = w; }

    void Place(float dist)
    {
        Teleport(A, m_Base, m_Fwd);
        Teleport(B, m_Base + m_Fwd * dist, -m_Fwd);
        var fresh = MeleeTable.FreshBody(SystemAPI.GetSingleton<MeleeConfig>().Blob);
        if (EntityManager.GetComponentData<MeleeBody>(A).Dead == 0) EntityManager.SetComponentData(A, fresh);   // the dead wait for their respawn
        if (EntityManager.GetComponentData<MeleeBody>(B).Dead == 0) EntityManager.SetComponentData(B, fresh);
    }

    /// A's car back on a clear stretch of the lab street (x 6, z 40, facing +z), still: earlier beats drive it anywhere.
    void ParkCar()
    {
        var em = EntityManager;
        em.SetComponentData(m_Car, LocalTransform.FromPositionRotation(new float3(6f, 0.16f + Lanes.CarRide, 40f), quaternion.identity));
        if (em.HasComponent<Unity.Physics.PhysicsVelocity>(m_Car)) em.SetComponentData(m_Car, new Unity.Physics.PhysicsVelocity());
    }

    void Teleport(Entity e, float3 p, float3 fwd)
    {
        var em = EntityManager;
        em.SetComponentData(e, LocalTransform.FromPositionRotation(p, quaternion.LookRotationSafe(fwd, math.up())));
        var kb = em.GetComponentData<KinematicCharacterBody>(e);
        kb.RelativeVelocity = 0;
        em.SetComponentData(e, kb);
    }

    string Diag(Entity e)
    {
        var em = EntityManager;
        var pc = em.GetComponentData<Unity.Physics.PhysicsCollider>(e);
        var f = pc.Value.IsCreated ? pc.Value.Value.GetCollisionFilter() : default;
        int wi = em.HasComponent<Unity.Physics.PhysicsWorldIndex>(e) ? (int)em.GetSharedComponent<Unity.Physics.PhysicsWorldIndex>(e).Value : -1;
        var ctl = em.GetComponentData<ThirdPersonCharacterControl>(e);
        return $" | {e} pos {em.GetComponentData<LocalTransform>(e).Position} belongs {f.BelongsTo:x} world {wi} act {ctl.Act} cr {ctl.Crouched} kn {ctl.Knocked} fr {ctl.Frozen} seat {ctl.Seated}";
    }

    int m_Pistol0, m_Silent0; double m_T0;
    /// sound_cues: appends one play-step observation to the note, logs it, and folds its check into ok.
    void SoundStep(ref bool ok, bool first, string what, bool pass)
    {
        if (first) ok = true;
        ok &= pass;
        string line = what + (pass ? " [ok]" : " [FAIL]");
        m_Note = string.IsNullOrEmpty(m_Note) ? line : m_Note + " | " + line;
        Debug.Log("[Vice] CHARNET sound_cues " + line);
    }

    int m_RadioB; byte m_Seat0; bool m_SeenB;
    /// car_radio: one play-step observation into the note and the log, its check folded into ok.
    void RadioStep(ref bool ok, bool first, string what, bool pass)
    {
        if (first) ok = true;
        ok &= pass;
        string line = what + (pass ? " [ok]" : " [FAIL]");
        m_Note = string.IsNullOrEmpty(m_Note) ? line : m_Note + " | " + line;
        Debug.Log("[Vice] CHARNET car_radio " + line);
    }

    /// The CarRadioSystem of the client world whose connection has this network id (in-process clients).
    static CarRadioSystem ClientRadio(int nid)
    {
        foreach (var w in World.All)
        {
            if (!w.IsCreated || !w.IsClient() || w.IsThinClient()) continue;
            using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<NetworkId>());
            if (q.CalculateEntityCount() != 1 || q.GetSingleton<NetworkId>().Value != nid) continue;
            return w.GetExistingSystemManaged<CarRadioSystem>();
        }
        return null;
    }

    /// The SoundSystem of the client world whose connection has this network id (in-process clients).
    static SoundSystem ClientSound(int nid)
    {
        foreach (var w in World.All)
        {
            if (!w.IsCreated || !w.IsClient() || w.IsThinClient()) continue;
            using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<NetworkId>());
            if (q.CalculateEntityCount() != 1 || q.GetSingleton<NetworkId>().Value != nid) continue;
            return w.GetExistingSystemManaged<SoundSystem>();
        }
        return null;
    }

    // -vice-beats a,b runs only those; -vice-skip c,d leaves those out (a ticket names its beats; flaky ones are quarantined)
    static bool InList(string list, string n) => !string.IsNullOrEmpty(list) && System.Array.IndexOf(list.Split(','), n) >= 0;
    static bool Wanted(string n) => (string.IsNullOrEmpty(ViceArgs.Beats) || InList(ViceArgs.Beats, n)) && !InList(ViceArgs.Skip, n);

    void Finish(string why)
    {
        m_Done = true;
        if (why != null) for (int i = m_Out.Count; i < k_Beats.Length; i++) m_Out.Add((k_Beats[i], why, ""));
        var ci = CultureInfo.InvariantCulture;
        Ladder3.PlayerErr.Sort();
        var pe = Ladder3.PlayerErr;
        float p95 = pe.Count > 0 ? pe[(int)math.min(pe.Count - 1, pe.Count * 0.95f)] : -1;
        int pass = 0;
        var sb = new System.Text.StringBuilder("{\"test\":\"charnet\",\"beats\":[");
        for (int i = 0; i < m_Out.Count; i++)
        {
            if (m_Out[i].result == "pass") pass++;
            sb.Append(i > 0 ? "," : "").Append($"{{\"name\":\"{m_Out[i].name}\",\"result\":\"{m_Out[i].result}\",\"note\":\"{m_Out[i].note}\"}}");
        }
        int want = 0; foreach (var b in k_Beats) if (Wanted(b)) want++;
        bool ok = want > 0 && pass == want && ViceRun.InvariantFailures == 0 && Ladder3.PlayerCompared > 100 && p95 >= 0 && p95 < 0.05f;
        sb.Append($"],\"passed\":{pass},\"total\":{want},\"skipped\":{k_Beats.Length - want},\"shots\":{GunServerSystem.Shots},\"shotHits\":{GunServerSystem.ShotHits},\"kills\":{GunServerSystem.Kills},\"explosions\":{GunServerSystem.Explosions},\"blastHits\":{GunServerSystem.BlastHits},\"playerCompared\":{Ladder3.PlayerCompared},\"playerErrP95\":{p95.ToString("0.0000", ci)},\"invariantFailures\":{ViceRun.InvariantFailures},\"result\":\"{(ok ? "pass" : "fail")}\"}}");
        var json = sb.ToString();
        Debug.Log("[Vice] CHARNET " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ViceArgs.Out))); File.WriteAllText(ViceArgs.Out, json); }
        ViceRun.Quit(ok ? 0 : 1);
    }
}
