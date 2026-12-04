namespace Test.Shared.Core.Models
{
    using System.Collections.Generic;
    using Conductor.Core.Models;
    using FluentAssertions;

    /// <summary>
    /// Unit tests for RetrySettings defaults, bounds and storage, and the gradual-recovery adaptive settings.
    /// </summary>
    public class RetrySettingsTests
    {
        public void Defaults_RetryOnceOnConnectionFailureAndServerErrors()
        {
            RetrySettings settings = new RetrySettings();
            settings.Enabled.Should().BeTrue();
            settings.MaxAttempts.Should().Be(2);
            settings.RetryOnConnectionFailure.Should().BeTrue();
            settings.RetryOnTimeout.Should().BeFalse();
            settings.RetryOnStatusCodes.Should().Equal(429, 500, 502, 503, 504);
        }

        public void MaxAttempts_IsClamped()
        {
            new RetrySettings { MaxAttempts = 0 }.MaxAttempts.Should().Be(RetrySettings.MinimumAttempts);
            new RetrySettings { MaxAttempts = 50 }.MaxAttempts.Should().Be(RetrySettings.MaximumAttempts);
        }

        public void RetryOnStatusCodes_NullResetsAndDuplicatesAreRemoved()
        {
            new RetrySettings { RetryOnStatusCodes = null }.RetryOnStatusCodes.Should().Equal(429, 500, 502, 503, 504);
            new RetrySettings { RetryOnStatusCodes = new List<int> { 503, 503, 429 } }.RetryOnStatusCodes.Should().Equal(503, 429);
            new RetrySettings { RetryOnStatusCodes = new List<int>() }.RetryOnStatusCodes.Should().BeEmpty();
        }

        public void IsRetryableStatusCode_UsesConfiguredList()
        {
            RetrySettings settings = new RetrySettings { RetryOnStatusCodes = new List<int> { 503 } };
            settings.IsRetryableStatusCode(503).Should().BeTrue();
            settings.IsRetryableStatusCode(500).Should().BeFalse();
        }

        public void VirtualModelRunner_RetryJson_RoundTrips()
        {
            VirtualModelRunner source = new VirtualModelRunner
            {
                Retry = new RetrySettings { Enabled = false, MaxAttempts = 4, RetryOnTimeout = true, RetryOnStatusCodes = new List<int> { 502 } }
            };
            VirtualModelRunner copy = new VirtualModelRunner { RetryJson = source.RetryJson };
            copy.Retry.Enabled.Should().BeFalse();
            copy.Retry.MaxAttempts.Should().Be(4);
            copy.Retry.RetryOnTimeout.Should().BeTrue();
            copy.Retry.RetryOnStatusCodes.Should().Equal(502);
        }

        public void VirtualModelRunner_NullRetry_BecomesDefault()
        {
            new VirtualModelRunner { Retry = null }.Retry.Should().NotBeNull();
            new VirtualModelRunner { RetryJson = null }.Retry.MaxAttempts.Should().Be(2);
            new VirtualModelRunner { RetryJson = "{}" }.Retry.RetryOnStatusCodes.Should().Equal(429, 500, 502, 503, 504);
        }

        public void AdaptiveSettings_GradualRecoveryDefaultsAndClamp()
        {
            AdaptiveLoadBalancingSettings settings = new AdaptiveLoadBalancingSettings();
            settings.GradualRecovery.Should().BeTrue();
            settings.RecoveryMaxInFlight.Should().Be(1);
            new AdaptiveLoadBalancingSettings { RecoveryMaxInFlight = 0 }.RecoveryMaxInFlight.Should().Be(1);
            new AdaptiveLoadBalancingSettings { RecoveryMaxInFlight = 5000 }.RecoveryMaxInFlight.Should().Be(1000);
        }
    }
}
