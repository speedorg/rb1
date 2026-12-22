using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Netcode;

/// Client: mirrors the netcode fork switches in ViceArgs (command line or dev console) into the fork's singletons,
/// and marks the input gate dirty when the local input changed (for CommandSendThrottle.SkipUnchanged).
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(GhostInputSystemGroup), OrderLast = true)]
public partial class NetSwitchSystem : SystemBase
{
    CharInput m_LastChar; VehicleInput m_LastCar;

    protected override void OnCreate()
    {
        if (World.IsHost()) { Enabled = false; return; }
        EntityManager.CreateSingleton(new SkipResimulationConfig(), "SkipResimulationConfig");
        EntityManager.CreateSingleton(new CommandSendGate { Dirty = 1 }, "CommandSendGate");
    }

    protected override unsafe void OnUpdate()
    {
        SystemAPI.SetSingleton(new SkipResimulationConfig
        {
            Enabled = (byte)(ViceArgs.SkipResim ? 1 : 0), ToleranceUnits = ViceArgs.SkipResimTol, ForceRollbackInterval = ViceArgs.SkipResimForce,
        });
        bool throttle = ViceArgs.InputSendInterval > 1 || ViceArgs.InputSkipUnchanged;
        bool has = SystemAPI.HasSingleton<CommandSendThrottle>();
        if (throttle && !has) EntityManager.CreateSingleton(new CommandSendThrottle(), "CommandSendThrottle");
        if (!throttle && has) EntityManager.DestroyEntity(SystemAPI.GetSingletonEntity<CommandSendThrottle>());
        if (throttle)
            SystemAPI.SetSingleton(new CommandSendThrottle
            {
                Interval = ViceArgs.InputSendInterval, SkipUnchanged = (byte)(ViceArgs.InputSkipUnchanged ? 1 : 0), KeepaliveTicks = ViceArgs.InputKeepalive,
            });
        if (SystemAPI.TryGetSingletonRW<ClientTickRate>(out var ctr))
        {
            uint need = (uint)System.Math.Max(2, ViceArgs.InputSendInterval + 1);
            if (ctr.ValueRO.NumAdditionalCommandsToSend < need) ctr.ValueRW.NumAdditionalCommandsToSend = need;
            // netcode's own rollback batching: re-simulated ticks with unchanged input run as one longer step
            int batch = System.Math.Max(1, ViceArgs.PredBatch);
            if (ctr.ValueRO.MaxPredictionStepBatchSizeRepeatedTick != batch) ctr.ValueRW.MaxPredictionStepBatchSizeRepeatedTick = batch;
        }

        // input change detection for the gate
        bool changed = false;
        foreach (var ci in SystemAPI.Query<RefRO<CharInput>>().WithAll<GhostOwnerIsLocal>())
        {
            var v = ci.ValueRO;
            if (UnsafeUtility.MemCmp(&v, UnsafeUtility.AddressOf(ref m_LastChar), UnsafeUtility.SizeOf<CharInput>()) != 0) changed = true;
            m_LastChar = v;
        }
        foreach (var vi in SystemAPI.Query<RefRO<VehicleInput>>().WithAll<GhostOwnerIsLocal>())
        {
            var v = vi.ValueRO;
            if (UnsafeUtility.MemCmp(&v, UnsafeUtility.AddressOf(ref m_LastCar), UnsafeUtility.SizeOf<VehicleInput>()) != 0) changed = true;
            m_LastCar = v;
        }
        if (changed) SystemAPI.GetSingletonRW<CommandSendGate>().ValueRW.Dirty = 1;
    }
}

/// Server: no tick batching. Melee records defence per tick and rewinds per tick (Sol step-3 review), so every
/// predicted tick runs on its own; a slow server catches up with up to 4 single-tick steps per frame instead.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
public partial class ServerTickRateSystem : SystemBase
{
    protected override void OnUpdate()
    {
        if (!SystemAPI.TryGetSingletonRW<ClientServerTickRate>(out var r))
        {
            var t = NetcodeConfig.Global != null ? NetcodeConfig.Global.ClientServerTickRate : default;
            t.ResolveDefaults();
            EntityManager.CreateSingleton(t, "ClientServerTickRate");
            return;
        }
        if (r.ValueRO.MaxSimulationStepBatchSize != 1 || r.ValueRO.MaxSimulationStepsPerFrame < 4)
        {
            r.ValueRW.MaxSimulationStepBatchSize = 1;
            r.ValueRW.MaxSimulationStepsPerFrame = 4;
        }
        Enabled = false;
    }
}

/// Client worlds step physics single-threaded (car lab DECISIONS 28): the predicted world is re-simulated many times a
/// frame and job scheduling costs more than the work. `-vice-clientphysicsmt 1` turns multithreading back on. Servers
/// stay multithreaded. Applies to the client's PhysicsStep (worlds 0 and 1); creates it if missing.
[WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(InitializationSystemGroup))]
public partial struct ClientPhysicsThreadingSystem : ISystem
{
    public void OnUpdate(ref SystemState state)
    {
        if (state.WorldUnmanaged.IsServer()) { state.Enabled = false; return; }   // host: the server world steps here too
        byte mt = (byte)(ViceArgs.ClientPhysicsMt ? 1 : 0);
        if (!SystemAPI.TryGetSingletonRW<Unity.Physics.PhysicsStep>(out var step))
        {
            var d = Unity.Physics.PhysicsStep.Default; d.MultiThreaded = mt;
            state.EntityManager.CreateSingleton(d, "PhysicsStep");
        }
        else if (step.ValueRO.MultiThreaded != mt) step.ValueRW.MultiThreaded = mt;
    }
}
