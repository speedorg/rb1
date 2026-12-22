using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Hash128 = Unity.Entities.Hash128;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Crowd spike: animated pedestrians (Rukhanka scripted animator) with three levels of detail.
// =====================================================================================

public static class PedClip
{
    public const byte Idle = 0, Walk = 1, Run = 2, Hit = 3, GetUpSupine = 4, GetUpProne = 5,
        Jab = 6, Cross = 7, Hook = 8, Kick = 9, FlyKick = 10, Dodge = 11, Stun = 12, Block = 13, BlockHit = 14, Hit2 = 15, Count = 16;
    [NoAutoStaticsCleanup]
    public static readonly string[] Names = { "idle", "walk", "run", "hit", "getup-supine", "getup-prone",
        "jab", "cross", "hook", "kick", "flykick", "dodge", "stun", "block", "block-hit", "hit2" };
}

/// Player (Synty) rig: the ped set (0..15) plus the UCC demo locomotion and gun poses (CharLab).
public static class PlayerClip
{
    public const byte WalkF = 16, WalkB = 17, WalkL = 18, WalkR = 19, RunF = 20, RunB = 21, RunL = 22, RunR = 23,
        Idle = 24, Fall = 25, RifleIdle = 26, RifleAim = 27, PistolIdle = 28, PistolAim = 29, LauncherAim = 30,
        CrouchIdle = 31, CrouchF = 32, CrouchB = 33, CrouchL = 34, CrouchR = 35, CrouchAim = 36, JumpRun = 37,
        CarEnter = 38, CarExit = 39, CarSit = 40, Vault = 41, VaultRun = 42, Roll = 43, RollFall = 44,
        CoverStandR = 45, CoverStandL = 46, CoverWalkR = 47, CoverWalkL = 48, CoverCrouchR = 49, CoverCrouchL = 50,
        CoverCrouchWalkR = 51, CoverCrouchWalkL = 52,
        HangIdle = 53, HangMove = 54, HangStart = 55, DropStart = 56, PullUp = 57, TransferUp = 58, TransferLeft = 59, TransferRight = 60, KickOut = 61, GetKickedOut = 62,
        LadderL = 63, LadderR = 64, LadderOn = 65, LadderTopOn = 66, LadderOff = 67,
        SwimIdle = 68, SwimFwd = 69, DiveIdle = 70, DiveFwd = 71, ClimbFromWater = 72, TakedownA = 73, TakedownV = 74, Pickup = 75, ParaIdle = 76, ParaFwd = 77, Zip = 78, ClimbIdle = 79, ClimbUp = 80, ClimbDown = 81, ClimbSide = 82, PushIdle = 83, PushFwd = 84, PushBack = 85, CarEnterR = 86, CarExitR = 87,
        ReloadPistol = 88, ReloadRifle = 89, ReloadLauncher = 90, Throw = 91, Count = 92;   // UCC Shooter reloads, FragGrenade light throw (upper-body layer rows)
    public const float Crouch = 1.2f;   // crouch clips' blend position (m/s)
    // root speeds of the clips (m/s, measured on import): the blend positions
    public const float Walk = 1.44f, Run = 5.54f, RunBack = 3.08f, RunSide = 6.11f, WalkBack = 1.37f;
    public const float WalkCycle = 1.33f, RunCycle = 0.58f;
}

public struct PedClipBlob { public BlobArray<Hash128> Clips; }

/// Baked on the ped prefab: hashes of the clip set (index = PedClip.*).
public struct PedClips : IComponentData
{
    public BlobAssetReference<PedClipBlob> Blob;   // peds 16 clips, the player rig 45 (PlayerClip); a blob keeps the component small
    public ref BlobArray<Hash128> Clips => ref Blob.Value.Clips;
    public Hash128 UpperBodyMask;
}

public enum PedLod : byte { Near, Mid, Far, Static }

/// What the ped plays. Mode 0 = loop blend A/B by Blend; 1 = one-shot A (Time 0..1 holds at end).
public struct PedAnim : IComponentData
{
    public byte ClipA, ClipB, Mode;
    public PedLod Lod;
    public float Blend;      // 0..1 A->B
    public float Time;       // normalized time of A (B is phase-synced)
    public float Speed;      // playback multiplier
}

/// Spawner singleton baked from the SubScene.
public struct PedSpawner : IComponentData
{
    public Entity Ped;         // skinned, Rukhanka rig
    public Entity StaticPed;   // baked walk pose, plain mesh (far "static" level)
    public Entity Player;      // Synty player rig (PlayerClip set); Entity.Null = players use Ped
    public Entity GunPistol, GunRifle, GunLauncher;   // client gun visuals (placed at the right hand every frame)
}

/// Simple mover so every level pays the transform cost of a walking crowd.
public struct PedMover : IComponentData
{
    public float3 Velocity;
    public float MinX, MaxX;
}

public struct PedTag : IComponentData { }
