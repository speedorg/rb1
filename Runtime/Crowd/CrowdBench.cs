using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Rukhanka;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Transforms;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Crowd ragdoll bench (-vice-test crowdbench, host role; docs/STATUS.md crowd row). The local player stands at its spawn
/// with the Life layer's NPCs around it. From ViceArgs.BenchAt (s since start) for ViceArgs.BenchSecs, every 3 s the server
/// shoves the -crowd-knock nearest upright NPC characters within 30 m (a knockdown impulse at the chest), so near puppets,
/// knockdowns and get-ups run all the time. The client counts NPC characters, near puppets (asleep / awake), active rigs,
/// GPU and culled peds; frame time is the unscaled frame delta (median, p95). -crowd-sleep 0 turns idle puppet sleep off
/// (A/B). Writes one JSON line to ViceArgs.Out and quits.
public partial class CrowdBench : MonoBehaviour
{
    public static bool Active => ViceArgs.Test == "crowdbench";
    [AutoStaticsCleanup]
    static CrowdBench s_Self;

    readonly List<float> m_Frame = new();
    int m_Knock = 4, m_Sleep = 1, m_Knocks, m_Samples;
    float m_NextKnock, m_QuitAt = -1f;
    bool m_Done, m_SleepSet;
    double m_Npc, m_Near, m_Asleep, m_Active, m_Gpu, m_Culled, m_Down;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        ViceArgs.Parse();
        if (!Active || s_Self != null) return;
        var go = new GameObject("CrowdBench");
        DontDestroyOnLoad(go);
        s_Self = go.AddComponent<CrowdBench>();
    }

    void Start()
    {
        var a = System.Environment.GetCommandLineArgs();
        for (int i = 0; i + 1 < a.Length; i++)
        {
            if (a[i] == "-crowd-knock") m_Knock = int.Parse(a[i + 1], CultureInfo.InvariantCulture);
            if (a[i] == "-crowd-sleep") m_Sleep = int.Parse(a[i + 1], CultureInfo.InvariantCulture);
        }
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        Debug.Log($"[Bench] crowdbench knock={m_Knock} sleep={m_Sleep} at={ViceArgs.BenchAt} secs={ViceArgs.BenchSecs} life={ViceArgs.Life} workers={Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount}");
    }

    static World Find(bool server)
    {
        foreach (var w in World.All)
            if (w.IsCreated && (server ? w.IsServer() : w.IsClient() && !w.IsThinClient())) return w;
        return null;
    }

    void Update()
    {
        if (m_Done) { if (m_QuitAt > 0 && Time.realtimeSinceStartup >= m_QuitAt) { m_QuitAt = -1f; ViceRun.QuitNow(0); } return; }
        float now = Time.realtimeSinceStartup;
        var sw = Find(true); var cw = Find(false);
        if (sw == null || cw == null) return;
        var cem = cw.EntityManager;
        if (!m_SleepSet)
        {
            using var tq = cem.CreateEntityQuery(ComponentType.ReadWrite<RagdollTuning>());
            if (tq.IsEmpty) return;
            var t = tq.GetSingleton<RagdollTuning>();
            if (m_Sleep == 0) { t.PuppetSleepAfter = 0f; tq.SetSingleton(t); }
            m_SleepSet = true;
        }
        if (now < ViceArgs.BenchAt) return;
        if (now >= ViceArgs.BenchAt + ViceArgs.BenchSecs) { Finish(); return; }

        if (now >= m_NextKnock) { m_NextKnock = now + 3f; Knock(sw.EntityManager); }

        m_Frame.Add(Time.unscaledDeltaTime * 1000f);
        using var q = cem.CreateEntityQuery(ComponentType.ReadOnly<RagdollCharacter>(), ComponentType.ReadOnly<HandoffLink>(), ComponentType.Exclude<PlayerTag>());
        using var chars = q.ToEntityArray(Allocator.Temp);
        int near = 0, asleep = 0, active = 0, gpu = 0, culled = 0, down = 0;
        foreach (var e in chars)
        {
            var rc = cem.GetComponentData<RagdollCharacter>(e);
            if (rc.KeepRig != 0) near++;
            if (rc.Asleep != 0) asleep++;
            if (rc.Rig != Entity.Null && rc.State != RagdollState.Puppet) active++;
            if (rc.State == RagdollState.Ragdoll || rc.State == RagdollState.GetUp) down++;
            var ped = cem.GetComponentData<HandoffLink>(e).Ped;
            if (!cem.Exists(ped)) continue;
            if (cem.HasComponent<GPUAnimationEngineTag>(ped) && cem.IsComponentEnabled<GPUAnimationEngineTag>(ped)) gpu++;
            if (cem.HasComponent<CullAnimationsTag>(ped) && cem.IsComponentEnabled<CullAnimationsTag>(ped)) culled++;
        }
        m_Samples++; m_Npc += chars.Length; m_Near += near; m_Asleep += asleep; m_Active += active; m_Gpu += gpu; m_Culled += culled; m_Down += down;
    }

    /// Server: shove the nearest upright NPC characters around the player.
    void Knock(EntityManager em)
    {
        using var pq = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<LocalTransform>());
        using var players = pq.ToComponentDataArray<LocalTransform>(Allocator.Temp);
        if (players.Length == 0) return;
        float3 p = players[0].Position;
        using var nq = em.CreateEntityQuery(ComponentType.ReadOnly<RagdollCharacter>(), ComponentType.ReadWrite<RagdollTrigger>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.Exclude<PlayerTag>());
        using var npcs = nq.ToEntityArray(Allocator.Temp);
        var cand = new List<(float d, Entity e)>();
        foreach (var e in npcs)
        {
            var rc = em.GetComponentData<RagdollCharacter>(e);
            if (rc.Knocked != 0 || rc.State == RagdollState.Dead) continue;
            float d = math.distance(em.GetComponentData<LocalTransform>(e).Position, p);
            if (d < 30f) cand.Add((d, e));
        }
        cand.Sort((x, y) => x.d.CompareTo(y.d));
        using var tq = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>());
        uint tick = tq.IsEmpty || !tq.GetSingleton<NetworkTime>().ServerTick.IsValid ? 0 : tq.GetSingleton<NetworkTime>().ServerTick.TickIndexForValidTick;
        using var kq = em.CreateEntityQuery(ComponentType.ReadOnly<RagdollTuning>());
        float imp = kq.GetSingleton<RagdollTuning>().KnockdownImpulse * 1.5f;
        for (int i = 0; i < cand.Count && i < m_Knock; i++)
        {
            var e = cand[i].e;
            var xf = em.GetComponentData<LocalTransform>(e);
            float3 dir = math.normalizesafe(new float3(xf.Position.x - p.x, 0, xf.Position.z - p.z), new float3(0, 0, 1));
            var tr = em.GetComponentData<RagdollTrigger>(e);
            RagdollAuthoritySystem.Write(ref tr, TriggerKind.Shove, (byte)RigDef.Chest, dir * imp, xf.Position + new float3(0, 1.3f, 0), tick);
            em.SetComponentData(e, tr);
            m_Knocks++;
        }
    }

    void Finish()
    {
        m_Done = true;
        m_Frame.Sort();
        float Pct(float q) => m_Frame.Count == 0 ? 0 : m_Frame[math.min(m_Frame.Count - 1, (int)(q * m_Frame.Count))];
        double n = math.max(1, m_Samples);
        var ci = CultureInfo.InvariantCulture;
        string json = string.Format(ci,
            "{{\"test\":\"crowdbench\",\"sleep\":{0},\"knockPer3s\":{1},\"workers\":{2},\"frames\":{3},\"frameMsMedian\":{4:F2},\"frameMsP95\":{5:F2},\"npc\":{6:F1},\"nearPuppets\":{7:F1},\"asleep\":{8:F1},\"activeRigs\":{9:F1},\"down\":{10:F1},\"gpuPeds\":{11:F1},\"culledPeds\":{12:F1},\"knocks\":{13}}}",
            m_Sleep, m_Knock, Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount, m_Frame.Count, Pct(0.5f), Pct(0.95f),
            m_Npc / n, m_Near / n, m_Asleep / n, m_Active / n, m_Down / n, m_Gpu / n, m_Culled / n, m_Knocks);
        Debug.Log("RESULT " + json);
        if (!string.IsNullOrEmpty(ViceArgs.Out)) File.WriteAllText(ViceArgs.Out, json + "\n");
        m_QuitAt = Time.realtimeSinceStartup + 1f;
    }
}
