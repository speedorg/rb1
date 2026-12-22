using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Physics.Systems;

public static class DamageWire
{
    public static ulong Pack(in DamageHit h) =>
        (ulong)h.Seq | (ulong)h.Px << 8 | (ulong)h.Py << 16 | (ulong)h.Pz << 24 | (ulong)h.DirU << 32 | (ulong)h.DirV << 40 | (ulong)h.Mag << 48 | (ulong)h.Detached << 56;

    public static DamageHit Unpack(ulong v) => new DamageHit
    {
        Seq = (byte)v, Px = (byte)(v >> 8), Py = (byte)(v >> 16), Pz = (byte)(v >> 24),
        DirU = (byte)(v >> 32), DirV = (byte)(v >> 40), Mag = (byte)(v >> 48), Detached = (byte)(v >> 56),
    };

    public static ulong Get(in DamageNet d, int i) => i == 0 ? d.H0 : i == 1 ? d.H1 : i == 2 ? d.H2 : d.H3;

    public static bool NeedsBaseline(uint seq, uint applied) => unchecked(seq - applied) > 4;

    public static ulong GetBaseline(in DamageNet d, int word) => word switch
    {
        0 => d.B0,
        1 => d.B1,
        2 => d.B2,
        3 => d.B3,
        4 => d.B4,
        5 => d.B5,
        6 => d.B6,
        7 => d.B7,
        8 => d.B8,
        9 => d.B9,
        10 => d.B10,
        11 => d.B11,
        12 => d.B12,
        13 => d.B13,
        14 => d.B14,
        15 => d.B15,
        16 => d.B16,
        _ => d.B17,
    };

    static void SetBaseline(ref DamageNet d, int word, ulong value)
    {
        switch (word)
        {
            case 0: d.B0 = value; break;
            case 1: d.B1 = value; break;
            case 2: d.B2 = value; break;
            case 3: d.B3 = value; break;
            case 4: d.B4 = value; break;
            case 5: d.B5 = value; break;
            case 6: d.B6 = value; break;
            case 7: d.B7 = value; break;
            case 8: d.B8 = value; break;
            case 9: d.B9 = value; break;
            case 10: d.B10 = value; break;
            case 11: d.B11 = value; break;
            case 12: d.B12 = value; break;
            case 13: d.B13 = value; break;
            case 14: d.B14 = value; break;
            case 15: d.B15 = value; break;
            case 16: d.B16 = value; break;
            case 17: d.B17 = value; break;
        }
    }

    public static void CaptureBaseline(ref DamageNet d, DynamicBuffer<DeformNode> grid)
    {
        for (int word = 0; word < 18; word++)
        {
            ulong packed = 0;
            for (int b = 0; b < 8; b++)
            {
                int axis = word * 8 + b;
                byte value = unchecked((byte)DeformGrid.Quantize(grid[axis / 3].Offset[axis % 3]));
                packed |= (ulong)value << (b * 8);
            }
            SetBaseline(ref d, word, packed);
        }
    }

    public static void RestoreBaseline(in DamageNet d, DynamicBuffer<DeformNode> grid)
    {
        grid.ResizeUninitialized(DeformGrid.Count);
        for (int node = 0; node < DeformGrid.Count; node++)
        {
            float3 offset = 0;
            for (int c = 0; c < 3; c++)
            {
                int axis = node * 3 + c;
                sbyte value = unchecked((sbyte)(byte)(GetBaseline(d, axis / 8) >> ((axis % 8) * 8)));
                offset[c] = DeformGrid.Dequantize(value);
            }
            grid[node] = new DeformNode { Offset = offset };
        }
    }
}

/// Server: new hits (DamageImpactSystem) go into the car's 4-hit ring on the wire. A pure server has no part pool,
/// so it clears the hit buffer here; a host leaves it to PartSpawnSystem.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
[UpdateInGroup(typeof(AfterPhysicsSystemGroup))]
[UpdateAfter(typeof(DamageImpactSystem))]
[UpdateBefore(typeof(PartSpawnSystem))]
public partial struct DamageNetServerSystem : ISystem
{
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pw) || pw.PhysicsWorldIndex.Value != 0) return;
        bool host = state.WorldUnmanaged.IsClient();
        uint tick = SystemAPI.TryGetSingleton<NetworkTime>(out var nt) && nt.ServerTick.IsValid ? nt.ServerTick.TickIndexForValidTick : 0;
        var health = SystemAPI.GetComponentLookup<CarHealth>();
        var wreckRow = CarWreck.Row;
        foreach (var (hits, net, e) in SystemAPI.Query<DynamicBuffer<DamageHit>, RefRW<DamageNet>>().WithEntityAccess())
        {
            if (hits.Length == 0) continue;
            ref var d = ref net.ValueRW;
            foreach (var h in hits)
            {
                d.H3 = d.H2; d.H2 = d.H1; d.H1 = d.H0; d.H0 = DamageWire.Pack(h);
                d.Seq++;
                EventLog.Write(state.World, tick, e, "car_damage", "impact", $"\"impulse\":{DamageHit.DecodeImpulse(h.Mag):0},\"detached\":{h.Detached}");
                if (health.HasComponent(e))
                {   // #15: hard crashes lower the car's health
                    var ch = health[e]; byte was = ch.State;
                    if (CarWreck.Hit(ref ch, CarWreck.CrashDamage(DamageHit.DecodeImpulse(h.Mag), wreckRow), tick, wreckRow)) { health[e] = ch; CarWreck.Logged(state.World, e, was, ch, tick, "crash"); }
                }
            }
            d.DetachedMask = state.EntityManager.GetComponentData<DamageState>(e).DetachedMask;
            DamageWire.CaptureBaseline(ref d, state.EntityManager.GetBuffer<DeformNode>(e));
            if (!host) hits.Clear();
        }
    }
}

/// Client: restores a silent baseline on join or gaps, otherwise replays fresh hits and their debris.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
[UpdateAfter(typeof(GhostSimulationSystemGroup))]
[UpdateBefore(typeof(PredictedSimulationSystemGroup))]
public partial struct DamageNetClientSystem : ISystem
{
    public void OnUpdate(ref SystemState state)
    {
        if (state.WorldUnmanaged.IsServer()) return; // host applied them at the source
        var em = state.EntityManager;
        var ecb = new Unity.Entities.EntityCommandBuffer(Unity.Collections.Allocator.Temp);
        foreach (var (net, ds, grid, hits, e) in SystemAPI.Query<RefRO<DamageNet>, RefRW<DamageState>, DynamicBuffer<DeformNode>, DynamicBuffer<DamageHit>>().WithNone<DamageApplied>().WithEntityAccess())
        {
            DamageWire.RestoreBaseline(net.ValueRO, grid);
            hits.Clear();
            ds.ValueRW.DetachedMask = DamageApply.MergeDetached(ds.ValueRO.DetachedMask, net.ValueRO.DetachedMask);
            ecb.AddComponent(e, new DamageApplied { Seq = net.ValueRO.Seq, Baseline = 1 });
        }
        ecb.Playback(em);
        ecb.Dispose();
        foreach (var (net, applied, ds, grid, hits, h) in SystemAPI.Query<RefRO<DamageNet>, RefRW<DamageApplied>, RefRW<DamageState>, DynamicBuffer<DeformNode>, DynamicBuffer<DamageHit>, RefRO<VehicleHandling>>())
        {
            uint seq = net.ValueRO.Seq;
            uint n = unchecked(seq - applied.ValueRO.Seq);
            if (DamageWire.NeedsBaseline(seq, applied.ValueRO.Seq))
            {
                DamageWire.RestoreBaseline(net.ValueRO, grid);
                hits.Clear();
                applied.ValueRW.Baseline = 1;
            }
            else if (n != 0)
            {
                for (int i = (int)n - 1; i >= 0; i--)
                {
                    var hit = DamageWire.Unpack(DamageWire.Get(net.ValueRO, i));
                    var s = ds.ValueRO;
                    DamageApply.ApplyDecoded(ref s, grid, h.ValueRO.HalfExtents, ref hit, true);
                    ds.ValueRW = s;
                    hits.Add(hit);
                }
                applied.ValueRW.Baseline = 0;
            }
            ds.ValueRW.DetachedMask = DamageApply.MergeDetached(ds.ValueRO.DetachedMask, net.ValueRO.DetachedMask);
            applied.ValueRW.Seq = seq;
        }
    }
}

// Presentation bookkeeping, outside prediction. Baseline restores are silent.
public struct DamageApplied : IComponentData { public uint Seq; public byte Baseline; }
