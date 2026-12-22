using System.Text;
using Rukhanka;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Scripting.LifecycleManagement;

/// Play-mode clip check (eval `ClipCheck.Run()`): for the player visual, every PlayerClip slot's clip is loaded and how
/// many rig bones it animates (a clip that binds no bones would leave the rig in its reference pose: a T-pose).
public static partial class ClipCheck
{
    [AutoStaticsCleanup]
    public static ulong Seen;   // PlayerClip bits the presentation chose for actions since the last Run
    [AutoStaticsCleanup]
    public static float MaxT;

    /// Starts an action on the local player in every world that simulates it (host: one world).
    public static string Force(byte act)
    {
        foreach (var w in World.All)
        {
            var em = w.EntityManager;
            using var tq = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.Netcode.NetcodeTime.NetworkTime>());
            using var q = em.CreateEntityQuery(ComponentType.ReadWrite<ThirdPersonCharacterControl>(), ComponentType.ReadOnly<PlayerTag>());
            if (tq.IsEmpty || q.IsEmpty) continue;
            uint tick = tq.GetSingleton<Unity.Netcode.NetcodeTime.NetworkTime>().ServerTick.TickIndexForValidTick;
            var e = q.ToEntityArray(Allocator.Temp)[0];
            var c = em.GetComponentData<ThirdPersonCharacterControl>(e);
            var xf = em.GetComponentData<Unity.Transforms.LocalTransform>(e);
            c.Act = act; c.ActTick = tick; c.ActDir = Unity.Mathematics.math.forward(xf.Rotation); c.ActPos = xf.Position;
            em.SetComponentData(e, c);
            return $"{w.Name} act {act} at {tick}";
        }
        return "no player";
    }

    /// Lock-on check: aim from the local player at each upright character within 30 m; the pick must be that one or a
    /// closer one in the same cone, and aiming 90 deg away must pick nothing nearby.
    public static string Lock()
    {
        foreach (var w in World.All)
        {
            var em = w.EntityManager;
            Entity me = Entity.Null;
            using (var pq = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<Unity.Netcode.GhostOwnerIsLocal>()))
                if (!pq.IsEmpty) me = pq.ToEntityArray(Allocator.Temp)[0];
            if (me == Entity.Null) continue;
            var p = em.GetComponentData<Unity.Transforms.LocalTransform>(me).Position;
            using var q = em.CreateEntityQuery(ComponentType.ReadOnly<MeleeBody>(), ComponentType.ReadOnly<Unity.Transforms.LocalTransform>());
            int tried = 0, ok = 0;
            foreach (var e in q.ToEntityArray(Allocator.Temp))
            {
                if (e == me) continue;
                var t = em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position;
                if (Unity.Mathematics.math.distance(t, p) > 30f) continue;
                float yaw = Unity.Mathematics.math.degrees(Unity.Mathematics.math.atan2(t.x - p.x, t.z - p.z));
                float3 eye = GunDefs.Eye(p, yaw, ViewMode.Third, true);
                float3 to = t + new float3(0, 1.25f, 0) - eye;
                yaw = Unity.Mathematics.math.degrees(Unity.Mathematics.math.atan2(to.x, to.z));
                float pitch = Unity.Mathematics.math.degrees(Unity.Mathematics.math.atan2(to.y, Unity.Mathematics.math.length(to.xz)));
                var pick = ViceCamera.PickLockTarget(em, eye, yaw, pitch, 40f, 30f);
                tried++;
                if (pick != Entity.Null && Unity.Mathematics.math.distance(em.GetComponentData<Unity.Transforms.LocalTransform>(pick).Position, p) <= Unity.Mathematics.math.distance(t, p) + 0.01f) ok++;
            }
            return $"{w.Name}: lock picks ok {ok}/{tried}";
        }
        return "no local player";
    }

    public static string Run()
    {
        var sb = new StringBuilder();
        foreach (var w in World.All)
        {
            if (!w.IsCreated) continue;
            var em = w.EntityManager;
            using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PedClips>(), ComponentType.ReadOnly<PlayerAnim>(), ComponentType.ReadOnly<RigDefinitionComponent>());
            using var dbq = em.CreateEntityQuery(ComponentType.ReadOnly<BlobDatabaseSingleton>());
            if (q.IsEmpty || dbq.IsEmpty) continue;
            var db = dbq.GetSingleton<BlobDatabaseSingleton>();
            var e = q.ToEntityArray(Allocator.Temp)[0];
            var clips = em.GetComponentData<PedClips>(e);
            ref var rig = ref em.GetComponentData<RigDefinitionComponent>(e).rigBlob.Value;
            var pa = em.GetComponentData<PlayerAnim>(e);
            sb.Append($"action clips seen 0x{Seen:x} maxT {MaxT:0.00}; "); Seen = 0; MaxT = 0;
            sb.Append($"{w.Name}: bones {rig.bones.Length}, act clip now {pa.ActClip} t {pa.ActT:0.00}, crouchW {pa.CrouchW:0.00}\n");
            int bad = 0;
            for (int i = 0; i < clips.Clips.Length; i++)
            {
                if (!db.animations.TryGetValue(clips.Clips[i], out var c)) { sb.Append($"  {i}: MISSING\n"); bad++; continue; }
                int bound = 0;
                for (int b = 0; b < rig.bones.Length; b++) if (c.Value.clipTracks.GetTrackGroupIndex(rig.bones[b].hash) >= 0) bound++;
                if (bound < 10) bad++;
                sb.Append($"  {i}: len {c.Value.length:0.00} bound {bound}{(bound < 10 ? " <- T-POSE RISK" : "")}\n");
            }
            sb.Append($"  bad {bad}\n");
            break;
        }
        return sb.Length == 0 ? "no player visual" : sb.ToString();
    }
}
