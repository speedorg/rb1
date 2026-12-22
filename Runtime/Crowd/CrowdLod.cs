using Rukhanka;
using Unity.Collections;
using Unity.Entities;
using Unity.Netcode;
using UnityEngine;

// =====================================================================================
// Crowd LOD wiring (EcsRagdollSpike DECISIONS 27/31): every shown NPC character gets a RagdollLod (near = pinned
// PuppetMaster puppet, mid/far = GPU animation), local players are the focus points, and Rukhanka animation culling
// skips off-screen NPC peds (the hand-off ignores their stale pose). Players stay CPU-animated and unculled.
// =====================================================================================

[WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateBefore(typeof(RagdollLodDecideSystem))]
public partial class CrowdLodSetupSystem : SystemBase
{
    Camera[] m_Cams = new Camera[8];

    protected override void OnCreate() => RequireForUpdate<RagdollTuning>();

    protected override void OnUpdate()
    {
        var em = EntityManager;
        if (SystemAPI.GetSingleton<RagdollTuning>().PoolSize <= 0) return;   // no rigs in this world
        if (!SystemAPI.HasSingleton<RagdollLodSettings>()) em.CreateSingleton(RagdollLodSettings.Default);

        // Rukhanka animation culling needs a config with the game cameras (none in a -nographics bot or server process)
        bool cull = AnimationCullingConfig.Instance != null || Camera.allCamerasCount > 0;
        if (cull)
        {
            var cfg = AnimationCullingConfig.Instance;
            if (cfg == null)
            {
                var go = new GameObject("AnimationCulling");
                go.SetActive(false);
                cfg = go.AddComponent<AnimationCullingConfig>();
                cfg.cullingCameras = new Camera[0]; cfg.shadowCastingLights = new Light[0]; cfg.addEditorSceneCamera = false;
                go.SetActive(true);
            }
            int n = Camera.allCamerasCount;
            if (n > m_Cams.Length) m_Cams = new Camera[n];
            n = Camera.GetAllCameras(m_Cams);
            if (cfg.cullingCameras.Length != n) cfg.cullingCameras = new Camera[n];
            for (int i = 0; i < n; i++) cfg.cullingCameras[i] = m_Cams[i];
        }

        // local players are the focus of the near set
        using var players = SystemAPI.QueryBuilder().WithAll<PlayerTag>().WithNone<RagdollLodFocus>().Build().ToEntityArray(Allocator.Temp);
        foreach (var e in players)
        {
            if (em.HasComponent<GhostOwnerIsLocal>(e) && !em.IsComponentEnabled<GhostOwnerIsLocal>(e)) continue;
            if (em.HasComponent<GhostInstance>(e) && !em.HasComponent<GhostOwnerIsLocal>(e)) continue;
            em.AddComponent<RagdollLodFocus>(e);
        }

        // shown NPC characters: LOD tiers, culled peds
        using var chars = SystemAPI.QueryBuilder().WithAll<RagdollCharacter, RagdollTrigger, HandoffLink>().WithNone<RagdollLod, PlayerTag>().Build().ToEntityArray(Allocator.Temp);
        foreach (var ch in chars)
        {
            em.AddComponentData(ch, new RagdollLod { Tier = RagdollTier.Near });
            var ped = em.GetComponentData<HandoffLink>(ch).Ped;
            if (cull && em.Exists(ped) && !em.HasComponent<CullAnimationsTag>(ped))
            {
                em.AddComponent<CullAnimationsTag>(ped);
                em.SetComponentEnabled<CullAnimationsTag>(ped, false);
            }
        }
    }
}
