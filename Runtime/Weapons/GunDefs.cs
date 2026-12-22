using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;

// =====================================================================================
// Guns on the player ghost (CharLab). Fire logic after OnlineFPS BaseWeapon (fire rate, auto, spread seeded by the shot
// counter); hitscan after OnlineFPS RaycastWeapon + our melee rewind; grenade after OnlineFPS PrefabProjectile/Rocket,
// kept as records on the player ghost (no projectile ghosts: panel 2026-12-07).
// =====================================================================================

public static class GunSlot { public const byte Fists = 0, Pistol = 1, Rifle = 2, Launcher = 3, Count = 4, Grenade = 4; }   // Grenade: the hand throw's def (not a slot)
public static class ViewMode { public const byte Third = 0, First = 1, Top = 2; }

public struct GunDef
{
    public uint IntervalTicks;      // 60 Hz ticks between shots
    public bool Auto;               // fires while held
    public float Damage, Range;
    public float SpreadHip, SpreadAim, SpreadMove;   // degrees (cone half angle); move: extra at 6 m/s
    public float Impulse;           // ragdoll impulse at the hit (N s)
    public float ProjectileSpeed;   // > 0: grenade
    public float BlastRadius, BlastDamage, BlastImpulse;
    public float RecoilPitch;       // camera kick, degrees (client)
    public byte MagSize;            // rounds per magazine; the rounds behind it are Gun.Reserve (#16 ammo economy, Ammo.cs)
    public uint ReloadTicks;
}

public static class GunDefs
{
    public const uint EquipTicks = 15;          // 0.25 s from switch to first shot
    public const float Gravity = 9.81f;
    public const uint FuseTicks = 240;          // grenade explodes after 4 s anyway
    public const float HeadshotFactor = 2f;
    public const float HeadBand = 0.32f;        // the top 32 cm of a character capsule is the head

    public static GunDef Get(byte slot) => slot switch
    {
        GunSlot.Pistol => new GunDef { IntervalTicks = 12, Auto = false, Damage = 34, Range = 120, SpreadHip = 1.2f, SpreadAim = 0.25f, SpreadMove = 1.5f, Impulse = 20, RecoilPitch = 1.6f, MagSize = 12, ReloadTicks = AbilityDefs.Layer(LayerAct.ReloadPistol).Ticks },
        GunSlot.Rifle => new GunDef { IntervalTicks = 6, Auto = true, Damage = 20, Range = 200, SpreadHip = 2.2f, SpreadAim = 0.5f, SpreadMove = 2.5f, Impulse = 14, RecoilPitch = 0.9f, MagSize = 30, ReloadTicks = AbilityDefs.Layer(LayerAct.ReloadRifle).Ticks },
        GunSlot.Launcher => new GunDef { IntervalTicks = 50, Auto = false, Damage = 60, Range = 0, SpreadHip = 0, SpreadAim = 0, ProjectileSpeed = 28f,
            BlastRadius = 7f, BlastDamage = 130f, BlastImpulse = 520f, RecoilPitch = 3.5f, MagSize = 6, ReloadTicks = AbilityDefs.Layer(LayerAct.ReloadLauncher).Ticks },
        // hand grenade (UCC Grenade item: ~15 m/s light throw); blast as the launcher's
        GunSlot.Grenade => new GunDef { IntervalTicks = AbilityDefs.Layer(LayerAct.Throw).Ticks, Damage = 60, ProjectileSpeed = 15f,
            BlastRadius = 7f, BlastDamage = 130f, BlastImpulse = 520f },
        _ => default,
    };

    public static float3 Forward(float yawDeg) { float y = math.radians(yawDeg); return new float3(math.sin(y), 0, math.cos(y)); }

    public static float3 Dir(float yawDeg, float pitchDeg)
    {
        float y = math.radians(yawDeg), p = math.radians(pitchDeg);
        return new float3(math.sin(y) * math.cos(p), math.sin(p), math.cos(y) * math.cos(p));
    }

    /// The aim pivot every world agrees on (the TP camera looks through it, so the crosshair ray is this ray).
    public const float CrouchDrop = 0.6f;       // eye / head drop when crouched (UCC HeightChange capsule 1.8 -> ~1.15)

    /// side: +1 right shoulder, -1 left (shoulder swap; eased by the camera, a sign on the wire).
    public static float3 Eye(float3 pos, float yawDeg, byte view, bool aiming, bool crouched = false, float side = 1f)
    {
        float3 f = Forward(yawDeg), r = new float3(f.z, 0, -f.x);
        float drop = crouched ? CrouchDrop : 0f;
        return view switch
        {
            ViewMode.First => pos + new float3(0, 1.62f - drop, 0) + f * 0.2f,
            ViewMode.Top => pos + new float3(0, 1.3f - drop, 0),
            _ => pos + new float3(0, 1.6f - drop, 0) + r * (side * (aiming ? 0.55f : 0.45f)),
        };
    }

    /// Head centre: the eye is moved back to the first wall between it and the head (no shooting through cover).
    public static float3 Head(float3 pos, bool crouched = false) => pos + new float3(0, crouched ? 1.6f - CrouchDrop : 1.6f, 0);

    /// Shot direction with deterministic spread: owner and server draw the same cone sample for the same shot.
    public static float3 Spread(float3 dir, float coneDeg, uint shot, int seed)
    {
        if (coneDeg <= 0) return dir;
        var rng = Unity.Mathematics.Random.CreateFromIndex(math.hash(new uint2(shot, (uint)seed)));
        float a = rng.NextFloat(0, 2 * math.PI), r = math.sqrt(rng.NextFloat()) * math.tan(math.radians(coneDeg));
        float3 up = math.abs(dir.y) > 0.95f ? new float3(1, 0, 0) : new float3(0, 1, 0);
        float3 u = math.normalize(math.cross(dir, up)), v = math.cross(u, dir);
        return math.normalize(dir + (u * math.cos(a) + v * math.sin(a)) * r);
    }

    public static float Cone(in GunDef d, bool aiming, float speed) => (aiming ? d.SpreadAim : d.SpreadHip) + d.SpreadMove * math.saturate(speed / 6f);

    /// Grenade launch from the eye along the aim (a little lift so a level shot arcs).
    public static void Launch(float3 eye, float3 dir, in GunDef d, out float3 origin, out float3 vel)
    {
        origin = eye + dir * 0.6f;
        vel = math.normalize(dir + new float3(0, 0.12f, 0)) * d.ProjectileSpeed;
    }

    public static float3 Ballistic(float3 origin, float3 vel, float t) => origin + vel * t + new float3(0, -0.5f * Gravity * t * t, 0);
}

/// On the player ghost: the equipped gun, fire timing (predicted by the owner) and the aim (for remote poses and FX).
public struct Gun : IComponentData
{
    [GhostField] public byte Slot;
    [GhostField] public byte View;
    [GhostField] public byte Aiming;
    [GhostField] public byte PendingPress;      // a trigger press held back while popping up from low cover (fires once stood)
    [GhostField] public byte Crouched;          // the shooter's stance at the tick (eye height)
    [GhostField] public uint NextTick;          // earliest tick of the next shot
    [GhostField] public uint Shots;             // shots fired so far (spread seed, FX counter)
    [GhostField] public uint LastShotTick;
    [GhostField(Quantization = 10)] public float AimYaw;    // degrees
    [GhostField(Quantization = 10)] public float AimPitch;
    [GhostField] public byte ShotSlot;          // slot of the last shot (FX after a quick switch)
    [GhostField] public byte BoomSeq;           // server: grenade explosions of this shooter so far
    [GhostField(Quantization = 100)] public float3 BoomPos;   // server: where the last one went off
    [GhostField] public byte Spent1, Spent2, Spent3;  // rounds fired from the pistol / rifle / launcher magazine (0 = full)
    [GhostField] public uint ReloadUntil;       // reloading until this tick (0 = not); switching cancels it
    [GhostField] public byte Left;              // shoulder: 1 = the eye is over the left shoulder (swap, or cover on the left side)
    public float Side => Left != 0 ? -1f : 1f;
    [GhostField] public uint ThrowTick;         // hand grenade throw started at this tick (0 = none); the release is LayerAct.Throw PhaseA later
    public byte Spent(byte slot) => slot == GunSlot.Pistol ? Spent1 : slot == GunSlot.Rifle ? Spent2 : slot == GunSlot.Launcher ? Spent3 : (byte)0;
    public void SetSpent(byte slot, byte v) { if (slot == GunSlot.Pistol) Spent1 = v; else if (slot == GunSlot.Rifle) Spent2 = v; else if (slot == GunSlot.Launcher) Spent3 = v; }
    // ammo economy (#16, Ammo.cs): the server gives guns and rounds (spawn loadout, pickups, the save); the owner predicts the reload
    [GhostField] public byte Owned;             // bit per slot (1 << GunSlot.X) the player has; fists always
    [GhostField] public ushort Reserve1, Reserve2, Reserve3;   // rounds behind the pistol / rifle / launcher magazine
    public bool Owns(byte slot) => slot == GunSlot.Fists || (slot < GunSlot.Count && (Owned & (1 << slot)) != 0);
    public ushort Reserve(byte slot) => slot == GunSlot.Pistol ? Reserve1 : slot == GunSlot.Rifle ? Reserve2 : slot == GunSlot.Launcher ? Reserve3 : (ushort)0;
    public void SetReserve(byte slot, int v) { ushort r = (ushort)math.clamp(v, 0, ushort.MaxValue); if (slot == GunSlot.Pistol) Reserve1 = r; else if (slot == GunSlot.Rifle) Reserve2 = r; else if (slot == GunSlot.Launcher) Reserve3 = r; }
}

/// Client: shots of this gun already shown.
public struct GunFx : IComponentData { public uint Shown, LastTick; public byte Init, HasMuzzle, Boom; public float3 Muzzle; }
