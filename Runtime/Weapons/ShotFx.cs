using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Client: shot FX from the replicated (or, for the owner, predicted) shot counter: tracer, muzzle and impact for hitscan
/// shots (local ray with the same seeded spread), a flying grenade that sweeps the client world and explodes (Synty
/// POLYGON Particle FX prefabs), camera recoil for the local player and shake near explosions. Visual only: the server's
/// hits and blasts are what count.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class ShotFxSystem : SystemBase
{
    class Nade { public GameObject Go; public float3 Origin, Vel, Prev; public float T; public Entity Shooter; }
    readonly List<Nade> m_Nades = new();
    readonly List<(LineRenderer lr, float until)> m_Tracers = new();
    GameObject m_Muzzle, m_Impact, m_Boom;
    UnityEngine.Material m_TracerMat, m_NadeMat;
    NativeList<Unity.Physics.RaycastHit> m_Hits;
    [AutoStaticsCleanup]
    public static int Tracers, Booms;

    protected override void OnCreate()
    {
        m_Hits = new NativeList<Unity.Physics.RaycastHit>(16, Allocator.Persistent);
        RequireForUpdate<PhysicsWorldSingleton>();
    }

    protected override void OnDestroy()
    {
        m_Hits.Dispose();
        foreach (var n in m_Nades) if (n.Go) Object.Destroy(n.Go);
        foreach (var t in m_Tracers) if (t.lr) Object.Destroy(t.lr.gameObject);
    }

    SoundSystem m_Sound;
    readonly Dictionary<Entity, (uint shot, float at)> m_Voiced = new();   // last shot index voiced per gun: a rollback re-predicting it is not a second report
    SoundSystem Sound => m_Sound ??= World.GetExistingSystemManaged<SoundSystem>();

    void Load()
    {
        if (m_TracerMat != null) return;
        m_Muzzle = Resources.Load<GameObject>("FX_Gunshot_Heavy_Single_Tracers_01");
        m_Impact = Resources.Load<GameObject>("FX_Impact_Dirt_01");
        m_Boom = Resources.Load<GameObject>("FX_Grenade_Explosive_01");
        m_TracerMat = ViceMats.Particles(new Color(1f, 0.85f, 0.4f, 1f));   // material assets: code-found shaders may be stripped from a build
        m_NadeMat = ViceMats.Lit(new Color(0.15f, 0.2f, 0.12f));
    }

    static void Spawn(GameObject prefab, float3 pos, quaternion rot, float life)
    {
        if (prefab == null || !VisualAssets.CanRender) return;
        var go = Object.Instantiate(prefab, pos, rot);
        Object.Destroy(go, life);
    }

    protected override void OnUpdate()
    {
        Load();
        var em = EntityManager;
        var cw = SystemAPI.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
        float dt = SystemAPI.Time.DeltaTime;
        float now = (float)SystemAPI.Time.ElapsedTime;
        Dependency.Complete();

        foreach (var (gun, fx, xf, e) in SystemAPI.Query<RefRO<Gun>, RefRW<GunFx>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            var g = gun.ValueRO;
            ref var f = ref fx.ValueRW;
            if (f.Init == 0) { f.Init = 1; f.Shown = g.Shots; f.Boom = g.BoomSeq; continue; }      // joined late: old shots are not news
            if (f.Boom != g.BoomSeq)
            {   // the server's grenade impact: the blast plays there, this shooter's oldest copy in flight retires
                f.Boom = g.BoomSeq;
                Blast(g.BoomPos);
                for (int i = 0; i < m_Nades.Count; i++) if (m_Nades[i].Shooter == e) { if (m_Nades[i].Go) Object.Destroy(m_Nades[i].Go); m_Nades.RemoveAt(i); break; }
            }
            if (g.Shots < f.Shown) { f.Shown = g.Shots; continue; }               // a rolled-back prediction
            if (g.Shots == f.Shown) continue;
            if (g.LastShotTick == f.LastTick) { f.Shown = g.Shots; continue; }   // the same shot predicted again after a rollback
            f.LastTick = g.LastShotTick;
            uint first = math.max(f.Shown + 1, g.Shots > 2 ? g.Shots - 2 : 1);
            f.Shown = g.Shots;
            bool local = em.HasComponent<GhostOwnerIsLocal>(e) && em.IsComponentEnabled<GhostOwnerIsLocal>(e);
            var d = GunDefs.Get(g.ShotSlot);
            float3 pos = xf.ValueRO.Position;
            float speed = em.HasComponent<Unity.CharacterController.KinematicCharacterBody>(e) ? math.length(em.GetComponentData<Unity.CharacterController.KinematicCharacterBody>(e).RelativeVelocity.xz) : 0f;
            float3 eye = GunDefs.Eye(pos, g.AimYaw, g.View, g.Aiming != 0, g.Crouched != 0, g.Side);
            float3 aim = GunDefs.Dir(g.AimYaw, g.AimPitch);
            float3 muzzle = f.HasMuzzle != 0 && math.distancesq(f.Muzzle, pos) < 9f ? f.Muzzle : eye + aim * 0.5f - new float3(0, 0.25f, 0);
            int seed = em.HasComponent<GhostOwner>(e) ? em.GetComponentData<GhostOwner>(e).NetworkId : e.Index;
            for (uint s = first; s <= g.Shots; s++)
            {
                if (local) ViceCamera.Kick(d.RecoilPitch);
                if (g.ShotSlot != GunSlot.Grenade && g.ShotSlot != GunSlot.Fists && NewReport(e, s, now))   // a thrown grenade: no report
                    Sound?.Cue(g.ShotSlot == GunSlot.Rifle ? SoundCue.Rifle : g.ShotSlot == GunSlot.Launcher ? SoundCue.Launcher : SoundCue.Pistol, muzzle);
                if (g.ShotSlot != GunSlot.Grenade) Spawn(m_Muzzle, muzzle, quaternion.LookRotationSafe(aim, math.up()), 0.5f);   // a thrown grenade: no flash
                if (d.ProjectileSpeed > 0)
                {
                    GunDefs.Launch(eye, aim, d, out var o, out var v);
                    var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    Object.Destroy(go.GetComponent<UnityEngine.Collider>());
                    go.transform.localScale = Vector3.one * 0.14f;
                    go.GetComponent<MeshRenderer>().sharedMaterial = m_NadeMat;
                    m_Nades.Add(new Nade { Go = go, Origin = o, Vel = v, Prev = o, Shooter = e });
                    continue;
                }
                float3 dir = GunDefs.Spread(aim, GunDefs.Cone(d, g.Aiming != 0, speed), s, seed);
                float3 end = eye + dir * d.Range;
                Entity ownCar = em.HasComponent<PlayerSeat>(e) ? em.GetComponentData<PlayerSeat>(e).Car : Entity.Null;   // drive-by: as the server (Sol slice-7)
                bool hit = Nearest(cw, eye, end, e, out var h, ownCar);
                if (hit) end = h.Position;
                Tracer(muzzle, end, now);
                if (hit) Spawn(m_Impact, end, quaternion.LookRotationSafe(h.SurfaceNormal, math.up()), 1f);
            }
        }

        // grenades in flight
        for (int i = m_Nades.Count - 1; i >= 0; i--)
        {
            var n = m_Nades[i];
            n.T += dt;
            float3 p = GunDefs.Ballistic(n.Origin, n.Vel, n.T);
            bool boom = n.T * 60f >= GunDefs.FuseTicks;
            float3 at = p;
            m_Hits.Clear();
            if (cw.CastRay(new RaycastInput { Start = n.Prev, End = p, Filter = new CollisionFilter { BelongsTo = ~0u, CollidesWith = Layers.Static | Layers.Capsule | Layers.Car | Layers.Dummy } }, ref m_Hits))
            {
                float best = 2f;
                foreach (var h in m_Hits) if (h.Entity != n.Shooter && h.Fraction < best) { best = h.Fraction; at = h.Position + h.SurfaceNormal * 0.15f; }
                if (best <= 1f) boom = true;
            }
            n.Prev = p;
            if (n.Go) n.Go.transform.position = p;
            if (!boom) continue;
            // the local copy hit something: hide it; the blast comes from the server's impact (BoomSeq), or after 1 s here
            if (n.Go) { n.Go.SetActive(false); }
            if (n.T * 60f < GunDefs.FuseTicks + 60) continue;
            if (n.Go) Object.Destroy(n.Go);
            m_Nades.RemoveAt(i);
        }

        // tracers fade
        for (int i = m_Tracers.Count - 1; i >= 0; i--)
        {
            if (m_Tracers[i].until > now) continue;
            m_Tracers[i].lr.gameObject.SetActive(false);
        }
    }

    /// Shot <paramref name="s"/> of gun <paramref name="e"/> is voiced once: a rollback that re-predicts it on another tick within
    /// 0.15 s (less than the fastest refire, 12 ticks) is the same shot; an index re-used later is a new shot after a denied prediction.
    bool NewReport(Entity e, uint s, float now)
    {
        if (m_Voiced.TryGetValue(e, out var v) && s <= v.shot && now - v.at < 0.15f) return false;
        m_Voiced[e] = (s, now);
        return true;
    }

    void Blast(float3 at)
    {
        Booms++;
        Sound?.Cue(SoundCue.Explosion, at);
        Spawn(m_Boom, at, quaternion.identity, 4f);
        if (ViceCamera.HasTarget) { float dist = math.distance(ViceCamera.Target, at); if (dist < 40f) ViceCamera.Shake(at, math.lerp(1.2f, 0.1f, dist / 40f)); }
    }

    void Tracer(float3 a, float3 b, float now)
    {
        Tracers++;
        if (!VisualAssets.CanRender) return;
        LineRenderer lr = null; int idx = -1;
        for (int i = 0; i < m_Tracers.Count; i++) if (!m_Tracers[i].lr.gameObject.activeSelf) { lr = m_Tracers[i].lr; idx = i; break; }
        if (lr == null)
        {
            var go = new GameObject("Tracer");
            lr = go.AddComponent<LineRenderer>();
            lr.sharedMaterial = m_TracerMat; lr.widthMultiplier = 0.025f; lr.positionCount = 2;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            m_Tracers.Add((lr, 0)); idx = m_Tracers.Count - 1;
        }
        lr.gameObject.SetActive(true);
        // a short streak, not the whole line (reads as a bullet)
        float3 dir = math.normalizesafe(b - a); float len = math.distance(a, b);
        lr.SetPosition(0, a + dir * math.min(len * 0.3f, 4f)); lr.SetPosition(1, b);
        m_Tracers[idx] = (lr, now + 0.06f);
    }

    bool Nearest(in CollisionWorld cw, float3 from, float3 to, Entity self, out Unity.Physics.RaycastHit best, Entity self2 = default)
    {
        best = default; best.Fraction = 2f;
        m_Hits.Clear();
        if (!cw.CastRay(new RaycastInput { Start = from, End = to, Filter = new CollisionFilter { BelongsTo = ~0u, CollidesWith = Layers.Static | Layers.Capsule | Layers.Car | Layers.Dummy } }, ref m_Hits)) return false;
        foreach (var h in m_Hits) if (h.Entity != self && (self2 == Entity.Null || h.Entity != self2) && h.Fraction < best.Fraction) best = h;
        return best.Fraction <= 1f;
    }
}
