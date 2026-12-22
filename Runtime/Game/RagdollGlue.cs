using Unity.Collections;
using Unity.Entities;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;

/// Ragdoll ticks in netcode worlds. Client: one ragdoll tick per interpolation tick crossed (every client steps the
/// same ticks as the interpolated characters it shows). Host: one per server tick. Pure server: no rigs, the tick
/// number only stamps triggers.
[WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateBefore(typeof(RagdollTickGroup))]
[UpdateBefore(typeof(RagdollAuthoritySystem))]
public partial struct RagdollTickFeedSystem : ISystem
{
    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<RagdollTickControl>();
        state.RequireForUpdate<NetworkTime>();
    }

    public void OnUpdate(ref SystemState state)
    {
        var nt = SystemAPI.GetSingleton<NetworkTime>();
        bool client = state.WorldUnmanaged.IsClient(), server = state.WorldUnmanaged.IsServer();
        ref var ctl = ref SystemAPI.GetSingletonRW<RagdollTickControl>().ValueRW;
        if (!client)
        {
            if (nt.ServerTick.IsValid) ctl.Tick = nt.ServerTick.TickIndexForValidTick;
            ctl.PendingTicks = 0;
            return;
        }
        var t = server ? nt.ServerTick : nt.InterpolationTick;
        if (!t.IsValid) return;
        uint it = t.TickIndexForValidTick;
        if (ctl.Tick == 0 || it < ctl.Tick || it - ctl.Tick > 8) ctl.Tick = it - 1; // start, or resync after a stall
        ctl.PendingTicks = (int)(it - ctl.Tick);
    }
}
