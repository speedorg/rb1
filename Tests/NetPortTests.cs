using System.Net;
using System.Net.Sockets;
using NUnit.Framework;
using Unity.Entities;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.TestTools;

namespace Vice.Tests
{
    /// #63: a busy 7979 must not kill the host. Real path: NetPort.ListenHost (what ViceBootstrap's host / inproc start calls)
    /// on a real netcode server world with the stock NetworkStreamReceiveSystem driver.
    public class NetPortTests
    {
        [Test]
        public void HostFallsBackWhenPortBusy()
        {
            const ushort want = 7979;
            UdpClient blocker = null;
            try
            {
                blocker = new UdpClient(); blocker.ExclusiveAddressUse = true;
                blocker.Client.Bind(new IPEndPoint(IPAddress.Any, want));
            }
            catch (SocketException) { blocker?.Dispose(); blocker = null; }   // already held by another process: busy either way
            Assert.IsFalse(NetPort.IsFree(want), "7979 should be busy for this test");

            NetcodeWorld world = null;
            var prevAuto = ClientServerBootstrap.AutoConnectPort;
            ClientServerBootstrap.AutoConnectPort = 0;   // as ViceBootstrap.Initialize: no stock auto-listen in ConfigureServerWorldSystem
            try
            {
                world = ClientServerBootstrap.CreateServerWorld("NetPortTestServer");   // every server system, as ViceBootstrap creates it
                LogAssert.Expect(LogType.Log, new System.Text.RegularExpressions.Regex(@"\[Vice\] port 7979 is taken on this machine: NetPortTestServer listens on \d+"));
                bool ok = NetPort.ListenHost(world, want, out ushort got);
                Debug.Log($"[NetPortTests] host listened on {got}");
                Assert.IsTrue(ok, "host listen failed");
                Assert.IsTrue(world.IsCreated, "world was shut down");
                Assert.IsTrue(world.Listening(), "server driver not listening");
                Assert.AreNotEqual(want, got, "reported port should not be the busy one");
                Assert.AreNotEqual(0, got, "reported port should be a real port");
                Assert.IsFalse(NetPort.IsFree(got), $"world should hold UDP {got}");
            }
            finally
            {
                if (world != null && world.IsCreated) world.Dispose();
                ClientServerBootstrap.AutoConnectPort = prevAuto;
                blocker?.Dispose();
            }
        }

        [Test]
        public void HostKeepsWantedPortWhenFree()
        {
            ushort want;
            using (var u = new UdpClient(0)) want = (ushort)((IPEndPoint)u.Client.LocalEndPoint).Port;   // a free port the OS picks
            Assert.AreEqual(want, NetPort.PickHostPort(want));
        }
    }
}
