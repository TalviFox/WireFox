using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WireFox.Services;
using Xunit;

namespace WireFox.Tests
{
    public class CaptivePortalDetectorTests
    {
        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

            public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _handler(request, cancellationToken);
        }

        private static HttpClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            var handler = new StubHttpMessageHandler((req, _) => Task.FromResult(responder(req)));
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        }

        [Fact]
        public async Task Primary204NoContent_ReturnsOnline()
        {
            using var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.Online, state);
            Assert.Null(portalUrl);
        }

        [Fact]
        public async Task Primary302Redirect_ReturnsCaptivePortalWithLocation()
        {
            using var client = CreateClient(_ =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri("https://portal.hotel.local/login?next=1");
                return resp;
            });

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.CaptivePortal, state);
            Assert.Equal("https://portal.hotel.local/login?next=1", portalUrl);
        }

        [Fact]
        public async Task Primary307Redirect_ReturnsCaptivePortalWithLocation()
        {
            using var client = CreateClient(_ =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                resp.Headers.Location = new Uri("http://wifi.airport.example/auth");
                return resp;
            });

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.CaptivePortal, state);
            Assert.Equal("http://wifi.airport.example/auth", portalUrl);
        }

        [Fact]
        public async Task Primary200InlineHtml_ReturnsCaptivePortal()
        {
            using var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>Please sign in to Hotel Wi-Fi</body></html>", Encoding.UTF8, "text/html")
            });

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.CaptivePortal, state);
            Assert.Equal("http://connectivitycheck.gstatic.com/generate_204", portalUrl);
        }

        [Fact]
        public async Task PrimaryFails_SecondaryMsftExactBody_ReturnsOnline()
        {
            using var client = CreateClient(req =>
            {
                if (req.RequestUri!.Host.Contains("gstatic", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpRequestException("Primary blocked");
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("Microsoft Connect Test", Encoding.UTF8, "text/plain")
                };
            });

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.Online, state);
            Assert.Null(portalUrl);
        }

        [Fact]
        public async Task PrimaryFails_SecondaryMsftSpoofedHtml_ReturnsCaptivePortal()
        {
            using var client = CreateClient(req =>
            {
                if (req.RequestUri!.Host.Contains("gstatic", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpRequestException("Primary blocked");
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>Coffee Shop Login</body></html>", Encoding.UTF8, "text/html")
                };
            });

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.CaptivePortal, state);
            Assert.Equal("http://www.msftconnecttest.com/connecttest.txt", portalUrl);
        }

        [Fact]
        public async Task PrimaryFails_SecondaryMsft302Redirect_ReturnsCaptivePortal()
        {
            using var client = CreateClient(req =>
            {
                if (req.RequestUri!.Host.Contains("gstatic", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpRequestException("Primary blocked");
                }

                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri("http://captive.local/splash");
                return resp;
            });

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.CaptivePortal, state);
            Assert.Equal("http://captive.local/splash", portalUrl);
        }

        [Fact]
        public async Task Primary511NetworkAuthRequired_WithoutLocation_ReturnsCaptivePortal()
        {
            using var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.NetworkAuthenticationRequired));

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.CaptivePortal, state);
            Assert.Equal("http://connectivitycheck.gstatic.com/generate_204", portalUrl);
        }

        [Fact]
        public async Task Primary511NetworkAuthRequired_WithLocation_ReturnsCaptivePortalWithLocation()
        {
            using var client = CreateClient(_ =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.NetworkAuthenticationRequired);
                resp.Headers.Location = new Uri("https://guest.unifi.local/portal");
                return resp;
            });

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.CaptivePortal, state);
            Assert.Equal("https://guest.unifi.local/portal", portalUrl);
        }

        [Fact]
        public async Task PrimaryFails_Secondary511NetworkAuthRequired_ReturnsCaptivePortal()
        {
            using var client = CreateClient(req =>
            {
                if (req.RequestUri!.Host.Contains("gstatic", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpRequestException("Primary blocked");
                }

                return new HttpResponseMessage(HttpStatusCode.NetworkAuthenticationRequired);
            });

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.CaptivePortal, state);
            Assert.Equal("http://www.msftconnecttest.com/connecttest.txt", portalUrl);
        }

        [Fact]
        public async Task BothProbesThrow_ReturnsUnreachable()
        {
            using var client = CreateClient(_ => throw new HttpRequestException("Network offline"));

            var (state, portalUrl) = await WatchdogService.ProbeConnectivityAsync(client);

            Assert.Equal(WatchdogService.ConnectivityProbeState.Unreachable, state);
            Assert.Null(portalUrl);
        }

        [Theory]
        [InlineData("https://login.hotel.com/portal", "https://login.hotel.com/portal")]
        [InlineData("http://192.168.1.1/splash", "http://192.168.1.1/splash")]
        [InlineData("javascript:alert(1)", "http://neverssl.com")]
        [InlineData("file:///C:/Windows/System32/cmd.exe", "http://neverssl.com")]
        [InlineData("/relative/login", "http://neverssl.com")]
        [InlineData("", "http://neverssl.com")]
        [InlineData(null, "http://neverssl.com")]
        public void NormalizePortalUrl_AllowsOnlyHttpOrHttps(string? input, string expected)
        {
            Assert.Equal(expected, WatchdogService.NormalizePortalUrl(input));
        }
    }
}
