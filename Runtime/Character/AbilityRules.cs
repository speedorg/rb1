using Unity.Entities;
using Unity.Mathematics;
using Unity.Scripting.LifecycleManagement;

// =====================================================================================
// Ability system, step A (docs/archive/reviews/2026-12-08-ability-system/ledger.md).
// Sources: GAS tags (BlockedBy masks over owned-state bits, ledger 7), Unreal Mover modes (CharMode, ledger 1),
// BSCharacterECS ModeArbitration (one ordered start per tick), UCC ability start/stop gates (what blocks what).
// A start is allowed when (state & BlockedBy[ability]) == 0 and the archetype is granted it; otherwise the lowest
// blocking bit is the reason, which the trace ring records ("why did this not start").
// =====================================================================================

/// Startable abilities (ids for masks, the trace and the AbilityTable rows).
public static class Ab
{
    public const byte None = 0, Jump = 1, Vault = 2, Grab = 3, DropHang = 4, Ladder = 5, Climb = 6, Zip = 7, Swim = 8, Para = 9,
        Cover = 10, Roll = 11, Slide = 12, Push = 13, CarIn = 14, Pickup = 15, Takedown = 16, Crouch = 17, LetGo = 18, Throw = 19, Count = 20;
    [NoAutoStaticsCleanup]
    public static readonly string[] Names = { "none", "jump", "vault", "grab", "drophang", "ladder", "climb", "zip", "swim", "para",
        "cover", "roll", "slide", "push", "carin", "pickup", "takedown", "crouch", "letgo", "throw" };
}

/// State bits (the "owned tags"). Bit 0 = no mode, bits 1..7 the modes (1 << CharMode).
public static class AbBit
{
    public const int Act = 16, Knocked = 17, Seated = 18, Crouched = 19, Airborne = 20, Grounded = 21, Sprint = 22, NoTick = 23,
        Still = 24, Slow = 25, Standing = 26, NotGranted = 63;
    public const ulong AnyMode = 0xFEul;                                   // modes 1..7
    public const ulong ModesButCover = AnyMode & ~(1ul << CharMode.Cover);
    public static ulong M(byte mode) => 1ul << mode;
    public static ulong B(int bit) => 1ul << bit;
    public static string Name(int bit) => bit >= 0 && bit < CharMode.Count ? "mode:" + CharMode.Names[bit] : bit switch
    {
        Act => "act", Knocked => "knocked", Seated => "seated", Crouched => "crouched", Airborne => "airborne", Grounded => "grounded",
        Sprint => "sprint", NoTick => "no-tick", Still => "still", Slow => "slow", Standing => "standing", NotGranted => "not-granted", _ => "bit" + bit,
    };
}

public static class AbilityRules
{
    /// The owned-state mask of a character now. acting: an act is running (input side: CharAct.ActRunning; processor: Act != None).
    public static ulong State(in ThirdPersonCharacterControl c, bool grounded, uint tick, bool acting)
    {
        ulong s = AbBit.M(c.Mode);                                       // bit 0 = no mode
        float m = math.lengthsq(c.MoveVector);
        if (acting) s |= AbBit.B(AbBit.Act);
        if (c.Knocked != 0) s |= AbBit.B(AbBit.Knocked);
        if (c.Seated != 0) s |= AbBit.B(AbBit.Seated);
        s |= c.Crouched != 0 ? AbBit.B(AbBit.Crouched) : AbBit.B(AbBit.Standing);
        s |= grounded ? AbBit.B(AbBit.Grounded) : AbBit.B(AbBit.Airborne);
        if (c.Sprint) s |= AbBit.B(AbBit.Sprint);
        if (tick == 0) s |= AbBit.B(AbBit.NoTick);
        if (m <= 0.04f) s |= AbBit.B(AbBit.Still);
        if (m <= 0.09f) s |= AbBit.B(AbBit.Slow);
        return s;
    }

    const ulong K = 1ul << AbBit.Knocked, A = 1ul << AbBit.Act, T = 1ul << AbBit.NoTick, S = 1ul << AbBit.Seated;
    const ulong Air = 1ul << AbBit.Airborne, Gnd = 1ul << AbBit.Grounded, Cr = 1ul << AbBit.Crouched, St = 1ul << AbBit.Standing;
    const ulong Spr = 1ul << AbBit.Sprint, Still = 1ul << AbBit.Still, Slow = 1ul << AbBit.Slow;
    const ulong MCover = 1ul << CharMode.Cover, MHang = 1ul << CharMode.Hang, MLadder = 1ul << CharMode.Surface, MClimb = 1ul << CharMode.Surface,   // one SurfaceHold bit (step C)
        MSwim = 1ul << CharMode.Swim, MPara = 1ul << CharMode.Para, MZip = 1ul << CharMode.Zip, MPush = 1ul << CharMode.Push;

    /// BlockedBy per ability (GAS ActivationBlockedTags). Step A: the guards the processor and input had, as masks.
    public static ulong BlockedBy(byte ab) => ab switch
    {
        Ab.Zip or Ab.Climb => AbBit.ModesButCover | A | K | T,
        Ab.Ladder => AbBit.AnyMode | A | K | T | Air | Spr | Cr | Slow,
        Ab.Grab => AbBit.AnyMode | A | K | T | Gnd,
        Ab.DropHang => AbBit.AnyMode | A | K | T | Air | St | Still,
        Ab.Vault => MPush | A | MSwim | MZip | MClimb | Air | K | T,
        Ab.Para => Gnd | A | MHang | MLadder | MSwim | K | MZip | MClimb | MPush | T,
        Ab.Swim => A | MHang | MLadder | S | MZip | MClimb | MPush | T,
        Ab.Slide => Air | A | T | Cr | AbBit.AnyMode | K | S,
        Ab.Roll => AbBit.AnyMode | Air | A | T | K | S,
        Ab.Cover => A | AbBit.ModesButCover | K | S,
        Ab.LetGo => 1ul | (AbBit.AnyMode & ~(MHang | MLadder | MPara | MZip | MClimb | MPush)),   // requires one of those modes (bit 0 = no mode)
        Ab.Crouch => MHang | MLadder | MPara | MZip | MClimb | MPush,
        Ab.Throw => AbBit.ModesButCover | A | K | S,   // UCC Throwable item: not from a ledge / ladder / swim / car
        Ab.Jump => A | MPush | MSwim | MZip | MClimb | Air | K | T,
        _ => 0ul,
    };

    /// Granted per archetype (ledger 7): players get everything; peds (not Agile) get only what their brains drive, so
    /// they skip every auto-probe (water, parachute, ledge, ladder rays).
    public static ulong Granted(in ThirdPersonCharacterComponent cc) => cc.Agile != 0 ? ~0ul : (1ul << Ab.Jump) | (1ul << Ab.Vault);

    /// -1 = allowed; else the blocking bit (AbBit), lowest first.
    public static int Why(byte ab, ulong state, ulong granted)
    {
        if ((granted & (1ul << ab)) == 0) return AbBit.NotGranted;
        ulong b = state & BlockedBy(ab);
        return b == 0 ? -1 : math.tzcnt(b);
    }
}

/// One trace entry (ledger 11): request, refused-by (a tag bit, or a probe: 1000 + source line of the processor), start,
/// exit (1000 + the line that ended it, or a tag bit). Written only on the server and on first-time predicted ticks.
[InternalBufferCapacity(0)]
public struct AbilityTrace : IBufferElementData
{
    public uint Seq, Tick;
    public byte Kind, Id, Mode, Act;   // Id: an Ab id, or 100 + CharMode, or 200 + CharAct
    public ushort Why;
}

/// The last traced mode / act (diffed every traced tick, so starts and exits made by any system show up).
public struct AbilityTraceHead : IComponentData
{
    public uint Seq;
    public byte Mode, ModeV, Act;
    public uint ActTick;
}

public static class TraceKind
{
    public const byte Request = 1, Refused = 2, Start = 3, Exit = 4;
    public const int Capacity = 96;
    [NoAutoStaticsCleanup]
    public static readonly string[] Names = { "?", "request", "refused", "start", "exit" };

    public static void Write(DynamicBuffer<AbilityTrace> buf, ref AbilityTraceHead head, uint tick, byte kind, byte id, ushort why, byte mode, byte act)
    {
        head.Seq++;
        var e = new AbilityTrace { Seq = head.Seq, Tick = tick, Kind = kind, Id = id, Why = why, Mode = mode, Act = act };
        if (buf.Length < Capacity) buf.Add(e); else buf[(int)(head.Seq % Capacity)] = e;
    }

    /// Diff the character's mode / act against the last traced one: exits first, then starts.
    public static void Diff(DynamicBuffer<AbilityTrace> buf, ref AbilityTraceHead head, in ThirdPersonCharacterControl c, uint tick, ushort exitWhy)
    {
        if (c.Mode != head.Mode || c.ModeV != head.ModeV)
        {
            if (head.Mode != CharMode.None && c.Mode != head.Mode) Write(buf, ref head, tick, Exit, (byte)(100 + head.Mode), c.Knocked != 0 ? (ushort)AbBit.Knocked : exitWhy, c.Mode, c.Act);
            if (c.Mode != CharMode.None) Write(buf, ref head, tick, Start, (byte)(100 + c.Mode), c.ModeV, c.Mode, c.Act);
            head.Mode = c.Mode; head.ModeV = c.ModeV;
        }
        if (c.Act != head.Act || (c.Act != CharAct.None && c.ActTick != head.ActTick))
        {
            if (head.Act != CharAct.None) Write(buf, ref head, tick, Exit, (byte)(200 + head.Act), c.Knocked != 0 ? (ushort)AbBit.Knocked : exitWhy, c.Mode, c.Act);
            if (c.Act != CharAct.None) Write(buf, ref head, tick, Start, (byte)(200 + c.Act), 0, c.Mode, c.Act);
            head.Act = c.Act; head.ActTick = c.ActTick;
        }
    }

    public static string IdName(byte id) => id >= 200 ? "act:" + ActName((byte)(id - 200)) : id >= 100 ? "mode:" + (id - 100 < CharMode.Count ? CharMode.Names[id - 100] : "?") : id < Ab.Count ? Ab.Names[id] : "?";
    public static string WhyName(byte kind, ushort why) => kind == Start ? (why != 0 ? "v" + why : "") : why == 0 ? "" : why >= 1000 ? "line " + (why - 1000) : AbBit.Name(why);
    public static string ActName(byte a) => a < ActNames.Length ? ActNames[a] : "act" + a;
    [NoAutoStaticsCleanup]
    static readonly string[] ActNames = { "none", "roll", "landroll", "hardland", "vault", "carin", "carout", "coverin", "bail", "hangin", "pullup",
        "hangshift", "jacked", "ladderon", "ladderoff", "takedown", "takendown", "pickup", "slide", "shuffle" };
}
