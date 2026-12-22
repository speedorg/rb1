using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

// =====================================================================================================================
// EcsBrainSpike data layer. Every component is unmanaged (Entities 7: managed IComponentData stops worlds).
// Facts in = these components and buffers; the managed BS Brain core only reads them in BrainHost (server, promoted NPCs).
// Actions out = MoveCmd / AttackCmd / Speech / gossip, dispatch and heat buffers, written by BrainHost, executed in Burst.
// =====================================================================================================================

namespace ViceLife
{
    public enum ActorKind : byte { Player, Ped, Cop, Detective, Gang, Driver, Car }
    public enum BrainType : byte { None, Ped, Cop, Detective, Gang, Driver }

    /// Persistent id (survives promote/demote): one world-local counter (PedSystem.NextPid, from 1000) for every actor; search areas 900000+.
    public struct Pid : IComponentData { public int Value; }

    public struct Actor : IComponentData
    {
        [Unity.Netcode.GhostField] public ActorKind Kind;   // replicated: clients tint characters by kind
        public byte Faction;        // 0 civil, 1 police, 2 gang A, 3 player
        public byte District;
        public byte Armed;
    }

    public struct Vel : IComponentData { public float3 Value; }
    public struct Health : IComponentData { public float Hp, Max; }

    /// When this actor last committed a crime (seen by a witness inside CrimeWindow s = "crime" fact).
    public struct CrimeFlag : IComponentData { public float LastT; public byte What; }

    // ------------------------------------------------------------------ brains and promotion
    public struct Brainy : IComponentData
    {
        public BrainType Brain;
        public byte Pinned;         // scenarios: always promoted
        public float Score;         // last promotion score
        public float InterestT;     // time of the last event that made this NPC interesting
    }
    /// Enabled = a managed BS Brain agent drives this NPC (slot into BrainHost.Agents).
    public struct Promoted : IComponentData, IEnableableComponent { }
    public struct BrainSlot : IComponentData { public int Slot; public byte Bucket; public byte StateTag; }
    /// Event-driven ticks: Burst hash of every fact an idle brain could react to; Due = it changed since the last bucket visit.
    public struct Wake : IComponentData { public uint Sig; public byte Due; }

    // ------------------------------------------------------------------ perception (Burst, Unity Physics LOS)
    [InternalBufferCapacity(12)]
    public struct Perceived : IBufferElementData
    {
        public Entity E; public int Pid; public ActorKind Kind; public float Dist; public byte Los;
        public float Crime;         // 1 = seen committing a crime in the last CrimeWindow s
        public float Known;         // memory strength of a crime/sighting by this pid (decayed)
        public float Wanted;        // police stars of this pid
        public float Speed; public byte Cop; public byte Hostile; public byte Siren;
    }
    public struct Heard : IComponentData { public float3 Pos; public float T; public byte Kind; public int SourcePid; public float CarT; public float3 CarPos; }

    public enum NoiseKind : byte { None, Gunshot, Crash, Siren, Fight, Scream }
    [InternalBufferCapacity(0)]
    public struct NoiseEvent : IBufferElementData { public float3 Pos; public float Radius, T; public NoiseKind Kind; public int SourcePid; }

    // ------------------------------------------------------------------ memory
    public enum MemWhat : byte { None, Crime, Sighting, Gossip, Attacked }
    /// A small ring of remembered events per NPC (who, what, where, when, strength; strength decays with MemTau).
    [InternalBufferCapacity(8)]
    public struct MemoryRec : IBufferElementData { public int Who; public MemWhat What; public float3 Where; public float When, Strength; }
    public struct MemoryCursor : IComponentData { public byte Next; public float GossipSeenT; }

    /// District gossip (singleton buffer): witness reports and sightings anyone in the district can learn.
    [InternalBufferCapacity(0)]
    public struct Gossip : IBufferElementData { public byte District; public int Who; public MemWhat What; public float3 Where; public float When, Strength; public int Teller; }

    // ------------------------------------------------------------------ police heat and case file (singleton buffers)
    [InternalBufferCapacity(0)]
    public struct HeatRec : IBufferElementData { public int Offender; public float Heat, Stars, CopSeenT, LastCrimeT; public float3 LastKnown; }
    [InternalBufferCapacity(0)]
    public struct Evidence : IBufferElementData { public int Suspect; public float3 Pos; public float T, W, Wid; public byte Kind; }   // W: where (searching lowers it), Wid: who
    /// Top search areas from the case file (CaseAreaSystem, Burst): id 900000 + cell.
    [InternalBufferCapacity(0)]
    public struct AreaCell : IBufferElementData { public int Id; public float3 Center; public float P; }
    [InternalBufferCapacity(0)]
    public struct DispatchCall : IBufferElementData { public float3 Pos; public float T; public int Suspect; public int Caller; public byte Kind; }

    // ------------------------------------------------------------------ groups (gang slots)
    public struct GroupMember : IComponentData { public int Group; public int Index; }
    [InternalBufferCapacity(0)]
    public struct GroupRec : IBufferElementData { public int Group; public Entity Target; public int TargetPid; public int Count; public float TurnT; public int TurnBase; }
    public struct SlotFact : IComponentData { public float3 Slot; public byte MyTurn; public Entity Target; public int TargetPid; }

    // ------------------------------------------------------------------ actions out
    public enum MoveMode : byte { Lane, Point, Flee, Stop, Enter, Drive, Panic }
    public enum DriveMode : byte { Lanes, To, Flee, Chase, PullOver, Stop }
    public struct MoveCmd : IComponentData
    {
        public MoveMode Mode; public DriveMode Drive;
        public int Inv;             // brain invocation this command answers (0 = default behaviour)
        public Entity Target; public float3 Point; public float Speed, Stop, Dist;
        public byte Run;            // 1 run speed
    }
    public struct AttackCmd : IComponentData { public int Inv; public Entity Target; public float Windup; public uint PressTick; public byte Pressed, Hit; }
    [InternalBufferCapacity(4)]
    public struct ActResult : IBufferElementData { public int Inv; public byte Ok; }
    public struct Speech : IComponentData { public ushort Line; public float Until; public uint Count; }

    // ------------------------------------------------------------------ locomotion
    public struct LaneWalk : IComponentData { public int Block; public float S; public float Dir; }   // Vice ped ring (Lanes): block, arc length, direction (0 = re-project)
    [InternalBufferCapacity(6)]
    public struct RoutePt : IBufferElementData { public float3 P; }
    public struct Route : IComponentData { public float3 Goal; public byte Index; public byte Valid; }

    public struct Car : IComponentData
    {
        public float Speed, TargetSpeed; public float3 Dir; public int2 Next;  // next intersection
        public float3 Track;        // position on the street centre line (the car drives LaneOff m to its right)
        public float Crashed;       // time of the last hit (noise "crash")
        public Entity Driver; public byte Siren; public byte Police; public float Curb;
    }
    public struct InCar : IComponentData { public Entity Car; public Entity Owned; }
    /// Driver facts from perception: a police siren close by, something in the way ahead.
    public struct DriveFacts : IComponentData { public byte Siren, Blocked; public float SirenDist; }
    /// The player's car under the Driver brain ("autopilot"): destination.
    public struct Autopilot : IComponentData { public float3 Dest; public byte On; }

    // ------------------------------------------------------------------ world singletons
    /// Enabled = Life moves this character (MoveCmd -> character MoveVector); disabled = the ambient PedSystem walks it.
    public struct LifeSteer : IComponentData, IEnableableComponent { }
    /// A persistent Life NPC (cop, detective, gang): never demoted to a pedestrian row.
    public struct LifeNpc : IComponentData { public ActorKind Kind; }
    /// Server-only NPC driver of a promoted traffic car (no body; rides the car).
    public struct DriverOf : IComponentData { public Entity Car; public int Row; }

    public struct SimClock : IComponentData { public float T; public float Dt; public uint Frame; }
    public struct LifeConfig : IComponentData
    {
        public int Budget;              // promoted brains at most
        public byte Buckets;            // brain ticks spread over this many frames (60 Hz / 6 = 10 Hz)
        public float PerceiveRange, Fov, MemTau, EvidenceTau, CrimeWindow, PromoteEvery, PromoteRange;
        public byte RecordAll;
        public float WakeMaxSleep;      // idle brains whose facts did not change tick at most this often (s); 0 = every bucket visit
        public float LosCacheS, LosTol; // reuse a pair's line of sight this long (s) while both ends moved less than LosTol (m); 0 = off
        public static LifeConfig Default => new LifeConfig
        {
            Budget = 60, Buckets = 6, PerceiveRange = 30, Fov = 140, MemTau = 900, EvidenceTau = 240, CrimeWindow = 3,
            PromoteEvery = 0.5f, PromoteRange = 80, WakeMaxSleep = 1f, LosCacheS = 0.5f, LosTol = 0.75f,
        };
    }
    public struct GridItem { public Entity E; public int Pid; public float3 Pos; public float3 Vel; public ActorKind Kind; public byte Faction; public byte Armed; public byte Siren; public float CrimeT; public Entity Car; }
    public struct SpatialGrid : IComponentData { public NativeParallelMultiHashMap<int, GridItem> Map; public NativeParallelHashMap<Entity, float3> Pos; public float Cell; }
    public struct IdMap : IComponentData { public NativeParallelHashMap<int, Entity> Map; }

    /// Profile counters (ms) per system bucket, summed; Bench reads and resets.
    public struct Profile : IComponentData
    {
        public double GridMs, PerceptionMs, HearingMs, PromoteMs, BrainMs, ActionMs, DataMs;
        public long BrainGc, BrainTicks, Raycasts, Promotions, Demotions, PromoteGc, LosHits, TicksSlept;
        public int Frames;
    }
}
