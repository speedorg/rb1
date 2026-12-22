using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Melee: data. Few moves, all timing in 60 Hz ticks. The attack table is a blob (MeleeConfig) built from MeleeTable.
// Layout follows the 2026-12-02 melee scouting (Vice docs/archive/research): timing, chain, hitbox, impact, reaction,
// targeting, netcode per attack.
// =====================================================================================

public static class MeleeMove { public const byte None = 0, Jab = 1, Cross = 2, Hook = 3, Kick = 4, SprintAttack = 5, Stomp = 6, Count = 7;
    [NoAutoStaticsCleanup]
    public static readonly string[] Names = { "none", "jab", "cross", "hook", "kick", "sprint_attack", "stomp" }; }
public static class HitTier { public const byte Flinch = 0, Stagger = 1, Knockdown = 2;
    [NoAutoStaticsCleanup]
    public static readonly string[] Names = { "flinch", "stagger", "knockdown" }; }
public static class MeleeResult { public const byte Hit = 0, Blocked = 1, Dodged = 2, GuardBreak = 3;
    [NoAutoStaticsCleanup]
    public static readonly string[] Names = { "hit", "blocked", "dodged", "guard_break" }; }
public static class MeleeStance { public const byte None = 0, Block = 1, Dodge = 2; }

public struct AttackDef
{
    // identity / presentation
    public byte Clip;               // PedClip index
    public float ClipHit;           // normalized clip time of the impact (startup ends there)
    // timing (ticks)
    public ushort Startup, Active, Recovery;
    // chaining
    public ushort CancelBegin, CancelEnd;   // ticks since start in which a buffered input starts the next attack
    public byte NextOnAttack, NextOnKick;
    // hitbox: sphere in the attacker's capsule frame, swept From -> To over the active ticks
    public float3 HitFrom, HitTo;
    public float HitRadius;
    public byte DownedOnly;         // stomp: only knocked-down targets
    // impact
    public float Damage, PoiseDamage;
    public byte Tier;
    public byte TierIfStunned;      // heavy kick: knockdown when the victim is already stunned
    public float Knockback;         // m/s added to the victim capsule, away from the attacker
    public float RagdollImpulse;    // N·s on RagdollBody; >= RagdollTuning.KnockdownImpulse × region knocks down
    public byte RagdollBody;        // RigDef body index
    public ushort StunTicks, BlockStunTicks, HitStopTicks;
    public byte Blockable;
    // targeting / motion
    public float MagnetCosHalf, MagnetRange;  // cone (cos of half angle) and range for target pick
    public float LungeDistance, StopDistance;
    public ushort LungeBegin, LungeEnd;
    // netcode
    public byte RewindMaxTicks;     // lag compensation clamp
    public ushort Total => (ushort)(Startup + Active + Recovery);
}

public struct MeleeBlob
{
    public BlobArray<AttackDef> Attacks;    // index = MeleeMove
    public ushort InputBufferTicks;
    public ushort DodgeTicks, DodgeIFrameBegin, DodgeIFrameEnd, DodgeCooldown;
    public float DodgeSpeed;
    public float BlockCos, BlockDamageScale, BlockPoiseScale, BlockMoveScale;
    public float HealthMax, PoiseMax, PoiseRegen, PoiseRegenDelay;
    public float SprintAttackMinSpeed;
}

public struct MeleeConfig : IComponentData { public BlobAssetReference<MeleeBlob> Blob; }

/// Attacker state (players). Predicted by the owner, written by the server on hits (hit-stop, interrupt).
[GhostComponent(PrefabType = GhostPrefabType.All)]
public struct MeleeActor : IComponentData
{
    [GhostField] public byte Move;
    [GhostField] public uint Start;          // tick the move started (hit-stop pushes it later)
    [GhostField] public Entity Target;
    [GhostField] public byte Buffered;       // 1 attack, 2 kick
    [GhostField] public uint BufferedAt;
    [GhostField] public byte Stance;
    [GhostField] public uint StanceStart;
    [GhostField(Quantization = 100)] public float3 DodgeDir;
    [GhostField(Quantization = 100)] public float3 LungeDir;   // fixed at the move's start: the lunge replays identically
    [GhostField(Quantization = 100)] public float LungeDist;   // metres to travel (target distance - stop distance, capped)
    [GhostField] public byte Connected;      // server: the swing landed (no more lunge; hit-stop done)
    public uint HitListStart;                // server: Start the hit list belongs to
    public uint LastHitCheck;                // server: last swing tick tested (batched ticks are tested one by one)
}

/// Anything that can be hit (players, full pedestrians). Server-written.
[GhostComponent(PrefabType = GhostPrefabType.All)]
public struct MeleeBody : IComponentData
{
    [GhostField(Quantization = 10), SkipResimExact] public float Health;
    [GhostField(Quantization = 10), SkipResimExact] public float Poise;
    [GhostField] public uint StunUntil;
    [GhostField] public byte StunTier;
    [GhostField] public byte Dead;           // killed by a gun (slice 7): stays a corpse; players respawn
    public uint LastHitTick;                 // server: poise regen delay
    public uint LastHitTickPrev;             // server: the hit before (same-tick reaction merge)
}

/// Last melee result on this victim (Seq bumps). Clients log it, play hit-stop and the HUD reads it.
[GhostComponent(PrefabType = GhostPrefabType.All)]
public struct MeleeNet : IComponentData
{
    [GhostField] public byte Seq;
    [GhostField] public byte Move;
    [GhostField] public byte Result;
    [GhostField] public byte Tier;
    [GhostField] public uint Tick;
    [GhostField] public Entity Attacker;
    public byte SeenSeq;                     // client: last Seq handled
}

/// Server: a victim's defensive state per tick (ring of 16), so block / dodge / downed are judged at the tick the
/// attacker saw (the same tick the rewound collision world comes from).
[InternalBufferCapacity(16)]
public struct MeleeDefHist : IBufferElementData { public uint Tick; public byte Stance, Knocked; public uint StanceStart; public quaternion Rot; }

/// Server: victims already hit by the current swing.
[InternalBufferCapacity(4)]
public struct MeleeHitList : IBufferElementData { public Entity Victim; }

public static class MeleeTable
{
    static AttackDef Punch(byte clip, float clipHit, ushort s, ushort a, ushort r, float dmg, float poise, byte tier, float imp, byte body, float kb, ushort stun, ushort hitStop, float lunge)
        => new AttackDef
        {
            Clip = clip, ClipHit = clipHit, Startup = s, Active = a, Recovery = r,
            HitFrom = new float3(0.1f, 1.45f, 0.35f), HitTo = new float3(0.05f, 1.4f, 0.95f), HitRadius = 0.32f,
            Damage = dmg, PoiseDamage = poise, Tier = tier, TierIfStunned = tier, Knockback = kb, RagdollImpulse = imp, RagdollBody = body,
            StunTicks = stun, BlockStunTicks = (ushort)(stun * 2 / 3), HitStopTicks = hitStop, Blockable = 1,
            MagnetCosHalf = math.cos(math.radians(50f)), MagnetRange = 2.6f, LungeDistance = lunge, StopDistance = 0.85f,
            LungeBegin = 0, LungeEnd = s, RewindMaxTicks = 12,
        };

    [NoAutoStaticsCleanup]
    static BlobAssetReference<MeleeBlob> s_Shared;
    /// Built once per process (domain reload is off; worlds share it).
    public static BlobAssetReference<MeleeBlob> Shared { get { if (!s_Shared.IsCreated) s_Shared = Build(); return s_Shared; } }
    /// The AbilityTable changed (inspector / AnimLab): the next reader rebuilds (the old blob stays alive for jobs that hold it).
    public static void Invalidate() => s_Shared = default;

    /// The melee rows of the AbilityTable seed (timing windows and hit spheres of the code defaults).
    public static MeleeRow[] DefaultRows()
    {
        var b = Build(false);
        var rows = new MeleeRow[MeleeMove.Count - 1];
        for (int i = 1; i < MeleeMove.Count; i++)
        {
            var d = b.Value.Attacks[i];
            rows[i - 1] = new MeleeRow { Name = MeleeMove.Names[i], Startup = d.Startup, Active = d.Active, Recovery = d.Recovery, CancelBegin = d.CancelBegin, CancelEnd = d.CancelEnd,
                ClipHit = d.ClipHit, HitFrom = d.HitFrom, HitTo = d.HitTo, HitRadius = d.HitRadius };
        }
        b.Dispose();
        return rows;
    }

    public static BlobAssetReference<MeleeBlob> Build(bool fromTable = true)
    {
        var b = new BlobBuilder(Allocator.Temp);
        ref var root = ref b.ConstructRoot<MeleeBlob>();
        var arr = b.Allocate(ref root.Attacks, MeleeMove.Count);
        arr[0] = default;
        // jab -> cross -> hook (knockdown); kick from any link
        var jab = Punch(PedClip.Jab, 0.30f, 5, 3, 10, 5f, 10f, HitTier.Flinch, 14f, RigDef.Head, 0.6f, 14, 3, 0.5f);
        jab.CancelBegin = 6; jab.CancelEnd = 18; jab.NextOnAttack = MeleeMove.Cross; jab.NextOnKick = MeleeMove.Kick;
        jab.HitFrom.x = -0.15f; jab.HitTo.x = -0.1f; // left hand
        var cross = Punch(PedClip.Cross, 0.35f, 6, 3, 12, 7f, 15f, HitTier.Flinch, 20f, RigDef.Head, 1.0f, 18, 4, 0.6f);
        cross.CancelBegin = 8; cross.CancelEnd = 21; cross.NextOnAttack = MeleeMove.Hook; cross.NextOnKick = MeleeMove.Kick;
        var hook = Punch(PedClip.Hook, 0.40f, 9, 4, 18, 12f, 40f, HitTier.Knockdown, 75f, RigDef.Chest, 3.0f, 30, 6, 0.7f);
        hook.HitFrom = new float3(0.6f, 1.4f, 0.4f); hook.HitTo = new float3(-0.1f, 1.4f, 0.9f); hook.HitRadius = 0.38f;
        var kick = Punch(PedClip.Kick, 0.40f, 12, 4, 18, 10f, 35f, HitTier.Stagger, 32f, RigDef.Abdomen, 2.5f, 32, 6, 0.8f);
        kick.HitFrom = new float3(0.1f, 0.9f, 0.4f); kick.HitTo = new float3(0.1f, 1.0f, 1.15f); kick.HitRadius = 0.36f;
        kick.TierIfStunned = HitTier.Knockdown; kick.MagnetRange = 3f;
        kick.CancelBegin = 20; kick.CancelEnd = 34; kick.NextOnKick = MeleeMove.Kick; kick.NextOnAttack = MeleeMove.Hook; // kick-kick: the second lands on a staggered target
        var sprint = Punch(PedClip.FlyKick, 0.35f, 6, 10, 20, 12f, 60f, HitTier.Knockdown, 85f, RigDef.Chest, 4.5f, 30, 6, 3.0f);
        sprint.HitFrom = new float3(0, 1.1f, 0.5f); sprint.HitTo = new float3(0, 1.1f, 1.0f); sprint.HitRadius = 0.45f;
        sprint.LungeEnd = 16; sprint.MagnetRange = 6f; sprint.MagnetCosHalf = math.cos(math.radians(35f)); sprint.Blockable = 0;
        var stomp = Punch(PedClip.Kick, 0.40f, 10, 3, 14, 8f, 0f, HitTier.Flinch, 0f, RigDef.Chest, 0f, 0, 4, 0.4f);
        stomp.HitFrom = new float3(0, 0.45f, 0.5f); stomp.HitTo = new float3(0, 0.2f, 0.8f); stomp.HitRadius = 0.5f;
        stomp.DownedOnly = 1; stomp.MagnetRange = 2.2f; stomp.MagnetCosHalf = math.cos(math.radians(70f)); stomp.StopDistance = 0.7f;
        arr[MeleeMove.Jab] = jab; arr[MeleeMove.Cross] = cross; arr[MeleeMove.Hook] = hook;
        arr[MeleeMove.Kick] = kick; arr[MeleeMove.SprintAttack] = sprint; arr[MeleeMove.Stomp] = stomp;
        if (fromTable) AbilityTable.EnsureLoaded();
        var table = fromTable ? AbilityTable.Loaded : null;   // AbilityTable melee rows override timing windows and hit spheres
        if (table != null)
            foreach (var row in table.Melee)
            {
                var mr = row; int i = System.Array.IndexOf(MeleeMove.Names, mr.Name);
                if (i <= 0) continue;
                var d = arr[i];
                d.Startup = mr.Startup; d.Active = mr.Active; d.Recovery = mr.Recovery; d.CancelBegin = mr.CancelBegin; d.CancelEnd = mr.CancelEnd;
                d.ClipHit = mr.ClipHit; d.HitFrom = mr.HitFrom; d.HitTo = mr.HitTo; d.HitRadius = mr.HitRadius;
                if (i != MeleeMove.SprintAttack) d.LungeEnd = d.Startup;   // the lunge covers the startup
                arr[i] = d;
            }
        root.InputBufferTicks = 10;
        root.DodgeTicks = 20; root.DodgeIFrameBegin = 2; root.DodgeIFrameEnd = 14; root.DodgeCooldown = 24; root.DodgeSpeed = 7f;
        root.BlockCos = math.cos(math.radians(75f)); root.BlockDamageScale = 0.2f; root.BlockPoiseScale = 0.6f; root.BlockMoveScale = 0.35f;
        root.HealthMax = 100f; root.PoiseMax = 60f; root.PoiseRegen = 20f; root.PoiseRegenDelay = 1f;
        root.SprintAttackMinSpeed = 4.5f;
        var r = b.CreateBlobAssetReference<MeleeBlob>(Allocator.Persistent);
        b.Dispose();
        return r;
    }

    public static MeleeBody FreshBody(BlobAssetReference<MeleeBlob> b) => new MeleeBody { Health = b.Value.HealthMax, Poise = b.Value.PoiseMax };
}
