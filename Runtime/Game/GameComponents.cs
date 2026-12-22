using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;

// =====================================================================================
// Vice game data shared by server and client. Ghost prefabs are built by code (GamePrefabs), identically in every world.
// =====================================================================================

/// Player input, sent client -> server every tick (redundantly, see the fork's input switches).
public struct CharInput : IInputComponentData
{
    public float2 Move;   // world XZ, camera-relative already applied, length <= 1
    public InputEvent Jump;
    public InputEvent Interact;                // enter / exit car
    public byte Sprint;
    public InputEvent Attack;                  // jab chain / sprint attack / stomp
    public InputEvent Kick;
    public InputEvent Dodge;
    public byte Block;                         // held
    // guns and views (CharLab): aim from the eye point (GunDefs.Eye) in world degrees, yaw 0 = +Z, pitch + = up
    public float AimYaw, AimPitch;
    public byte Aim;                           // held: strafe facing the aim, aim camera, tight spread, walk
    public byte Fire;                          // held (auto weapons)
    public InputEvent FirePress;               // pressed (semi-auto, grenade)
    public byte Weapon;                        // wanted slot (GunSlot)
    public byte View;                          // ViewMode: eye point and facing rules
    public InputEvent Crouch;                  // toggle (X / pad R3)
    public InputEvent Cover;                   // take / leave cover (Q / pad B with a gun; with fists Q stays the kick)
    public InputEvent Reload;                  // R / pad X with a gun
    public byte Shoulder;                      // 1 = left shoulder (Z toggles)
    public InputEvent Throw;                   // T / middle mouse / pad LB with a gun: hand grenade
    public InputEvent Passenger;               // G / pad d-pad down: get in as the passenger; seated passenger: shuffle over to a free driver seat
}

public struct PlayerTag : IComponentData { }

/// A pushable crate (slice 11 part 3): an interpolated ghost with a kinematic box body; the server moves it from its pusher.
public struct PushCrate : IComponentData { }

/// The car a player sits in (Entity.Null = on foot). Server writes, replicated.
public struct PlayerSeat : IComponentData { [GhostField] public Entity Car; }

/// A drivable car ghost (player cars and promoted traffic).
public struct ViceCar : IComponentData
{
    [GhostField] public byte Kind;        // 0 player car, 1 promoted traffic
    [GhostField] public byte Color;
    [GhostField] public Entity Driver;    // server: who drives it
    [GhostField] public Entity Passenger; // server: who sits beside the driver (slice 9 part 2)
}

/// Four recent hits, missing parts and 48 quantized node offsets for join/gap recovery.
public struct DamageNet : IComponentData
{
    [GhostField] public uint Seq;
    [GhostField] public ulong H0;
    [GhostField] public ulong H1;
    [GhostField] public ulong H2;
    [GhostField] public ulong H3;
    [GhostField] public byte DetachedMask;
    [GhostField] public ulong B0;
    [GhostField] public ulong B1;
    [GhostField] public ulong B2;
    [GhostField] public ulong B3;
    [GhostField] public ulong B4;
    [GhostField] public ulong B5;
    [GhostField] public ulong B6;
    [GhostField] public ulong B7;
    [GhostField] public ulong B8;
    [GhostField] public ulong B9;
    [GhostField] public ulong B10;
    [GhostField] public ulong B11;
    [GhostField] public ulong B12;
    [GhostField] public ulong B13;
    [GhostField] public ulong B14;
    [GhostField] public ulong B15;
    [GhostField] public ulong B16;
    [GhostField] public ulong B17;
}

/// Traffic car on the lane graph (row and dummy level): a dead-reckoning keyframe of the server's IDM row
/// (lane, front-bumper arc length S0 at Tick0, speed, announced next lane). The server rewrites it only when the
/// dead-reckoned pose drifts (TrafficSystem), so most rows send nothing most ticks.
public struct TrafficRow : IComponentData
{
    [GhostField] public ushort Lane;
    [GhostField] public short Next;
    [GhostField(Quantization = 100)] public float S0;
    [GhostField] public uint Tick0;
    [GhostField(Quantization = 100)] public float Speed;
    [GhostField] public byte Color;
    public int Row;                          // server: index in TrafficSim.Rows
    public uint Key;                         // server: tick of the last keyframe
}

/// Server: a promoted traffic car driven by the row's lane and IDM acceleration (Promoter.Drive).
public struct AutoPilot : IComponentData
{
    public int Row;
    // Life: the NPC driver's order (ViceLife.DriveMode: 0 lanes, 1 to, 2 flee, 3 chase, 4 pull over, 5 stop), its goal, fast
    public byte Order, Fast;
    public float3 Goal;
}

/// Player: police stars (Life heat), for the HUD.
public struct Wanted : IComponentData { [GhostField] public byte Stars; }

/// Pedestrian on a sidewalk ring (row level). Speed < 0 walks counter-clockwise.
public struct PedRow : IComponentData
{
    [GhostField] public ushort Block;
    [GhostField(Quantization = 100)] public float S0;
    [GhostField] public uint Tick0;
    [GhostField(Quantization = 100)] public float Speed;
    [GhostField] public byte Look;
    public int Pid;          // server: Life person id (kept across row <-> full)
}

/// Full pedestrian (near players): a Character Controller capsule walking its ring; ragdolls on car hits.
public struct PedWalker : IComponentData
{
    [GhostField] public ushort Block;
    [GhostField] public sbyte Dir;
    [GhostField] public byte Look;
    public float CalmTime;   // server: seconds with no player near (demote)
    public float S;          // server: arc length on the ring
    public float Speed;      // server: m/s along the ring (>0)
    public int Pid;          // server: Life person id
}

/// Client/host: row or ghost has a physics body for collisions (dummy level).
public struct LaneBody : IComponentData { }

/// Server: per connection.
public struct PlayerLink : IComponentData { public Entity Player, Car; }

public struct GamePrefabs : IComponentData
{
    public Entity Player, Car, TrafficRow, PedRow, PedFull, Crate, CashPickup;
    public Entity RccSedan;
    public bool UseRccSedanForPlayerCars; // server spawn choice; the spawned ghost type selects the row on clients
    public Entity Bike, Boat;   // first drafts (VehicleTypes.cs)
    public Entity WeaponPickup;   // gun / ammo pickups (#16, Ammo.cs)
    public Entity Shop;           // gun shop markers (#22, Shop.cs)
}

/// Gameplay tuning (console: tune <name> <value>; saved to tuning.json).
public struct GameTuning : IComponentData
{
    public float TrafficDensity;      // 0..1 of ViceArgs.Traffic wanted alive
    public float PedDensity;          // 0..1 of ViceArgs.Peds
    public float LaneBodyRadius;      // m: rows inside get a kinematic body (server: any player; client: local player)
    public float PedFullRadius;       // m: rows inside become full pedestrians
    public float PedRowRadius;        // m: full pedestrians beyond this (and calm) go back to rows
    public float RelevancyRadius;     // m: rows/peds farther than this are not sent
    public float DemoteCalmSeconds;
    public float CarHitMinSpeed;      // m/s relative speed for a car to knock a character
    public float EnterCarRadius;

    public static GameTuning Default => new GameTuning
    {
        TrafficDensity = 1f, PedDensity = 1f, LaneBodyRadius = 120f, PedFullRadius = 35f, PedRowRadius = 50f,
        RelevancyRadius = 350f, DemoteCalmSeconds = 6f, CarHitMinSpeed = 2.5f, EnterCarRadius = 4f,
    };
}

/// Server: first frame everything is loaded; spawning starts then.
public struct GameReady : IComponentData { public uint Tick; }

public static class ViceKinds { public const byte Player = 1, Car = 2, Traffic = 3, Ped = 4, PedRow = 5; }
