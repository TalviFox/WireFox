using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using WireFox.Services;
using Xunit;

namespace WireFox.Tests
{
    public class WfpKillSwitchTests
    {
        private static bool IsRunningAsAdmin()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        [Fact]
        public void Win32StructSizes_MatchWindowsSdkX64Layout()
        {
            if (IntPtr.Size != 8) return; // x64 layout assertions

            Assert.Equal(16, Marshal.SizeOf<WfpKillSwitchService.FWPM_DISPLAY_DATA0>());
            Assert.Equal(16, Marshal.SizeOf<WfpKillSwitchService.FWP_BYTE_BLOB>());
            Assert.Equal(72, Marshal.SizeOf<WfpKillSwitchService.FWPM_SESSION0>());
            Assert.Equal(72, Marshal.SizeOf<WfpKillSwitchService.FWPM_SUBLAYER0>());
            Assert.Equal(16, Marshal.SizeOf<WfpKillSwitchService.FWP_VALUE0>());
            Assert.Equal(40, Marshal.SizeOf<WfpKillSwitchService.FWPM_FILTER_CONDITION0>());
            Assert.Equal(20, Marshal.SizeOf<WfpKillSwitchService.FWPM_ACTION0>());
            Assert.Equal(192, Marshal.SizeOf<WfpKillSwitchService.FWPM_FILTER0>());
            Assert.Equal(8, Marshal.SizeOf<WfpKillSwitchService.FWP_V4_ADDR_AND_MASK>());
            Assert.Equal(17, Marshal.SizeOf<WfpKillSwitchService.FWP_V6_ADDR_AND_MASK>());
        }

        [Theory]
        [InlineData("127.0.0.1", 0x7F000001u)]
        [InlineData("192.168.1.1", 0xC0A80101u)]
        [InlineData("10.1.0.65", 0x0A010041u)]
        [InlineData("0.0.0.0", 0x00000000u)]
        [InlineData("255.255.255.255", 0xFFFFFFFFu)]
        public void ToHostOrderUInt32_ConvertsIpv4Correctly(string ipText, uint expected)
        {
            var ip = IPAddress.Parse(ipText);
            Assert.Equal(expected, WfpKillSwitchService.ToHostOrderUInt32(ip));
        }

        [Theory]
        [InlineData("203.0.113.10:51820", true, "203.0.113.10", 51820)]
        [InlineData("[2001:db8::1]:51820", true, "2001:db8::1", 51820)]
        [InlineData("10.0.0.1:443", true, "10.0.0.1", 443)]
        [InlineData("", false, null, 0)]
        [InlineData(null, false, null, 0)]
        [InlineData("vpn.example.com:51820", false, null, 0)]
        public void TryParseEndpoint_ParsesIpAndPortSafely(string? input, bool expectedOk, string? expectedIp, int expectedPort)
        {
            bool ok = WfpKillSwitchService.TryParseEndpoint(input, out var ip, out ushort port);
            Assert.Equal(expectedOk, ok);
            if (expectedOk)
            {
                Assert.Equal(IPAddress.Parse(expectedIp!), ip);
                Assert.Equal((ushort)expectedPort, port);
            }
        }

        [Fact]
        public void FilterWeights_PermitCarveoutBeatsBlockAll()
        {
            Assert.True(WfpKillSwitchService.WEIGHT_PERMIT_CARVEOUT > WfpKillSwitchService.WEIGHT_BLOCK_ALL);
            Assert.Equal(0x100u, WfpKillSwitchService.FWP_DATA_V4_ADDR_MASK);
            Assert.Equal(0x101u, WfpKillSwitchService.FWP_DATA_V6_ADDR_MASK);
        }

        [Theory]
        [InlineData(AddressFamily.InterNetwork, WfpKillSwitchService.IPPROTO_ICMP)]
        [InlineData(AddressFamily.InterNetworkV6, WfpKillSwitchService.IPPROTO_ICMPV6)]
        public void GetGatewayPermitProtocol_RestrictsGatewayCarveoutToIcmp(AddressFamily family, byte expectedProtocol)
        {
            byte proto = WfpKillSwitchService.GetGatewayPermitProtocol(family);
            Assert.Equal(expectedProtocol, proto);
            Assert.NotEqual(WfpKillSwitchService.IPPROTO_UDP, proto);
            Assert.NotEqual(WfpKillSwitchService.IPPROTO_TCP, proto);
        }

        [Fact]
        public void LiveKernelWfp_ScopedLoopbackBlockPermitAndDynamicAutoCleanup()
        {
            // Only runs when test runner is elevated (WFP requires Administrator); non-admin CI won't fail.
            if (!IsRunningAsAdmin())
            {
                return;
            }

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
            Guid testSubLayer = Guid.NewGuid();

            // 1. Baseline: connection to local test port succeeds
            AssertCanConnect(port);

            // 2. Engage dynamic WFP BLOCK scoped strictly to 127.0.0.1:port
            IntPtr blockHandle = WfpKillSwitchService.OpenScopedLoopbackTestSession(
                port,
                includeHigherWeightPermit: false,
                subLayerKey: testSubLayer);

            try
            {
                var ex = Assert.Throws<SocketException>(() => ConnectOnce(port));
                Assert.Equal(SocketError.AccessDenied, ex.SocketErrorCode);
            }
            finally
            {
                // 3. Close handle -> Windows kernel MUST instantly vaporize dynamic filter
                WfpKillSwitchService.CloseRawHandle(blockHandle);
            }

            AssertCanConnect(port);

            // 4. Engage BLOCK + higher-weight PERMIT -> PERMIT must win
            IntPtr permitHandle = WfpKillSwitchService.OpenScopedLoopbackTestSession(
                port,
                includeHigherWeightPermit: true,
                subLayerKey: Guid.NewGuid());

            try
            {
                AssertCanConnect(port);
            }
            finally
            {
                WfpKillSwitchService.CloseRawHandle(permitHandle);
            }
        }

        private static void AssertCanConnect(ushort port)
        {
            ConnectOnce(port);
        }

        private static void ConnectOnce(ushort port)
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            Assert.True(client.Connected);
        }
    }
}
