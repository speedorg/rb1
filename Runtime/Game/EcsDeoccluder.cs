using Unity.Cinemachine;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using UnityEngine;

/// Cinemachine extension: pulls the camera in front of city geometry. Glue only because the city lives in
/// Unity.Physics (ECS) and Cinemachine's own Deoccluder/Decollider ray-cast PhysX, which sees none of it.
/// Pulls in at once, eases back out.
public class EcsDeoccluder : CinemachineExtension
{
    public float Radius = 0.3f, ReturnTime = 0.35f;
    class Extra : VcamExtraStateBase { public float Dist = -1f; }
    BlobAssetReference<Unity.Physics.Collider> m_Sphere;

    protected override void OnDestroy() { if (m_Sphere.IsCreated) m_Sphere.Dispose(); base.OnDestroy(); }

    protected override void PostPipelineStageCallback(CinemachineVirtualCameraBase vcam, CinemachineCore.Stage stage, ref CameraState state, float deltaTime)
    {
        if (stage != CinemachineCore.Stage.Body || vcam.Follow == null) return;
        var ex = GetExtraState<Extra>(vcam);
        float3 from = vcam.Follow.position, to = state.GetCorrectedPosition();
        float full = math.distance(from, to);
        if (full < 0.01f) return;
        float hit = Cast(from, to, full);
        float d = ex.Dist < 0 || deltaTime < 0 || hit < ex.Dist ? hit : math.lerp(ex.Dist, hit, 1f - math.exp(-deltaTime / math.max(ReturnTime, 0.01f) * 3f));
        ex.Dist = d;
        if (d < full - 0.001f) state.PositionCorrection += (Vector3)((from + (to - from) * (d / full)) - to);
    }

    float Cast(float3 from, float3 to, float full)
    {
        var w = ViceCamera.ClientWorld();
        if (w == null) return full;
        var em = w.EntityManager;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PhysicsWorldSingleton>());
        if (q.IsEmpty) return full;
        q.CompleteDependency();
        var cw = q.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
        if (!m_Sphere.IsCreated)
            m_Sphere = Unity.Physics.SphereCollider.Create(new SphereGeometry { Radius = Radius }, new CollisionFilter { BelongsTo = ~0u, CollidesWith = Layers.Static });
        return cw.CastCollider(new ColliderCastInput(m_Sphere, from, to), out var h) ? math.max(0.2f, h.Fraction * full) : full;
    }
}
