namespace Test.Shared.Server.Controllers
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Conductor.Core.Helpers;
    using Conductor.Core.Models;
    using FluentAssertions;

    /// <summary>
    /// Tests that reading every page through the database layer returns every record, using a small page size
    /// so each provider's continuation tokens are exercised across several pages.
    /// </summary>
    public class EnumerationHelperDatabaseTests : ControllerTestBase
    {
        public async Task InitializeAsync()
        {
            await InitializeDatabaseAsync().ConfigureAwait(false);
        }

        public Task DisposeAsync()
        {
            return Task.CompletedTask;
        }

        public async Task EnumerateAllAsync_ReturnsEveryVirtualModelRunnerAcrossPages()
        {
            HashSet<string> created = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < 7; i++)
            {
                VirtualModelRunner vmr = await Database.VirtualModelRunner.CreateAsync(new VirtualModelRunner
                {
                    TenantId = TestTenantId,
                    Name = "paged-" + i,
                    BasePath = "/v1.0/api/paged-" + i + "/"
                }).ConfigureAwait(false);
                created.Add(vmr.Id);
            }

            List<VirtualModelRunner> all = await EnumerationHelper.EnumerateAllAsync<VirtualModelRunner>(
                (request, ct) => Database.VirtualModelRunner.EnumerateAsync(TestTenantId, request, ct),
                pageSize: 2).ConfigureAwait(false);

            all.Select(v => v.Id).Should().OnlyHaveUniqueItems();
            all.Select(v => v.Id).Should().BeEquivalentTo(created);
        }
    }
}
