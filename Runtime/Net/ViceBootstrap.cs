using Unity.Entities;
using Unity.Netcode;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Utilities;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// The one bootstrap: single-world host (Editor default), dedicated server, client, or replay viewer (local world).
/// Ladder rung 3 (ViceArgs.Test == "ladder3"): server + in-process clients in one process.
[UnityEngine.Scripting.Preserve]
public partial class ViceBootstrap : ClientServerBootstrap
{
    [AutoStaticsCleanup]
    public static string ActiveRole = "";

    public override bool Initialize(string defaultWorldName)
    {
        ViceArgs.Parse();
        AutoConnectPort = 0;
        Application.runInBackground = true;
        if (ViceArgs.Fps > 0) { QualitySettings.vSyncCount = 0; Application.targetFrameRate = ViceArgs.Fps; }   // headless measurement runs: a real frame rate, not uncapped
        NetworkStreamReceiveSystem.DriverConstructor = new ViceDriverConstructor();
        GhostSendSystem.LegacyEndFrameSpawnCleanup.Data = (byte)(ViceArgs.LegacySpawnCleanup ? 1 : 0);
        OcclusionCulling.Enabled = ViceArgs.Occlusion >= 0 ? ViceArgs.Occlusion != 0 : !Application.isMobilePlatform;
        string role = string.IsNullOrEmpty(ViceArgs.Role) ? "host" : ViceArgs.Role;
        if (string.IsNullOrEmpty(ViceArgs.Role) && (ViceArgs.Test == "ladder3" || ViceArgs.Test == "charnet" || ViceArgs.Test == "melee" || ViceArgs.Test == "traffic" || ViceArgs.Test == "life")) role = "inproc";
        ActiveRole = role;
        var port = ViceArgs.Port;
        switch (role)
        {
            case "viewer":
                CreateLocalWorld(defaultWorldName);
                break;
            case "server":
                CreateServerWorld("ServerWorld").Listen(NetworkEndpoint.AnyIpv4.WithPort(port));
                break;
            case "client":
            {
                var w = CreateClientWorld("ClientWorld");
                NetworkEndpoint.TryParse(ViceArgs.Address, port, out var ep);
                w.Connect(ep);
                break;
            }
            case "inproc":
            {
                NetPort.ListenHost(CreateServerWorld("ServerWorld"), port, out port);   // in-process test worlds: another lane's Editor on this box may hold 7979 (ticket #14 play gate)
                int n = Mathf.Max(1, ViceArgs.Clients);
                for (int i = 0; i < n; i++)
                    CreateClientWorld("ClientWorld" + i).Connect(NetworkEndpoint.LoopbackIpv4.WithPort(port));
                break;
            }
            case "host":
                NetPort.ListenHost(CreateSingleWorldHost("HostWorld"), port, out port);   // #63: a busy 7979 (second Vice, lane Editor) moves the host, never kills it
                break;
            default:
                Debug.LogError("[Vice] unknown role " + role);
                return false;
        }
        Debug.Log($"[Vice] role={role} port={port} delay={ViceArgs.SimDelay} loss={ViceArgs.SimLoss} bot={ViceArgs.Bot} legacySpawnCleanup={ViceArgs.LegacySpawnCleanup} botTp={ViceArgs.BotTp}");
        return true;
    }
}

/// Stock drivers, plus the Transport simulator on client drivers when asked (the stock path only adds it in the Editor).
public class ViceDriverConstructor : INetworkStreamDriverConstructor
{
    public void CreateClientDriver(NetcodeWorld world, ref NetworkDriverStore driverStore, NetDebug netDebug)
    {
        var settings = DefaultDriverBuilder.GetNetworkClientSettings();
        bool sim = ViceArgs.SimDelay > 0 || ViceArgs.SimLoss > 0 || ViceArgs.SimJitter > 0;
        if (!sim)
        {
            DefaultDriverBuilder.RegisterClientUdpDriver(world, ref driverStore, netDebug, settings);
            return;
        }
        settings.WithSimulatorStageParameters(maxPacketCount: 1000, maxPacketSize: NetworkParameterConstants.MaxMessageSize,
            mode: ApplyMode.AllPackets, packetDelayMs: ViceArgs.SimDelay, packetJitterMs: ViceArgs.SimJitter,
            randomSeed: (uint)System.Diagnostics.Stopwatch.GetTimestamp());
        settings.WithNetworkSimulatorParameters(ViceArgs.SimLoss, ViceArgs.SimLoss);
        var inst = new NetworkDriverStore.NetworkDriverInstance();
        inst.driver = NetworkDriver.Create(new UDPNetworkInterface(), settings);
        inst.unreliablePipeline = inst.driver.CreatePipeline(typeof(UnreliableSequencedPipelineStage), typeof(SimulatorPipelineStage));
        inst.reliablePipeline = inst.driver.CreatePipeline(typeof(ReliableSequencedPipelineStage), typeof(SimulatorPipelineStage));
        inst.outOfBandPipeline = inst.driver.CreatePipeline(typeof(ReliableSequencedPipelineStage), typeof(SimulatorPipelineStage));
        inst.unreliableFragmentedPipeline = inst.driver.CreatePipeline(typeof(FragmentationPipelineStage), typeof(SimulatorPipelineStage));
        driverStore.RegisterDriver(TransportType.Socket, inst);
    }

    public void CreateServerDriver(NetcodeWorld world, ref NetworkDriverStore driverStore, NetDebug netDebug)
        => DefaultDriverBuilder.RegisterServerDriver(world, ref driverStore, netDebug);
}
