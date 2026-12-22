using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Unity.CharacterController;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Scripting.LifecycleManagement;
using Unity.Transforms;
using UnityEngine;

/// under_world stress run (-vice-test underworld; "underworld-raw" turns the collision gate and the fallen-body net off
/// to show the failures they stop). In-process server + 1 client; the server-side director runs one beat per cause:
///   tp_sweep      teleports the player across the whole map (cell borders, out of the lab, off the map, mid-air)
///   fast_car      a free car at 55 m/s (200 km/h) along an avenue, through cell loads and off the loaded area
///   edge_cars     6 cars driving out of the loaded area (the lab's z = 302 row)
///   mass_promote  every traffic row within 150 m promoted at once
///   row_contact   the player dropped onto moving traffic-row roofs and into their path (kinematic push / launch)
/// Per beat: under_world invariant failures, fallen-body recoveries, gate freezes, max character / car speed.
/// Writes one JSON line (ViceArgs.Out) and quits. Runner: tools/underworld.sh.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(TrafficSystem))]
public partial class UnderWorldScenarioSystem : SystemBase
{
    public static bool Active => ViceArgs.Test == "underworld" || ViceArgs.Test == "underworld-raw";
    public static bool GateOff => ViceArgs.Test == "underworld-raw";
    public static bool NetOff => ViceArgs.Test == "underworld-raw";

    [NoAutoStaticsCleanup]
    static readonly string[] k_Beats = { "tp_sweep", "fast_car", "edge_cars", "mass_promote", "row_contact" };
    const float BeatSeconds = 24f;

    struct Res { public int UnderWorld, Recovered, Freezes; public float MaxChar, MaxCar; public string Note; }

    float m_Start = -1;
    int m_Beat = -1, m_Step;
    float m_BeatT0;
    bool m_Done;
    int m_Uw0, m_Rec0, m_Frz0;
    Res m_Cur;
    readonly List<(string name, Res r)> m_Results = new();
    readonly List<Entity> m_Spawned = new();
    Unity.Mathematics.Random m_Rng = new(12345);
    float3 m_PrevPlayer; bool m_HavePrev;

    protected override void OnCreate()
    {
        if (!Active) { Enabled = false; return; }
        RequireForUpdate<GameReady>();
        RequireForUpdate<GamePrefabs>();
    }

    static int UnderWorldCount() => ViceRun.FailureKinds.TryGetValue("under_world", out var c) ? c : 0;

    protected override void OnUpdate()
    {
        if (m_Done) return;
        var em = EntityManager;
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        if (!nt.ServerTick.IsValid) return;
        uint tick = nt.ServerTick.TickIndexForValidTick;
        if (m_Start < 0) m_Start = UnityEngine.Time.realtimeSinceStartup;
        float t = UnityEngine.Time.realtimeSinceStartup - m_Start - ViceArgs.Warmup;
        if (t < 0) return;
        Entity player = Entity.Null;
        foreach (var (_, e) in SystemAPI.Query<RefRO<PlayerTag>>().WithEntityAccess()) player = e;
        if (player == Entity.Null) return;

        int beat = (int)(t / BeatSeconds);
        if (beat != m_Beat)
        {
            if (m_Beat >= 0) EndBeat(em);
            if (beat >= k_Beats.Length) { Finish(); return; }
            m_Beat = beat; m_Step = 0; m_BeatT0 = t;
            m_Cur = default; m_Cur.Note = "";
            m_Uw0 = UnderWorldCount(); m_Rec0 = FallenBodySystem.Recovered; m_Frz0 = CollisionGateSystem.Freezes;
            m_HavePrev = false;
            Debug.Log($"[Vice] UNDERWORLD beat {k_Beats[beat]}");
        }
        float bt = t - m_BeatT0;
        switch (k_Beats[m_Beat])
        {
            case "tp_sweep":
            {   // one hop per second: random spots over the map, every 4th off the loaded area or off the map, some mid-air
                int hop = (int)bt;
                if (hop >= m_Step && hop < 22)
                {
                    m_Step = hop + 1;
                    float3 to = new(m_Rng.NextFloat(-950f, 950f), m_Rng.NextFloat(0.3f, 25f), m_Rng.NextFloat(-950f, 950f));
                    if (hop % 4 == 1) to.xz = new float2(m_Rng.NextFloat(-60f, 60f), 302f);   // the lab's z = 302 row
                    if (hop % 4 == 3) to.xz = new float2(1060f, m_Rng.NextFloat(-200f, 200f));   // off the map
                    if (hop % 6 == 5) to.y = -0.5f;   // inside / under the ground slab
                    Place(em, player, to);
                }
                break;
            }
            case "fast_car":
            {
                if (m_Step == 0)
                {   // an avenue lane (x line 3 = 0, lane centre 6 m) heading +z from the south edge, 55 m/s; the player rides along
                    var c = SpawnCar(em, new float3(6f, Lanes.CarRide + 0.2f, -700f), new float3(0, 0, 55f), tick);
                    Place(em, player, new float3(-8f, 0.5f, -700f));
                    m_Step = 1;
                }
                foreach (var c in m_Spawned)
                {   // keep it at 200 km/h (no driver: hold the throttle by hand) until the map's end
                    if (!em.Exists(c)) continue;
                    var v = em.GetComponentData<PhysicsVelocity>(c);
                    var p = em.GetComponentData<LocalTransform>(c).Position;
                    if (p.z < 900f && math.length(v.Linear.xz) > 5f) { v.Linear.xz = math.normalizesafe(v.Linear.xz) * 55f; em.SetComponentData(c, v); }
                    var pp = em.GetComponentData<LocalTransform>(player); pp.Position = new float3(p.x - 14f, pp.Position.y, p.z); em.SetComponentData(player, pp);   // the viewer follows (client streaming)
                }
                break;
            }
            case "edge_cars":
            {
                if (m_Step == 0)
                {
                    for (int i = 0; i < 6; i++) SpawnCar(em, new float3(-40f + 14f * i, Lanes.CarRide + 0.2f, 285f), new float3(0, 0, 12f), tick);
                    Place(em, player, new float3(0f, 0.5f, 150f));
                    m_Step = 1;
                }
                break;
            }
            case "mass_promote":
            {
                if (m_Step == 0)
                {
                    Place(em, player, new float3(10f, 0.45f, 20f));
                    m_Step = 1;
                }
                else if (m_Step == 1 && bt > 2f)
                {
                    var traffic = World.GetExistingSystemManaged<TrafficSystem>();
                    int n = 0;
                    if (traffic?.Sim != null)
                    {
                        var pp = em.GetComponentData<LocalTransform>(player).Position;
                        for (int i = 0; i < traffic.Sim.Rows.Length; i++)
                        {
                            if (traffic.Sim.Rows[i].Lane < 0) continue;
                            LaneMath.Pose(ref TrafficGraph.Blob.Value, traffic.Sim.Rows[i].Lane, traffic.Sim.Rows[i].S, out var rp, out _);
                            if (math.distance(rp.xz, pp.xz) > 150f) continue;
                            if (traffic.Promoter.Force(i) != Entity.Null) n++;
                        }
                    }
                    m_Cur.Note = $"forced {n}";
                    m_Step = 2;
                }
                break;
            }
            case "row_contact":
            {   // every 1.5 s: onto the roof of the nearest moving row with a body, or 6 m in front of one, at ground level
                int hop = (int)(bt / 1.5f);
                if (hop >= m_Step && hop < 15)
                {
                    m_Step = hop + 1;
                    if (hop == 0) { Place(em, player, new float3(0f, 0.5f, -8f)); break; }   // a junction near the centre
                    var pp = em.GetComponentData<LocalTransform>(player).Position;
                    Entity best = Entity.Null; float bd = 150f; float3 bp = 0; float3 bf = 0; int nb = 0;
                    foreach (var (row, xf, v, e) in SystemAPI.Query<RefRO<TrafficRow>, RefRO<LocalTransform>, RefRO<PhysicsVelocity>>().WithAll<LaneBody>().WithEntityAccess())
                    {
                        nb++;
                        if (math.length(v.ValueRO.Linear) < 1f) continue;
                        float d = math.distance(xf.ValueRO.Position.xz, pp.xz);
                        if (d < bd) { bd = d; best = e; bp = xf.ValueRO.Position; bf = math.normalizesafe(v.ValueRO.Linear); }
                    }
                    if (best == Entity.Null) { m_Cur.Note += $"norow({nb}) "; break; }
                    var to = hop % 2 == 1 ? bp + new float3(0, 1.55f, 0) : new float3(bp.x, 0.3f, bp.z) + bf * 6f;
                    Place(em, player, to);
                }
                break;
            }
        }

        // speeds (server): characters not in a car; cars
        foreach (var (kb, ctl, xf) in SystemAPI.Query<RefRO<KinematicCharacterBody>, RefRO<ThirdPersonCharacterControl>, RefRO<LocalTransform>>())
            if (ctl.ValueRO.Seated == 0) m_Cur.MaxChar = math.max(m_Cur.MaxChar, math.length(kb.ValueRO.RelativeVelocity));
        foreach (var v in SystemAPI.Query<RefRO<PhysicsVelocity>>().WithAll<ViceCar>())
            m_Cur.MaxCar = math.max(m_Cur.MaxCar, math.length(v.ValueRO.Linear));
    }

    void Place(EntityManager em, Entity player, float3 to)
    {
        var xf = em.GetComponentData<LocalTransform>(player); xf.Position = to; em.SetComponentData(player, xf);
        var kb = em.GetComponentData<KinematicCharacterBody>(player); kb.RelativeVelocity = 0; kb.ParentEntity = Entity.Null; kb.IsGrounded = false; em.SetComponentData(player, kb);
    }

    Entity SpawnCar(EntityManager em, float3 p, float3 vel, uint tick)
    {
        var prefabs = SystemAPI.GetSingleton<GamePrefabs>();
        var c = em.Instantiate(prefabs.Car);
        em.SetComponentData(c, LocalTransform.FromPositionRotation(p, quaternion.LookRotationSafe(math.normalizesafe(vel, new float3(0, 0, 1)), math.up())));
        em.SetComponentData(c, new PhysicsVelocity { Linear = vel });
        em.SetComponentData(c, new ViceCar { Kind = 1, Color = (byte)(tick % 6) });
        em.SetComponentData(c, new GhostOwner { NetworkId = -1 });
        em.AddComponentData(c, new CarCalm());
        EventLog.Write(World, tick, c, "spawn_car", "underworld");
        m_Spawned.Add(c);
        return c;
    }

    void EndBeat(EntityManager em)
    {
        m_Cur.UnderWorld = UnderWorldCount() - m_Uw0;
        m_Cur.Recovered = FallenBodySystem.Recovered - m_Rec0;
        m_Cur.Freezes = CollisionGateSystem.Freezes - m_Frz0;
        m_Results.Add((k_Beats[m_Beat], m_Cur));
        Debug.Log($"[Vice] UNDERWORLD {k_Beats[m_Beat]} uw={m_Cur.UnderWorld} rec={m_Cur.Recovered} frz={m_Cur.Freezes} maxChar={m_Cur.MaxChar:0.0} maxCar={m_Cur.MaxCar:0.0} {m_Cur.Note} last={FallenBodySystem.Last}");
        foreach (var c in m_Spawned) if (em.Exists(c)) em.DestroyEntity(c);
        m_Spawned.Clear();
    }

    void Finish()
    {
        m_Done = true;
        var ci = CultureInfo.InvariantCulture;
        bool ok = true;
        var sb = new System.Text.StringBuilder($"{{\"test\":\"{ViceArgs.Test}\",\"lab\":{ViceArgs.Lab.ToString("0", ci)},\"beats\":[");
        for (int i = 0; i < m_Results.Count; i++)
        {
            var (n, r) = m_Results[i];
            bool pass = r.UnderWorld == 0 && r.MaxChar < 60f;
            ok &= pass;
            sb.Append(i > 0 ? "," : "").Append($"{{\"name\":\"{n}\",\"ok\":{(pass ? "true" : "false")},\"underWorld\":{r.UnderWorld},\"recovered\":{r.Recovered},\"freezes\":{r.Freezes},\"maxCharSpeed\":{r.MaxChar.ToString("0.0", ci)},\"maxCarSpeed\":{r.MaxCar.ToString("0.0", ci)},\"note\":\"{r.Note.Trim()}\"}}");
        }
        sb.Append($"],\"invariants\":{ViceRun.InvariantFailures},\"result\":\"{(ok ? "pass" : "fail")}\"}}");
        var json = sb.ToString();
        Debug.Log("[Vice] UNDERWORLD " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ViceArgs.Out))); File.WriteAllText(ViceArgs.Out, json); }
        ViceRun.Quit(ok ? 0 : 1);
    }
}
