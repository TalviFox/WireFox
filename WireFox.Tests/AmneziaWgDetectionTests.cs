using System;
using System.IO;
using WireFox.Services;
using Xunit;

namespace WireFox.Tests
{
    public class AmneziaWgDetectionTests : IDisposable
    {
        private readonly string _tempDir;

        public AmneziaWgDetectionTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"WireFoxTests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch { }
        }

        private string WriteTempConf(string name, string content)
        {
            string path = Path.Combine(_tempDir, name);
            File.WriteAllText(path, content);
            return path;
        }

        [Fact]
        public void StandardWireGuardConf_IsNotDetectedAsAmneziaWg()
        {
            string path = WriteTempConf("wg0.conf", """
                [Interface]
                PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
                Address = 10.0.0.2/32
                DNS = 1.1.1.1

                [Peer]
                PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
                Endpoint = 203.0.113.10:51820
                AllowedIPs = 0.0.0.0/0, ::/0
                """);

            Assert.False(WireGuardCliService.IsAmneziaWgConfigFile(path));
        }

        [Fact]
        public void AmneziaWgConfWithObfuscationKeys_IsDetectedAsAmneziaWg()
        {
            string path = WriteTempConf("awg0.conf", """
                [Interface]
                PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
                Address = 10.8.1.2/32
                Jc = 4
                Jmin = 40
                Jmax = 70
                S1 = 15
                S2 = 25
                H1 = 100000-200000
                H2 = 200001-300000
                H3 = 300001-400000
                H4 = 400001-500000

                [Peer]
                PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
                Endpoint = 203.0.113.10:51820
                AllowedIPs = 0.0.0.0/0
                """);

            Assert.True(WireGuardCliService.IsAmneziaWgConfigFile(path));
        }

        [Fact]
        public void CommentedOutAmneziaKeys_AreIgnored()
        {
            string path = WriteTempConf("commented.conf", """
                [Interface]
                PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
                # Jc = 4
                ; S1 = 15
                Address = 10.0.0.2/32
                """);

            Assert.False(WireGuardCliService.IsAmneziaWgConfigFile(path));
        }

        [Fact]
        public void AmneziaKeyInsidePeerSection_IsIgnored()
        {
            string path = WriteTempConf("peer_section.conf", """
                [Interface]
                PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=

                [Peer]
                PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
                Jc = 4
                """);

            Assert.False(WireGuardCliService.IsAmneziaWgConfigFile(path));
        }

        [Theory]
        [InlineData("wg0", true)]
        [InlineData("HomeVPN-Laptop", true)]
        [InlineData("", false)]
        [InlineData("bad name with spaces", false)]
        [InlineData("this_tunnel_name_is_way_too_long_for_wireguard_spec", false)]
        public void IsValidInterfaceName_MatchesWireGuardSpec(string name, bool expected)
        {
            Assert.Equal(expected, WireGuardCliService.IsValidInterfaceName(name));
        }
    }
}
