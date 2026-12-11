using System;
using WireFox.Services;
using Xunit;

namespace WireFox.Tests
{
    public class WatchdogHealthTests
    {
        [Theory]
        [InlineData(true, false, 2)]
        [InlineData(false, true, 2)]
        [InlineData(true, true, 2)]
        [InlineData(false, false, 4)]
        public void GetFailureThreshold_UsesHigherToleranceForHttpOnlyFailures(
            bool handshakeStale,
            bool flowBlackholed,
            int expectedThreshold)
        {
            Assert.Equal(expectedThreshold, WatchdogService.GetFailureThreshold(handshakeStale, flowBlackholed));
        }

        [Fact]
        public void DefaultProbeTimeout_IsAtLeastFourSeconds()
        {
            Assert.True(WatchdogService.DefaultProbeTimeout >= TimeSpan.FromSeconds(4));
        }
    }
}
