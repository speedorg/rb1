using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Ability system, step B (ledger 1, 9): the timed acts are data rows. One AbilityTable asset
// (Assets/Vice/Resources/AbilityTable.asset) holds every act row (ticks, phase windows, path shape, sweep, facing,
// flags) and the melee rows (timing windows, hit sphere path); it is baked to a blob at load and on every inspector /
// AnimLab edit (OnValidate), so tuning applies live in Play. Code holds no timing constants: DefaultAct / DefaultMelee
// only seed a new asset and stand in when none is loaded (batch tests).
// Sources: UCC ability inspector (one list of abilities, one asset), GC2 "tick deadlines as data", Unreal Mover layered
// moves (timed path shapes), the GAS ability asset (permissions as data).
// =====================================================================================

public static class ActPath
{
    public const byte None = 0, Arc = 1, EaseFlat = 2, Ease = 3, OutThenDown = 4, RiseThenStep = 5, AlignHold = 6, FaceOnly = 7, Typed = 8;
}

public static class ActSweep { public const byte None = 0, Stand = 1, StandStatic = 2, Crouch = 3, CrouchStatic = 4; }
public static class ActFace { public const byte None = 0, Wall = 1, Dir = 2, NegDir = 3; }

[Flags]
public enum ActFlags : byte { None = 0, Airborne = 1, EndSnap = 2, AllowFire = 4, HoldOnBlock = 8, TrackAfterAlign = 16, Crouched = 32 }

/// One timed act (blittable: baked into the blob as is). Variant = ActLen (0 / 1+); "Alt" fields apply to variant >= 1.
[Serializable]
public struct ActDef
{
    [Tooltip("Ticks at 60 Hz (the clip is fitted to this: lower = faster clip)")] public ushort Ticks;
    [Tooltip("Ticks for variant 1 (drop-to-hang, ladder from the top); 0 = Ticks")] public ushort AltTicks;
    [Tooltip("Phase window A end (ticks): align / walk-to-door / step-in")] public ushort PhaseA;
    [Tooltip("Phase window B (ticks): grab / kill / kick-out length")] public ushort PhaseB;
    public byte Path, AltPath, Sweep, AltSweep, Face;
    public ActFlags Flags;
    [Tooltip("Mode cleared when the act is aborted (knocked, blocked): CharMode")] public byte ClearMode;
    [Tooltip("Mode entered when the act ends, with the act's variant (cover-in -> cover): CharMode")] public byte EndMode;
    [Tooltip("Speed along ActDir when the act ends (vault)")] public float ExitSpeed;
    [Tooltip("Stand this far back from ActPos along ActDir (pickup)")] public float StandBack;
    [Tooltip("Rise share of the act (pull-up): rise first, then step over")] public float RiseFrac;
    [Tooltip("Entry speed gate (slide: the least ground speed that starts it)")] public float MinSpeed;
    [Tooltip("Entry speed cap (slide: the speed it keeps at most)")] public float MaxSpeed;
}

/// A melee move's timing and hit sphere path (AnimLab: Phases = Startup / Active / Recovery, Volumes = the hit sphere).
[Serializable]
public struct MeleeRow
{
    public string Name;
    public ushort Startup, Active, Recovery, CancelBegin, CancelEnd;
    [Range(0, 1)] public float ClipHit;
    public Vector3 HitFrom, HitTo;
    public float HitRadius;
}

[Serializable]
public struct ActRow { public string Name; public ActDef Def; }

/// Upper-body layered moves (Unreal Mover layered move / UCC item abilities): they run over locomotion on the upper-body
/// mask and never own the body. Id = LayerAct.
public static class LayerAct { public const byte ReloadPistol = 0, ReloadRifle = 1, ReloadLauncher = 2, Throw = 3, Count = 4; }

[Serializable]
public struct LayerDef
{
    [Tooltip("Ticks at 60 Hz; the clip is fitted to this")] public ushort Ticks;
    [Tooltip("Event tick (throw: the release, from the UCC clip's Use event at 0.61)")] public ushort PhaseA;
}

[Serializable]
public struct LayerRow { public string Name; public LayerDef Def; }

/// Mode-side timing (sustained modes that still have a timed part).
[Serializable]
public struct ModeDefs { public ushort PushAlign; public SurfaceDef Ladder, Wall; public BreathDef Breath; }

/// Breath under water (GTA V / SA lung capacity): air drains while diving, refills at the surface; out of air, health
/// drains until death. Data only (no HUD yet): ability.trace shows the air left.
[Serializable]
public struct BreathDef
{
    [Tooltip("Seconds of air when full")] public float Seconds;
    [Tooltip("Seconds of air regained per second out of the water's depth")] public float Refill;
    [Tooltip("Health lost per second once out of air")] public float DrownDps;
}

/// SurfaceHold (step C; UCC Climbing / Invector FreeClimb numbers): one mode, one function, two parameter sets.
[Serializable]
public struct SurfaceDef
{
    [Tooltip("Physics material custom tag of the surface")] public byte Tag;
    [Tooltip("1: the stick shimmies sideways (wall); 0: up / down only (ladder)")] public byte Side;
    [Tooltip("Act at the top (LadderOff / PullUp) and its variant")] public byte TopAct, TopVariant;
    public float Gap, Reach, Speed, Dead, HandsY, FeetY, TopY, TopBack, PushOut, PushUp;
}

/// Seat rows (bike / boat pass): one row per seat a character can take, id = ThirdPersonCharacterControl.SeatSide.
/// Door = where the character stands to get on / off, Seat = where it sits, both local to the vehicle's box centre;
/// Ride = the box centre's height above the ground at the door (the door point is put on that ground). The CarIn /
/// CarOut acts walk between them. SeatId.FarSide on SeatSide = the same seat left by the mirrored door.
public static class SeatId { public const byte Driver = 0, Passenger = 1, Rider = 2, Helm = 3, Count = 4, FarSide = 0x10, Mask = 0x0F; }

[Serializable]
public struct SeatDef
{
    [Tooltip("Stand point to get on / off, local to the vehicle box centre (y ignored: put on the ground)")] public float3 Door;
    [Tooltip("Sitting point of the character's feet origin, local to the vehicle box centre")] public float3 Seat;
    [Tooltip("Box centre height above the door's ground (car 0.86); negative = the door is above the centre (boat deck)")] public float Ride;
}

[Serializable]
public struct SeatRow { public string Name; public SeatDef Def; }

public struct AbilityBlob
{
    public BlobArray<ActDef> Acts;
    public BlobArray<LayerDef> Layers;
    public ModeDefs Modes;
    public BlobArray<SeatDef> Seats;
}

[CreateAssetMenu(menuName = "Vice/Ability Table")]
public partial class AbilityTable : ScriptableObject
{
    public ActRow[] Acts = Array.Empty<ActRow>();
    public MeleeRow[] Melee = Array.Empty<MeleeRow>();
    public LayerRow[] Layers = Array.Empty<LayerRow>();
    public ModeDefs Modes = ActDefaults.Modes();
    public SeatRow[] Seats = Array.Empty<SeatRow>();

    [AutoStaticsCleanup]
    static AbilityTable s_Loaded;
    /// The loaded asset (Resources/AbilityTable), else null (defaults).
    public static AbilityTable Loaded => s_Loaded;

    void OnValidate() { if (s_Loaded == this || s_Loaded == null) Apply(this); }

    /// Load the asset and bake it (call from any managed code before the first sim tick; cheap when done).
    public static void EnsureLoaded()
    {
        if (s_Loaded != null && AbilityDefs.Ready) return;
        var t = Resources.Load<AbilityTable>("AbilityTable");
        if (t == null) t = CreateDefault();
        Apply(t);
    }

    public static void Apply(AbilityTable t)
    {
        s_Loaded = t;
        var b = new BlobBuilder(Allocator.Temp);
        ref var root = ref b.ConstructRoot<AbilityBlob>();
        var arr = b.Allocate(ref root.Acts, CharAct.Count);
        for (byte a = 0; a < CharAct.Count; a++) arr[a] = DefaultAct(a);
        foreach (var r in t.Acts)
        {
            int i = Array.IndexOf(ActNamesList, r.Name);
            if (i < 0) continue;
            var d = r.Def;
            if (d.MaxSpeed == 0 && d.MinSpeed == 0) { var dd = DefaultAct((byte)i); d.MinSpeed = dd.MinSpeed; d.MaxSpeed = dd.MaxSpeed; if (d.ExitSpeed == 0) d.ExitSpeed = dd.ExitSpeed; }   // fields an older asset does not have yet
            arr[i] = d;
        }
        var lay = b.Allocate(ref root.Layers, LayerAct.Count);
        for (byte l = 0; l < LayerAct.Count; l++) lay[l] = ActDefaults.Layer(l);
        if (t.Layers != null)
            foreach (var r in t.Layers) { int i = Array.IndexOf(LayerNamesList, r.Name); if (i >= 0 && r.Def.Ticks > 0) lay[i] = r.Def; }
        var seats = b.Allocate(ref root.Seats, SeatId.Count);
        for (byte i = 0; i < SeatId.Count; i++) seats[i] = ActDefaults.Seat(i);
        if (t.Seats != null)
            foreach (var r in t.Seats) { int i = Array.IndexOf(SeatNamesList, r.Name); if (i >= 0 && math.lengthsq(r.Def.Door) > 0f) seats[i] = r.Def; }
        root.Modes = t.Modes;
        var dm = ActDefaults.Modes();   // fields an older asset does not have yet
        if (root.Modes.PushAlign == 0) root.Modes.PushAlign = dm.PushAlign;
        if (root.Modes.Ladder.Speed == 0) root.Modes.Ladder = dm.Ladder;
        if (root.Modes.Wall.Speed == 0) root.Modes.Wall = dm.Wall;
        if (root.Modes.Breath.Seconds == 0) root.Modes.Breath = dm.Breath;
        AbilityDefs.Set(b.CreateBlobAssetReference<AbilityBlob>(Allocator.Persistent));   // the old blob is kept (jobs may read it); edits are rare
        b.Dispose();
        MeleeTable.Invalidate();
    }

    [NoAutoStaticsCleanup]
    public static readonly string[] ActNamesList = { "none", "roll", "landroll", "hardland", "vault", "carin", "carout", "coverin", "bail", "hangin", "pullup",
        "hangshift", "jacked", "ladderon", "ladderoff", "takedown", "takendown", "pickup", "slide", "shuffle" };
    [NoAutoStaticsCleanup]
    public static readonly string[] LayerNamesList = { "reload_pistol", "reload_rifle", "reload_launcher", "throw" };
    [NoAutoStaticsCleanup]
    public static readonly string[] SeatNamesList = { "driver", "passenger", "rider", "helm" };

    public static AbilityTable CreateDefault()
    {
        var t = CreateInstance<AbilityTable>();
        t.name = "AbilityTable (defaults)";
        t.Acts = new ActRow[CharAct.Count - 1];
        for (byte a = 1; a < CharAct.Count; a++) t.Acts[a - 1] = new ActRow { Name = ActNamesList[a], Def = DefaultAct(a) };
        t.Melee = MeleeTable.DefaultRows();
        t.Layers = new LayerRow[LayerAct.Count];
        for (byte l = 0; l < LayerAct.Count; l++) t.Layers[l] = new LayerRow { Name = LayerNamesList[l], Def = ActDefaults.Layer(l) };
        t.Seats = new SeatRow[SeatId.Count];
        for (byte i = 0; i < SeatId.Count; i++) t.Seats[i] = new SeatRow { Name = SeatNamesList[i], Def = ActDefaults.Seat(i) };
        return t;
    }

    public static ActDef DefaultAct(byte a) => ActDefaults.Get(a);
}

public static class ActDefaults
{
    public static ModeDefs Modes() => new ModeDefs
    {
        PushAlign = 12,
        Ladder = new SurfaceDef { Tag = CharAct.LadderTag, Side = 0, TopAct = CharAct.LadderOff, TopVariant = 0, Gap = 0.42f, Reach = 0.82f, Speed = 1.6f, Dead = 0.1f,
            HandsY = 1.5f, FeetY = 0.3f, TopY = 1.9f, TopBack = 0.5f, PushOut = 2.5f, PushUp = 2f },
        Wall = new SurfaceDef { Tag = CharAct.ClimbTag, Side = 1, TopAct = CharAct.PullUp, TopVariant = 2, Gap = 0.4f, Reach = 1.05f, Speed = 1.0f, Dead = 0.2f,
            HandsY = 1.6f, FeetY = 0.5f, TopY = 1.95f, TopBack = 0.45f, PushOut = 3f, PushUp = 2f },
        Breath = new BreathDef { Seconds = 30f, Refill = 5f, DrownDps = 10f },   // agent default, owner may overrule
    };

    /// Layer seeds: the weapon-handling pass reload times (UCC Reload / GTA V), the UCC frag grenade light throw.
    public static LayerDef Layer(byte l) => l switch
    {
        LayerAct.ReloadPistol => new LayerDef { Ticks = 78 },
        LayerAct.ReloadRifle => new LayerDef { Ticks = 126 },
        LayerAct.ReloadLauncher => new LayerDef { Ticks = 160 },
        LayerAct.Throw => new LayerDef { Ticks = 72, PhaseA = 44 },
        _ => default,
    };

    /// Seat seeds: car driver / passenger (slice 9 numbers), bike rider (astride the centre line, on from the left like
    /// GTA), boat helm (stand on the deck edge, left side, aft of the middle).
    public static SeatDef Seat(byte s) => s switch
    {
        SeatId.Driver => new SeatDef { Door = new float3(-1.3f, 0f, 0.1f), Seat = new float3(-0.4f, -0.3f, 0.1f), Ride = 0.86f },
        SeatId.Passenger => new SeatDef { Door = new float3(1.3f, 0f, 0.1f), Seat = new float3(0.4f, -0.3f, 0.1f), Ride = 0.86f },
        SeatId.Rider => new SeatDef { Door = new float3(-0.85f, 0f, -0.1f), Seat = new float3(0f, -0.3f, -0.15f), Ride = 0.64f },
        SeatId.Helm => new SeatDef { Door = new float3(-1.25f, 0f, -0.2f), Seat = new float3(0f, -0.05f, -0.45f), Ride = -0.3f },
        _ => default,
    };

    /// The seed values (the numbers the hard-coded slices used: BSCharacter main 30 Hz doubled, UCC / Invector clips).
    public static ActDef Get(byte a)
    {
        const ActFlags Air = ActFlags.Airborne, Snap = ActFlags.EndSnap;
        switch (a)
        {
            case CharAct.Roll: case CharAct.LandRoll: return new ActDef { Ticks = 32, Flags = ActFlags.Crouched };
            case CharAct.HardLand: return new ActDef { Ticks = 30 };
            case CharAct.Vault: return new ActDef { Ticks = 36, Path = ActPath.Arc, Flags = Air | ActFlags.Crouched, ExitSpeed = 4f };
            case CharAct.CarIn: return new ActDef { Ticks = 124, PhaseA = 24, Path = ActPath.Typed };
            case CharAct.CarOut: return new ActDef { Ticks = 90, Path = ActPath.Typed };
            case CharAct.CoverIn: return new ActDef { Ticks = 16, Path = ActPath.EaseFlat, Face = ActFace.NegDir, EndMode = CharMode.Cover };
            case CharAct.Bail: return new ActDef { Ticks = 150 };
            case CharAct.HangIn: return new ActDef { Ticks = 14, AltTicks = 64, Path = ActPath.Ease, AltPath = ActPath.OutThenDown, Sweep = ActSweep.Stand, AltSweep = ActSweep.Stand, Face = ActFace.Wall, Flags = Air | Snap, ClearMode = CharMode.Hang };
            case CharAct.PullUp: return new ActDef { Ticks = 70, Path = ActPath.RiseThenStep, AltPath = ActPath.RiseThenStep, Sweep = ActSweep.Crouch, AltSweep = ActSweep.CrouchStatic, Flags = Air | Snap | ActFlags.Crouched, RiseFrac = 0.55f };
            case CharAct.HangShift: return new ActDef { Ticks = 60, Path = ActPath.Ease, AltPath = ActPath.Ease, Sweep = ActSweep.Stand, AltSweep = ActSweep.Stand, Face = ActFace.Wall, Flags = Air | Snap, ClearMode = CharMode.Hang };
            case CharAct.Jacked: return new ActDef { Ticks = 124, PhaseA = 100, Path = ActPath.Typed };   // align (CarIn.PhaseA) + kick-out (PhaseA here)
            case CharAct.LadderOn: return new ActDef { Ticks = 50, AltTicks = 72, Path = ActPath.Ease, AltPath = ActPath.OutThenDown, Sweep = ActSweep.StandStatic, AltSweep = ActSweep.StandStatic, Face = ActFace.Wall, Flags = Air | Snap, ClearMode = CharMode.Surface };
            case CharAct.LadderOff: return new ActDef { Ticks = 80, Path = ActPath.RiseThenStep, AltPath = ActPath.RiseThenStep, Sweep = ActSweep.CrouchStatic, AltSweep = ActSweep.CrouchStatic, Flags = Air | Snap | ActFlags.Crouched, RiseFrac = 0.55f };
            case CharAct.Takedown: return new ActDef { Ticks = 195, PhaseA = 16, PhaseB = 130, Path = ActPath.AlignHold, Sweep = ActSweep.StandStatic, Face = ActFace.Dir, Flags = ActFlags.HoldOnBlock | ActFlags.TrackAfterAlign };
            case CharAct.TakenDown: return new ActDef { Ticks = 195, PhaseB = 130, Path = ActPath.FaceOnly, Face = ActFace.Dir };
            case CharAct.Pickup: return new ActDef { Ticks = 54, PhaseA = 14, PhaseB = 36, Path = ActPath.AlignHold, Sweep = ActSweep.StandStatic, Face = ActFace.Dir, Flags = ActFlags.HoldOnBlock, StandBack = 0.45f };
            case CharAct.Slide: return new ActDef { Ticks = 42, Flags = ActFlags.Crouched, MinSpeed = 4.5f, MaxSpeed = 9f, ExitSpeed = 1.5f };   // UCC Slide-like: keep entry speed, bleed to ExitSpeed
            case CharAct.Shuffle: return new ActDef { Ticks = 50, Path = ActPath.Typed };
            default: return default;
        }
    }
}

/// Burst-side access to the baked table (SharedStatic: the same blob for every world in the process).
public static class AbilityDefs
{
    struct Key { }
    [NoAutoStaticsCleanup]   // a process handle; AbilityTable.EnsureLoaded rebakes it each Play
    static readonly SharedStatic<BlobAssetReference<AbilityBlob>> s_Blob = SharedStatic<BlobAssetReference<AbilityBlob>>.GetOrCreate<Key>();

    public static bool Ready => s_Blob.Data.IsCreated;
    public static void Set(BlobAssetReference<AbilityBlob> b) => s_Blob.Data = b;

    public static ActDef Act(byte a)
    {
        var b = s_Blob.Data;
        return b.IsCreated && a < b.Value.Acts.Length ? b.Value.Acts[a] : ActDefaults.Get(a);
    }

    public static LayerDef Layer(byte l)
    {
        var b = s_Blob.Data;
        return b.IsCreated && l < b.Value.Layers.Length ? b.Value.Layers[l] : ActDefaults.Layer(l);
    }

    public static ModeDefs Modes => s_Blob.Data.IsCreated ? s_Blob.Data.Value.Modes : ActDefaults.Modes();

    /// The seat row for a SeatSide (FarSide: the door mirrored through the centre line).
    public static SeatDef Seat(byte side)
    {
        var b = s_Blob.Data;
        int i = side & SeatId.Mask;
        var d = b.IsCreated && i < b.Value.Seats.Length ? b.Value.Seats[i] : ActDefaults.Seat((byte)i);
        if ((side & SeatId.FarSide) != 0) d.Door.x = -d.Door.x;
        return d;
    }
}

/// Loads the table in every world before the sim runs (server, clients, local).
[WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation | WorldSystemFilterFlags.ThinClientSimulation)]
public partial class AbilityTableSystem : SystemBase
{
    protected override void OnCreate() { AbilityTable.EnsureLoaded(); Enabled = false; }
    protected override void OnUpdate() { }
}
