using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;

/// Real level: the nearest rows to any player become Vice Car ghosts (owner-predicted, no owner) driven by an
/// autopilot that follows the row's lane and the row's IDM acceleration (so lights, give-way and leaders still come
/// from the row sim). While promoted, the row mirrors the car (projection onto its lane every row step). Demotion
/// writes the car's lane position, speed and lateral offset back into the row; the lateral offset decays over ~1 s, so
/// the displayed car does not jump.
public sealed class Promoter
{
    public int Budget = 40, KeepRank = 48;
    public float PromoteRadius = 150f, DemoteRadius = 180f;
    public const float HalfLen = 2.2f, RideY = 0.86f;

    readonly TrafficSim sim;
    readonly EntityManager em;
    readonly Entity carPrefab;
    public readonly Dictionary<int, Entity> Cars = new();
    public readonly List<float3> Focus = new();   // player positions (Select)
    float3 PlayerPos;

    // metrics
    public int Promotions, Demotions;
    public readonly List<float> PromoteJump = new(), PromoteDv = new(), DemoteJump = new(), DemoteDv = new(), DemoteLat = new();
    public float TrackLatSum, TrackLatMax; public int TrackLatN, TrackOff, SpawnOverlaps; public string WorstTrack = "";
    public readonly Dictionary<int, float> PromotedAt = new();
    public readonly Dictionary<int, string> Hist = new();
    public int RedRuns, Clearance;
    readonly List<(int row, float3 expect, float v, int ticks)> pending = new();

    public Promoter(TrafficSim sim, EntityManager em, Entity carPrefab) { this.sim = sim; this.em = em; this.carPrefab = carPrefab; }

    float Nearest(float3 p) { float n = float.MaxValue; foreach (var f in Focus) n = math.min(n, math.distance(f.xz, p.xz)); return n; }

    ref LaneGraph G => ref sim.Graph.Value;

    static float3 Left(float3 t) => new float3(-t.z, 0, t.x);

    // ------------------------------------------------------------------ 1 Hz: who is promoted
    public void Select()
    {
        var rows = sim.Rows; var pos = sim.Pos;
        var cand = new List<(float d, int i)>();
        for (int i = 0; i < rows.Length; i++)
        {
            if (rows[i].Lane < 0) continue;
            float d = Nearest(pos[i]);
            if (d < DemoteRadius) cand.Add((d, i));
        }
        cand.Sort((a, b) => a.d.CompareTo(b.d));
        var rank = new Dictionary<int, int>();
        for (int k = 0; k < cand.Count; k++) rank[cand[k].i] = k;
        // demote: out of rank or range (never the player)
        var drop = new List<int>();
        foreach (var kv in Cars)
            if ((!rank.TryGetValue(kv.Key, out int rk) || rk >= KeepRank)) drop.Add(kv.Key);
        foreach (var r in drop)
        {
            if (!em.Exists(Cars[r])) { Cars.Remove(r); var rr = sim.Rows[r]; rr.Flags &= unchecked((byte)~RowFlags.Promoted); sim.Rows[r] = rr; continue; }
            // a car that left its lane (crash, spin) stays physical until it is back on the lane, or is far out of sight
            if (OnLane(r)) Demote(r);
            else if (Nearest(em.GetComponentData<LocalTransform>(Cars[r]).Position) > FarRadius) { Demote(r, far: true); FarDemotes++; }
            else Held++;
        }
        for (int k = 0; k < cand.Count && Cars.Count < Budget; k++)
            if (cand[k].d < PromoteRadius && !Cars.ContainsKey(cand[k].i) && CanPromote(cand[k].i)) Promote(cand[k].i);
    }

    /// Promote only on road lanes (not mid-turn inside a junction) and never into another physics car's box.
    bool CanPromote(int i)
    {
        var r = sim.Rows[i];
        if (G.Lanes[r.Lane].Junction >= 0) return false;
        LaneMath.Pose(ref G, r.Lane, r.S, out var p, out var t);
        float3 center = p + Left(t) * r.LatOff - t * HalfLen;
        foreach (var other in Cars.Values)
        {
            var d = em.GetComponentData<LocalTransform>(other).Position - center;
            if (math.abs(math.dot(d, t)) < 5.5f && math.abs(math.dot(d, Left(t))) < 2.3f) { SpawnOverlaps++; return false; }
        }
        return true;
    }

    /// Contact promotion (a car hit this row's dummy body): always, wherever the row is.
    public Entity Force(int i) { if (Cars.TryGetValue(i, out var e)) return e; if (sim.Rows[i].Lane < 0) return Entity.Null; Promote(i); return Cars[i]; }

    /// #15: a gun hit a parked row's dummy: a real car takes its place on the spot (no autopilot: it leaves traffic like a
    /// car a player takes, the row respawns far away) so bullets and blasts can wreck it. Null when the row is not parked.
    public Entity Unpark(int i, uint seed)
    {
        var r = sim.Rows[i];
        if (r.Lane >= 0 || r.Spot < 0 || Cars.ContainsKey(i)) return Entity.Null;
        ref var sp = ref G.Parking[r.Spot];
        var e = em.Instantiate(carPrefab);
        em.SetComponentData(e, LocalTransform.FromPositionRotation(new float3(sp.Pos.x, RideY, sp.Pos.z), quaternion.RotateY(math.radians(sp.Yaw))));
        em.SetComponentData(e, new PhysicsVelocity());
        em.SetComponentData(e, new ViceCar { Kind = 1, Color = VisualAssets.CarColor(r.Id) });
        em.SetComponentData(e, new Unity.Netcode.GhostOwner { NetworkId = -1 });
        em.AddComponentData(e, new CarCalm());
        sim.SpotTaken[r.Spot] = 0; r.Spot = -1; sim.Rows[i] = r;
        Cars[i] = e;
        Release(i, seed); Released--; Unparked++;
        return e;
    }
    public int Unparked;

    /// A player took this car: it leaves traffic for good; its row respawns on a free spot far from players.
    public void Release(int i, uint seed)
    {
        if (!Cars.Remove(i)) return;
        var r = sim.Rows[i];
        r.Flags &= unchecked((byte)~RowFlags.Promoted);
        ref var g = ref G;
        var rnd = new Unity.Mathematics.Random(seed | 1u);
        for (int t = 0; t < 64; t++)
        {
            int lane = rnd.NextInt(0, g.Lanes.Length);
            if (g.Lanes[lane].Junction >= 0 || g.Lanes[lane].Length < 30f) continue;
            float s = rnd.NextFloat(10f, g.Lanes[lane].Length - 10f);
            LaneMath.Pose(ref g, lane, s, out var p, out _);
            if (Nearest(p) < 250f) continue;
            r.Lane = lane; r.S = s; r.V = 0; r.A = 0; r.LatOff = 0; r.Wait = 0; r.Spot = -1;
            r.Next = RowRng.PickNext(ref g, lane, ref r.Rng);
            break;
        }
        sim.Rows[i] = r;
        Released++;
    }
    public int Released;

    void Promote(int i)
    {
        var r = sim.Rows[i];
        LaneMath.Pose(ref G, r.Lane, r.S, out var p, out var t);
        float3 front = p + Left(t) * r.LatOff;              // what the row shows now (front bumper on the lane)
        float3 center = front - t * HalfLen; center.y = RideY;
        var rot = quaternion.LookRotationSafe(t, math.up());
        if (r.Spot >= 0) { sim.SpotTaken[r.Spot] = 0; r.Spot = -1; } // promoted cars do not park (row-only behaviour)
        var e = em.Instantiate(carPrefab);
        em.SetComponentData(e, LocalTransform.FromPositionRotation(center, rot));
        em.SetComponentData(e, new PhysicsVelocity { Linear = t * r.V });
        em.SetComponentData(e, new ViceCar { Kind = 1, Color = VisualAssets.CarColor(r.Id) });
        em.SetComponentData(e, new Unity.Netcode.GhostOwner { NetworkId = -1 }); // owner-predicted ghost with no owner
        em.AddComponentData(e, new CarCalm());
        em.AddComponentData(e, new AutoPilot { Row = i });
        Cars[i] = e; PromotedAt[i] = sim.Time; Hist[r.Id] = $"{r.Lane}{G.Lanes[r.Lane].Turn.ToString()[0]} s{r.S:F0}";
        r.Flags |= RowFlags.Promoted;
        sim.Rows[i] = r;
        Promotions++;
    }

    public float FarRadius = 450f;
    public int FarDemotes, Held;

    bool OnLane(int i)
    {
        var e = Cars[i];
        var xf = em.GetComponentData<LocalTransform>(e);
        var r = sim.Rows[i];
        float3 front = xf.Position + math.rotate(xf.Rotation, new float3(0, 0, 1)) * HalfLen;
        float s = LaneMath.Project(ref G, r.Lane, front, out float lat);
        LaneMath.Pose(ref G, r.Lane, s, out var p, out _);
        bool clampedAtEnd = s >= G.Lanes[r.Lane].Length - 0.05f && math.distance(p.xz, front.xz) > math.abs(lat) + 0.5f;
        return math.abs(lat) < 2.5f && !clampedAtEnd;
    }

    void Demote(int i, bool far = false)
    {
        var e = Cars[i];
        var xf = em.GetComponentData<LocalTransform>(e);
        var vel = em.GetComponentData<PhysicsVelocity>(e).Linear;
        var r = sim.Rows[i];
        float3 fwd = math.rotate(xf.Rotation, new float3(0, 0, 1));
        float3 front = xf.Position + fwd * HalfLen;
        Mirror(ref r, front, vel);
        LaneMath.Pose(ref G, r.Lane, r.S, out var p, out var t);
        float3 shown = p + Left(t) * r.LatOff;
        if (far) { r.LatOff = 0; } // out of every client's view: snap to the lane
        else
        {
            DemoteJump.Add(math.distance(shown.xz, front.xz));
            DemoteDv.Add(math.abs(math.length(vel.xz) - r.V));
            DemoteLat.Add(math.abs(r.LatOff));
        }
        r.Flags &= unchecked((byte)~RowFlags.Promoted);
        sim.Rows[i] = r;
        if (em.Exists(e)) em.DestroyEntity(e);
        Cars.Remove(i);
        Demotions++;
    }

    /// Row <- car: lane position of the front bumper, speed along the lane, lateral offset. Crosses into Next when the
    /// front is past the lane end (red-light and junction bookkeeping like the row sim).
    void Mirror(ref Row r, float3 front, float3 vel, in AutoPilot ap = default)
    {
        float s = LaneMath.Project(ref G, r.Lane, front, out float lat);
        float len = G.Lanes[r.Lane].Length;
        if (s >= len - 0.05f && r.Next >= 0)
        {
            float sn = LaneMath.Project(ref G, r.Next, front, out float latn);
            if (sn > 0.05f || math.distance(front.xz, LaneStart(r.Next).xz) < 1.0f)
            {
                ref var cur = ref G.Lanes[r.Lane];
                ref var N = ref G.Lanes[r.Next];
                if (N.Junction >= 0 && cur.Junction != N.Junction && N.Group >= 0
                    && LaneMath.LightAt(ref G, N.Group, sim.Time, out _, out float el) == SignalLight.Red)
                { if (el < LaneMath.ClearanceS && N.Turn != TurnType.Straight) Clearance++; else RedRuns++; }
                if (N.Junction >= 0 && cur.Junction != N.Junction) sim.LastEntry[N.Junction] = sim.Time;
                if (Hist.TryGetValue(r.Id, out var hs)) { hs += $" > {r.Next}{G.Lanes[r.Next].Turn.ToString()[0]}@{sim.Time:F1}"; Hist[r.Id] = hs.Length > 90 ? "…" + hs.Substring(hs.Length - 90) : hs; }
                r.Lane = r.Next; s = sn; lat = latn; r.Spot = -1;
                r.Next = PickFor(r.Lane, ref r.Rng, ap);
            }
        }
        LaneMath.Pose(ref G, r.Lane, s, out _, out var t);
        r.S = s; r.V = math.max(0f, math.dot(vel, t)); r.LatOff = lat;
        r.Wait = r.V < 0.3f ? r.Wait : 0f;
    }

    float3 LaneStart(int lane) => G.Pts[G.Lanes[lane].Pt0];

    /// Next lane at a junction: random (lanes), toward the goal (to, chase) or away from it (flee). Life driver orders.
    int PickFor(int lane, ref uint rng, in AutoPilot ap)
    {
        if (ap.Order != 1 && ap.Order != 2 && ap.Order != 3) return RowRng.PickNext(ref G, lane, ref rng);
        ref var l = ref G.Lanes[lane];
        if (l.SuccN <= 1) return RowRng.PickNext(ref G, lane, ref rng);
        int best = -1; float bestS = float.NegativeInfinity;
        for (int i = 0; i < l.SuccN; i++)
        {
            var sc = G.Succs[l.Succ0 + i];
            if (sc.Turn == TurnType.UTurn) continue;
            // score by where the lane after the turn ends
            ref var nl = ref G.Lanes[sc.Lane];
            float3 end = G.Pts[nl.Pt0 + nl.PtN - 1];
            float d = math.distance(end.xz, ap.Goal.xz);
            float score = ap.Order == 2 ? d : -d;
            if (score > bestS) { bestS = score; best = sc.Lane; }
        }
        return best >= 0 ? best : RowRng.PickNext(ref G, lane, ref rng);
    }

    // ------------------------------------------------------------------ every row step: row <- car
    public void MirrorAll()
    {
        foreach (var kv in Cars)
        {
            if (!em.Exists(kv.Value)) continue;
            var xf = em.GetComponentData<LocalTransform>(kv.Value);
            var vel = em.GetComponentData<PhysicsVelocity>(kv.Value).Linear;
            var r = sim.Rows[kv.Key];
            float3 fwd = math.rotate(xf.Rotation, new float3(0, 0, 1));
            Mirror(ref r, xf.Position + fwd * HalfLen, vel, em.HasComponent<AutoPilot>(kv.Value) ? em.GetComponentData<AutoPilot>(kv.Value) : default);
            float a = math.abs(r.LatOff);
            TrackLatSum += a; TrackLatN++;
            if (a > 1.5f) TrackOff++;
            if (a > TrackLatMax)
            {
                TrackLatMax = a;
                float up = math.rotate(xf.Rotation, math.up()).y;
                WorstTrack = $"row {kv.Key} lane {r.Lane} (junction {G.Lanes[r.Lane].Junction}, turn {G.Lanes[r.Lane].Turn}) s {r.S:F1}/{G.Lanes[r.Lane].Length:F0} lat {r.LatOff:F1} v {r.V:F1} up {up:F2} promoted {(sim.Time - PromotedAt[kv.Key]):F1} s ago, lanes {Hist[r.Id]}";
            }
            sim.Rows[kv.Key] = r;
        }
    }

    // ------------------------------------------------------------------ every tick: autopilot (pure pursuit + speed P)
    public void Drive(float dt)
    {
        var h = VehicleHandling.ArcadeSedan;
        foreach (var kv in Cars)
        {
            var e = kv.Value;
            if (!em.Exists(e) || !em.HasComponent<AutoPilot>(e)) continue;
            var r = sim.Rows[kv.Key];
            var ap = em.GetComponentData<AutoPilot>(e);
            var xf = em.GetComponentData<LocalTransform>(e);
            var vel = em.GetComponentData<PhysicsVelocity>(e).Linear;
            float3 fwd = math.rotate(xf.Rotation, new float3(0, 0, 1));
            float3 right = math.rotate(xf.Rotation, new float3(1, 0, 0));
            float speed = math.dot(vel, fwd);
            float3 rear = xf.Position - fwd * 1.35f;                 // rear axle
            float ld = 4f + 0.5f * math.abs(speed);
            float sAhead = r.S - HalfLen - 1.35f + ld;               // row S is the front bumper
            int lane = r.Lane;
            if (sAhead > G.Lanes[lane].Length && r.Next >= 0) { sAhead -= G.Lanes[lane].Length; lane = r.Next; }
            LaneMath.Pose(ref G, lane, sAhead, out var target, out var tdir);
            if (ap.Order == 4) target += new float3(tdir.z, 0, -tdir.x) * 2.6f;       // pull over: aim 2.6 m right of the lane
            float3 d = target - rear;
            float x = math.dot(d, right), z = math.max(0.5f, math.dot(d, fwd));
            float curv = 2f * x / (x * x + z * z);
            float wheelbase = h.WheelZFront - h.WheelZRear;
            float steerRad = math.atan(curv * wheelbase);
            float maxRad = math.abs(VehicleSteerFilterSystem.SteerRadians(h, 1f, math.abs(speed)));
            float steer = math.clamp(steerRad / math.max(maxRad, 1e-3f), -1f, 1f);
            // speed: the row's IDM acceleration (leaders, stop lines, peds) turned into a target speed
            float vT = math.max(0f, r.V + r.A * 0.4f);
            // Life driver orders: stop, pull over (slow until at the kerb), hurry (flee, chase, to + fast)
            if (ap.Order == 5) vT = 0f;
            else if (ap.Order == 4) vT = math.abs(r.LatOff) < 2.2f ? math.min(vT, 4f) : 0f;
            else if (ap.Fast != 0 && (ap.Order == 1 || ap.Order == 2 || ap.Order == 3)) vT = math.min(vT * 1.5f + 1f, 17f);
            if (ap.Order == 1 && math.distance(xf.Position.xz, ap.Goal.xz) < 30f) vT = math.min(vT, 2f + 0.4f * math.distance(xf.Position.xz, ap.Goal.xz) - 4f);
            vT = math.max(vT, 0f);
            float err = vT - speed;
            float throttle = math.saturate(err * 0.6f + (vT > 0.5f ? 0.08f : 0f));
            float brake = math.saturate(-err * 0.5f + (r.A < -3f ? 0.3f : 0f));
            if (vT < 0.2f && speed < 0.6f) { throttle = 0f; brake = 1f; }
            em.SetComponentData(e, new VehicleInput { Throttle = throttle, Brake = brake, Steer = steer });
        }
    }

    /// After each physics tick: promotion error = physics car vs the row's own kinematic path one tick later.
    public void AfterPhysics(float dt)
    {
        for (int k = pending.Count - 1; k >= 0; k--)
        {
            var (row, expect, v, ticks) = pending[k];
            if (!Cars.TryGetValue(row, out var e)) { pending.RemoveAt(k); continue; }
            var xf = em.GetComponentData<LocalTransform>(e);
            var vel = em.GetComponentData<PhysicsVelocity>(e).Linear;
            float3 fwd = math.rotate(xf.Rotation, new float3(0, 0, 1));
            float3 exp = expect + fwd * v * dt;
            PromoteJump.Add(math.distance(exp.xz, xf.Position.xz));
            PromoteDv.Add(math.abs(math.length(vel.xz) - v));
            pending.RemoveAt(k);
        }
    }

    public void DemoteAll() { foreach (var k in new List<int>(Cars.Keys)) Demote(k, far: !OnLane(k)); }
}
