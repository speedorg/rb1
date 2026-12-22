using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Client: what CarHealth shows (#15). Engine smoke from 25 %, fire while burning, the launcher's explosion FX once
/// when the replicated state turns Wrecked, and the wreck drawn dark. Visual only; the server decides everything.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(PresentationSystemGroup))]
public partial class CarWreckFxSystem : SystemBase
{
    class Fx { public byte State; public GameObject Smoke, Fire; public bool Dark; }
    readonly Dictionary<Entity, Fx> m_Fx = new();
    GameObject m_Boom;
    UnityEngine.Material m_Mat;
    [AutoStaticsCleanup]
    public static int Booms;
    const int DarkColor = 5;   // VisualAssets.Colors[5]: near black

    protected override void OnDestroy()
    {
        foreach (var f in m_Fx.Values) { if (f.Smoke) Object.Destroy(f.Smoke); if (f.Fire) Object.Destroy(f.Fire); }
        m_Fx.Clear();
    }

    protected override void OnUpdate()
    {
        var em = EntityManager;
        bool render = VisualAssets.CanRender;
        if (render && m_Mat == null)
        {
            m_Boom = Resources.Load<GameObject>("FX_Grenade_Explosive_01");
            m_Mat = ViceMats.Particles(Color.white);   // a material asset: the code-found particle shader may be stripped from a build
        }
        var live = new NativeHashSet<Entity>(16, Allocator.Temp);
        foreach (var (h, xf, e) in SystemAPI.Query<RefRO<CarHealth>, RefRO<LocalTransform>>().WithEntityAccess())
        {
            var s = h.ValueRO.State;
            live.Add(e);
            if (!m_Fx.TryGetValue(e, out var f))
            {
                if (s == CarFire.Ok) continue;
                f = new Fx { State = s }; m_Fx[e] = f;   // first seen already burning / wrecked: no old explosion replayed
            }
            if (s == CarFire.Wrecked && f.State != CarFire.Wrecked)
            {
                Booms++;
                if (render && m_Boom != null) Object.Destroy(Object.Instantiate(m_Boom, xf.ValueRO.Position, Quaternion.identity), 4f);
                if (ViceCamera.HasTarget) { float d = math.distance(ViceCamera.Target, xf.ValueRO.Position); if (d < 40f) ViceCamera.Shake(xf.ValueRO.Position, math.lerp(1.2f, 0.1f, d / 40f)); }
            }
            f.State = s;
            if (s == CarFire.Wrecked && !f.Dark && em.HasComponent<MaterialMeshInfo>(e)
                && (!em.HasComponent<VehicleKind>(e) || em.GetComponentData<VehicleKind>(e).Type == VehicleType.Car))
            {
                int mesh = VisualAssets.MeshIndex(em.GetComponentData<MaterialMeshInfo>(e));   // keep the car's model (#12): only the paint goes dark
                if (mesh >= 0) em.SetComponentData(e, MaterialMeshInfo.FromRenderMeshArrayIndices(DarkColor, mesh));
                f.Dark = true;
            }
            if (!render) continue;
            float3 hood = xf.ValueRO.Position + math.rotate(xf.ValueRO.Rotation, new float3(0, 0.5f, 1.4f));
            Show(ref f.Smoke, s >= CarFire.Smoking, hood, false);
            Show(ref f.Fire, s == CarFire.Burning, hood, true);
        }
        var gone = new List<Entity>();
        foreach (var kv in m_Fx) if (!live.Contains(kv.Key)) gone.Add(kv.Key);
        foreach (var e in gone) { var f = m_Fx[e]; if (f.Smoke) Object.Destroy(f.Smoke); if (f.Fire) Object.Destroy(f.Fire); m_Fx.Remove(e); }
    }

    void Show(ref GameObject go, bool on, float3 at, bool fire)
    {
        if (!on) { if (go) { Object.Destroy(go); go = null; } return; }
        if (go == null) go = Make(fire);
        go.transform.position = at;
    }

    /// A small code-built particle plume (grey smoke or orange fire), rising in world space.
    GameObject Make(bool fire)
    {
        var go = new GameObject(fire ? "CarFire" : "CarSmoke");
        go.transform.rotation = Quaternion.Euler(-90f, 0, 0);
        var ps = go.AddComponent<ParticleSystem>();
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        var main = ps.main;
        main.simulationSpace = ParticleSystemSimulationSpace.World;
        main.startLifetime = fire ? 0.7f : 2.2f;
        main.startSpeed = fire ? 2.2f : 1.6f;
        main.startSize = fire ? 0.7f : 1.0f;
        main.maxParticles = 80;
        main.startColor = fire ? new Color(1f, 0.45f, 0.1f, 0.9f) : new Color(0.25f, 0.25f, 0.25f, 0.6f);
        var emi = ps.emission; emi.rateOverTime = fire ? 30f : 14f;
        var shape = ps.shape; shape.shapeType = ParticleSystemShapeType.Cone; shape.angle = fire ? 15f : 10f; shape.radius = fire ? 0.5f : 0.3f;
        var r = go.GetComponent<ParticleSystemRenderer>(); r.sharedMaterial = m_Mat;
        ps.Play();
        return go;
    }
}
