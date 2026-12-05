namespace Test.Shared.Server.Services
{
    using System;
    using System.Linq;
    using System.Threading.Tasks;
    using Conductor.Core.Enums;
    using Conductor.Core.Models;
    using Conductor.Server.Services;
    using FluentAssertions;
    using Test.Shared.Server.Controllers;
    using Test.Shared.Server.Fakes;

    /// <summary>
    /// Endpoint reconciliation: endpoints created, changed, or deleted in the database without going through this
    /// process's REST API (for example by the MCP server, another Conductor instance, or a direct database edit) are
    /// picked up by <see cref="HealthCheckService.ReconcileEndpointsAsync"/> and by the periodic reconciliation loop.
    /// </summary>
    public class HealthCheckEndpointReconcileTests : ControllerTestBase
    {
        private FakeUpstreamServer _Upstream;
        private HealthCheckService _Service;

        /// <summary>
        /// Initialize the test.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task InitializeAsync()
        {
            await InitializeDatabaseAsync().ConfigureAwait(false);
            _Upstream = new FakeUpstreamServer();
            _Upstream.Handler = request => new FakeUpstreamResponse { StatusCode = 200, Body = "{\"data\":[]}" };
            _Service = new HealthCheckService(Database, Logging);

            // Tests drive reconciliation explicitly unless they opt into the loop.
            _Service.EndpointReconcileIntervalMs = 0;
        }

        /// <summary>
        /// Cleanup after test.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task DisposeAsync()
        {
            if (_Service != null)
            {
                await _Service.StopAsync().ConfigureAwait(false);
                _Service.Dispose();
            }

            _Upstream?.Dispose();
        }

        /// <summary>
        /// An endpoint written to the database after startup, with no OnEndpointCreated call, is monitored after a pass.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task Reconcile_EndpointCreatedOutsideProcess_StartsHealthChecks()
        {
            await _Service.StartAsync().ConfigureAwait(false);
            ModelRunnerEndpoint endpoint = await Database.ModelRunnerEndpoint.CreateAsync(NewEndpoint()).ConfigureAwait(false);
            _Service.GetHealthState(endpoint.Id).Should().BeNull("nothing told the service about the endpoint yet");

            int changes = await _Service.ReconcileEndpointsAsync().ConfigureAwait(false);

            changes.Should().Be(1);
            (await WaitForHealthyAsync(endpoint.Id).ConfigureAwait(false)).Should().BeTrue();
        }

        /// <summary>
        /// An endpoint whose health check URL changed in the database is probed at the new URL after a pass.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task Reconcile_EndpointChangedOutsideProcess_RestartsHealthChecks()
        {
            // A re-registered endpoint is probed on its next interval, so keep the interval short.
            ModelRunnerEndpoint endpoint = NewEndpoint();
            endpoint.HealthCheckIntervalMs = 200;
            endpoint = await Database.ModelRunnerEndpoint.CreateAsync(endpoint).ConfigureAwait(false);
            await _Service.StartAsync().ConfigureAwait(false);
            (await WaitForHealthyAsync(endpoint.Id).ConfigureAwait(false)).Should().BeTrue();

            // Ensure the stored LastUpdateUtc moves by at least one millisecond.
            await Task.Delay(5).ConfigureAwait(false);
            endpoint.HealthCheckUrl = "/v1/changed";
            await Database.ModelRunnerEndpoint.UpdateAsync(endpoint).ConfigureAwait(false);

            int changes = await _Service.ReconcileEndpointsAsync().ConfigureAwait(false);

            changes.Should().Be(1);
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && !_Upstream.GetRequests().Any(r => r.Path == "/v1/changed"))
            {
                await Task.Delay(20).ConfigureAwait(false);
            }

            _Upstream.GetRequests().Should().Contain(r => r.Path == "/v1/changed");
        }

        /// <summary>
        /// An endpoint deleted from the database is no longer monitored after a pass.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task Reconcile_EndpointDeletedOutsideProcess_StopsHealthChecks()
        {
            ModelRunnerEndpoint endpoint = await Database.ModelRunnerEndpoint.CreateAsync(NewEndpoint()).ConfigureAwait(false);
            await _Service.StartAsync().ConfigureAwait(false);
            (await WaitForHealthyAsync(endpoint.Id).ConfigureAwait(false)).Should().BeTrue();

            await Database.ModelRunnerEndpoint.DeleteAsync(endpoint.TenantId, endpoint.Id).ConfigureAwait(false);

            int changes = await _Service.ReconcileEndpointsAsync().ConfigureAwait(false);

            changes.Should().Be(1);
            _Service.GetHealthState(endpoint.Id).Should().BeNull();
        }

        /// <summary>
        /// When nothing changed, a pass changes nothing and does not restart any health check.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task Reconcile_NoChanges_DoesNothing()
        {
            ModelRunnerEndpoint active = await Database.ModelRunnerEndpoint.CreateAsync(NewEndpoint()).ConfigureAwait(false);
            ModelRunnerEndpoint inactive = NewEndpoint();
            inactive.Active = false;
            await Database.ModelRunnerEndpoint.CreateAsync(inactive).ConfigureAwait(false);
            await _Service.StartAsync().ConfigureAwait(false);
            (await WaitForHealthyAsync(active.Id).ConfigureAwait(false)).Should().BeTrue();

            (await _Service.ReconcileEndpointsAsync().ConfigureAwait(false)).Should().Be(0);
            (await _Service.ReconcileEndpointsAsync().ConfigureAwait(false)).Should().Be(0);
        }

        /// <summary>
        /// A change applied through OnEndpointUpdated (the REST path) is not reverted by a later pass, and a pass does not
        /// re-apply it.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task Reconcile_AfterInProcessUpdate_DoesNotReapply()
        {
            ModelRunnerEndpoint endpoint = await Database.ModelRunnerEndpoint.CreateAsync(NewEndpoint()).ConfigureAwait(false);
            await _Service.StartAsync().ConfigureAwait(false);
            (await WaitForHealthyAsync(endpoint.Id).ConfigureAwait(false)).Should().BeTrue();

            await Task.Delay(5).ConfigureAwait(false);
            endpoint.Name = "renamed";
            endpoint = await Database.ModelRunnerEndpoint.UpdateAsync(endpoint).ConfigureAwait(false);
            _Service.OnEndpointUpdated(endpoint);

            (await _Service.ReconcileEndpointsAsync().ConfigureAwait(false)).Should().Be(0);
            _Service.GetHealthState(endpoint.Id).EndpointName.Should().Be("renamed");
        }

        /// <summary>
        /// The background loop picks up an endpoint created outside the process without an explicit pass.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task ReconcileLoop_PicksUpEndpointCreatedOutsideProcess()
        {
            _Service.EndpointReconcileIntervalMs = 1000;
            await _Service.StartAsync().ConfigureAwait(false);
            ModelRunnerEndpoint endpoint = await Database.ModelRunnerEndpoint.CreateAsync(NewEndpoint()).ConfigureAwait(false);

            (await WaitForHealthyAsync(endpoint.Id).ConfigureAwait(false)).Should().BeTrue("the loop runs every second");
        }

        /// <summary>
        /// The interval is clamped: zero or negative disables, small values rise to 1000, large values fall to 3600000.
        /// </summary>
        /// <returns>Task.</returns>
        public Task EndpointReconcileIntervalMs_IsClamped()
        {
            _Service.EndpointReconcileIntervalMs = -5;
            _Service.EndpointReconcileIntervalMs.Should().Be(0);
            _Service.EndpointReconcileIntervalMs = 10;
            _Service.EndpointReconcileIntervalMs.Should().Be(1000);
            _Service.EndpointReconcileIntervalMs = Int32.MaxValue;
            _Service.EndpointReconcileIntervalMs.Should().Be(3600000);
            _Service.EndpointReconcileIntervalMs = 45000;
            _Service.EndpointReconcileIntervalMs.Should().Be(45000);
            return Task.CompletedTask;
        }

        private ModelRunnerEndpoint NewEndpoint()
        {
            return new ModelRunnerEndpoint
            {
                TenantId = TestTenantId,
                Name = "reconcile " + Guid.NewGuid().ToString("N").Substring(0, 6),
                Hostname = _Upstream.Hostname,
                Port = _Upstream.Port,
                UseSsl = false,
                ApiType = ApiTypeEnum.OpenAICompatible,
                HealthCheckUrl = "/v1/models",
                HealthCheckIntervalMs = 60000,
                HealthCheckTimeoutMs = 2000,
                HealthyThreshold = 2,
                UnhealthyThreshold = 2,
                Active = true
            };
        }

        private async Task<bool> WaitForHealthyAsync(string endpointId)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (_Service.GetHealthState(endpointId)?.IsHealthy == true) return true;
                await Task.Delay(20).ConfigureAwait(false);
            }

            return false;
        }
    }
}
