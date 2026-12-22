using Unity.Netcode;
using Unity.Networking.Transport;
using UnityEngine;

/// Host listen port with fallback (#63): a busy port (another Vice, a factory lane's Editor) must never kill the world.
/// Tries the wanted port, then the next HostFallbackRange ports, then 0 (the OS picks any free one).
/// Clients that join by address keep ViceArgs.Port (7979) as their default; only listening sides move.
public static class NetPort
{
    public const int HostFallbackRange = 20;

    /// True if a UDP socket can take this port on all IPv4 addresses right now (exclusive bind, released at once).
    public static bool IsFree(ushort port)
    {
        try
        {
            using var u = new System.Net.Sockets.UdpClient();
            u.ExclusiveAddressUse = true;
            u.Client.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port));
            return true;
        }
        catch (System.Net.Sockets.SocketException) { return false; }
    }

    /// The first free port of want, want+1 .. want+range; else one the OS picks (bind to 0).
    public static ushort PickHostPort(ushort want, int range = HostFallbackRange)
    {
        for (int i = 0; i <= range && want + i <= ushort.MaxValue; i++)
            if (IsFree((ushort)(want + i))) return (ushort)(want + i);
        using var u = new System.Net.Sockets.UdpClient(0);
        return (ushort)((System.Net.IPEndPoint)u.Client.LocalEndPoint).Port;
    }

    /// Picks a free port (see PickHostPort), listens on it with the world's server driver and logs the port it took.
    /// Returns false only if even the picked port fails (NetcodeWorld.Listen shuts the world down then).
    public static bool ListenHost(NetcodeWorld world, ushort want, out ushort port)
    {
        port = PickHostPort(want);
        if (port != want) Debug.Log($"[Vice] port {want} is taken on this machine: {world.Name} listens on {port}");
        bool ok = world.Listen(NetworkEndpoint.AnyIpv4.WithPort(port));
        Debug.Log($"[Vice] {world.Name} listen port={port} ok={ok}");
        return ok;
    }
}
