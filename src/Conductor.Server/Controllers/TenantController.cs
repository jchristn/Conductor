namespace Conductor.Server.Controllers
{
    using System;
    using System.Collections.Generic;
    using System.Threading.Tasks;
    using Conductor.Core.Database;
    using Conductor.Core.Helpers;
    using Conductor.Core.Models;
    using Conductor.Core.Serialization;
    using Conductor.Server.Services;
    using SyslogLogging;
    using WatsonWebserver.Core;
    

    /// <summary>
    /// Tenant API controller.
    /// </summary>
    public class TenantController : BaseController
    {
        private string _Header = "[TenantController] ";
        private readonly RequestHistoryService _RequestHistoryService;

        /// <summary>
        /// Instantiate the tenant controller.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="authService">Authentication service.</param>
        /// <param name="serializer">Serializer.</param>
        /// <param name="logging">Logging module.</param>
        /// <param name="requestHistoryService">Request history service (optional); when set, deleting a tenant also removes its stored request history detail files.</param>
        public TenantController(DatabaseDriverBase database, AuthenticationService authService, Serializer serializer, LoggingModule logging, RequestHistoryService requestHistoryService = null)
            : base(database, authService, serializer, logging)
        {
            _RequestHistoryService = requestHistoryService;
        }

        /// <summary>
        /// Create a tenant.
        /// </summary>
        /// <param name="tenant">Tenant data.</param>
        /// <returns>Created tenant.</returns>
        public async Task<TenantMetadata> Create(TenantMetadata tenant)
        {
            if (tenant == null)
                throw new WebserverException(ApiResultEnum.BadRequest, "Invalid request body");

            if (String.IsNullOrEmpty(tenant.Name))
                throw new WebserverException(ApiResultEnum.BadRequest, "Name is required");

            tenant.Id = IdGenerator.NewTenantId();
            tenant = await Database.Tenant.CreateAsync(tenant);

            // Seed the new tenant's QoS defaults (default FIFO profile, standard traffic classes, and the
            // Standard Workloads profile). Best-effort: a seeding failure must not fail tenant creation.
            try
            {
                await new QosSeeder(Database).EnsureTenantAsync(tenant).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logging.Warn(_Header + "failed to seed QoS defaults for tenant " + tenant.Id + ": " + ex.Message);
            }

            return tenant;
        }

        /// <summary>
        /// Read a tenant by ID.
        /// </summary>
        /// <param name="id">Tenant ID.</param>
        /// <returns>Tenant or null.</returns>
        public async Task<TenantMetadata> Read(string id)
        {
            if (String.IsNullOrEmpty(id))
                throw new WebserverException(ApiResultEnum.BadRequest, "ID is required");

            TenantMetadata tenant = await Database.Tenant.ReadAsync(id);
            if (tenant == null)
                throw new WebserverException(ApiResultEnum.NotFound);

            return tenant;
        }

        /// <summary>
        /// Update a tenant.
        /// </summary>
        /// <param name="id">Tenant ID.</param>
        /// <param name="tenant">Tenant data.</param>
        /// <returns>Updated tenant.</returns>
        public async Task<TenantMetadata> Update(string id, TenantMetadata tenant)
        {
            if (String.IsNullOrEmpty(id))
                throw new WebserverException(ApiResultEnum.BadRequest, "ID is required");

            TenantMetadata existing = await Database.Tenant.ReadAsync(id);
            if (existing == null)
                throw new WebserverException(ApiResultEnum.NotFound);

            if (tenant == null)
                throw new WebserverException(ApiResultEnum.BadRequest, "Invalid request body");

            tenant.Id = id;
            tenant.CreatedUtc = existing.CreatedUtc;
            tenant = await Database.Tenant.UpdateAsync(tenant);

            return tenant;
        }

        /// <summary>
        /// Delete a tenant and all associated data.
        /// </summary>
        /// <param name="id">Tenant ID.</param>
        public async Task Delete(string id)
        {
            if (String.IsNullOrEmpty(id))
                throw new WebserverException(ApiResultEnum.BadRequest, "ID is required");

            bool exists = await Database.Tenant.ExistsAsync(id);
            if (!exists)
                throw new WebserverException(ApiResultEnum.NotFound);

            // Delete all associated data (cascade delete)
            await DeleteAssociatedDataAsync(id);

            await Database.Tenant.DeleteAsync(id);
        }

        /// <summary>
        /// Delete all data associated with a tenant.
        /// </summary>
        /// <param name="tenantId">Tenant ID.</param>
        private async Task DeleteAssociatedDataAsync(string tenantId)
        {
            Logging.Info(_Header + "starting deletion of subordinate data for tenant " + tenantId);

            // Delete request history first: its rows reference the tenant and its virtual model runners.
            await RequestHistoryPurger.DeleteForTenantAsync(Database, _RequestHistoryService, tenantId).ConfigureAwait(false);

            // Delete virtual model runners
            List<VirtualModelRunner> vmrs = await EnumerationHelper.EnumerateAllAsync<VirtualModelRunner>(
                (request, ct) => Database.VirtualModelRunner.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (VirtualModelRunner vmr in vmrs)
            {
                await Database.VirtualModelRunner.DeleteAsync(tenantId, vmr.Id);
            }

            // Delete model configurations
            List<ModelConfiguration> configs = await EnumerationHelper.EnumerateAllAsync<ModelConfiguration>(
                (request, ct) => Database.ModelConfiguration.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (ModelConfiguration config in configs)
            {
                await Database.ModelConfiguration.DeleteAsync(tenantId, config.Id);
            }

            // Delete model definitions
            List<ModelDefinition> definitions = await EnumerationHelper.EnumerateAllAsync<ModelDefinition>(
                (request, ct) => Database.ModelDefinition.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (ModelDefinition definition in definitions)
            {
                await Database.ModelDefinition.DeleteAsync(tenantId, definition.Id);
            }

            // Delete model runner endpoints
            List<ModelRunnerEndpoint> endpoints = await EnumerationHelper.EnumerateAllAsync<ModelRunnerEndpoint>(
                (request, ct) => Database.ModelRunnerEndpoint.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (ModelRunnerEndpoint endpoint in endpoints)
            {
                await Database.ModelRunnerEndpoint.DeleteAsync(tenantId, endpoint.Id);
            }

            // Delete credentials
            List<Credential> credentials = await EnumerationHelper.EnumerateAllAsync<Credential>(
                (request, ct) => Database.Credential.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (Credential credential in credentials)
            {
                await Database.Credential.DeleteAsync(tenantId, credential.Id);
            }

            // Delete users
            List<UserMaster> users = await EnumerationHelper.EnumerateAllAsync<UserMaster>(
                (request, ct) => Database.User.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (UserMaster user in users)
            {
                await Database.User.DeleteAsync(tenantId, user.Id);
            }

            // Delete load-balancing policies
            List<LoadBalancingPolicy> lbPolicies = await EnumerationHelper.EnumerateAllAsync<LoadBalancingPolicy>(
                (request, ct) => Database.LoadBalancingPolicy.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (LoadBalancingPolicy policy in lbPolicies)
            {
                await Database.LoadBalancingPolicy.DeleteAsync(tenantId, policy.Id);
            }

            // Delete model access policies
            List<ModelAccessPolicy> accessPolicies = await EnumerationHelper.EnumerateAllAsync<ModelAccessPolicy>(
                (request, ct) => Database.ModelAccessPolicy.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (ModelAccessPolicy policy in accessPolicies)
            {
                await Database.ModelAccessPolicy.DeleteAsync(tenantId, policy.Id);
            }

            // Delete QoS profiles
            List<QosProfile> qosProfiles = await EnumerationHelper.EnumerateAllAsync<QosProfile>(
                (request, ct) => Database.QosProfile.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (QosProfile profile in qosProfiles)
            {
                await Database.QosProfile.DeleteAsync(tenantId, profile.Id);
            }

            // Delete QoS traffic classes
            List<QosTrafficClass> trafficClasses = await EnumerationHelper.EnumerateAllAsync<QosTrafficClass>(
                (request, ct) => Database.QosTrafficClass.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (QosTrafficClass trafficClass in trafficClasses)
            {
                await Database.QosTrafficClass.DeleteAsync(tenantId, trafficClass.Id);
            }

            Logging.Info(_Header + "completed deletion of subordinate data for tenant " + tenantId);
        }

        /// <summary>
        /// Purge (nuke) a tenant and all of its data, returning an itemized report of what was deleted.
        /// System-admin only (enforced at the route layer).
        /// </summary>
        /// <param name="id">Tenant id.</param>
        /// <returns>The purge report.</returns>
        /// <exception cref="WebserverException">The id is missing or the tenant does not exist.</exception>
        public async Task<TenantPurgeReport> Purge(string id)
        {
            if (String.IsNullOrEmpty(id))
                throw new WebserverException(ApiResultEnum.BadRequest, "ID is required");

            bool exists = await Database.Tenant.ExistsAsync(id);
            if (!exists)
                throw new WebserverException(ApiResultEnum.NotFound);

            TenantPurgeReport report = new TenantPurgeReport { TenantId = id };
            report.Items.Add(await CountAsync("QoS Profiles", () => Database.QosProfile.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));
            report.Items.Add(await CountAsync("QoS Traffic Classes", () => Database.QosTrafficClass.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));
            report.Items.Add(await CountAsync("Virtual Model Runners", () => Database.VirtualModelRunner.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));
            report.Items.Add(await CountAsync("Model Configurations", () => Database.ModelConfiguration.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));
            report.Items.Add(await CountAsync("Model Definitions", () => Database.ModelDefinition.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));
            report.Items.Add(await CountAsync("Model Runner Endpoints", () => Database.ModelRunnerEndpoint.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));
            report.Items.Add(await CountAsync("Load Balancing Policies", () => Database.LoadBalancingPolicy.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));
            report.Items.Add(await CountAsync("Model Access Policies", () => Database.ModelAccessPolicy.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));
            report.Items.Add(await CountAsync("Credentials", () => Database.Credential.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));
            report.Items.Add(await CountAsync("Users", () => Database.User.EnumerateAsync(id, new EnumerationRequest { MaxResults = 1 })));

            await DeleteAssociatedDataAsync(id);
            await Database.Tenant.DeleteAsync(id);

            report.Completed = true;
            report.CompletedUtc = DateTime.UtcNow;
            Logging.Info(_Header + "purged tenant " + id);
            return report;
        }

        private static async Task<TenantPurgeReportItem> CountAsync<T>(string category, Func<Task<EnumerationResult<T>>> query)
        {
            TenantPurgeReportItem item = new TenantPurgeReportItem { Category = category };
            try
            {
                EnumerationResult<T> result = await query().ConfigureAwait(false);
                item.DeletedCount = (result != null && result.TotalCount.HasValue) ? result.TotalCount.Value : 0;
            }
            catch (Exception ex)
            {
                item.Error = ex.Message;
            }
            return item;
        }

        /// <summary>
        /// Enumerate tenants.
        /// </summary>
        /// <param name="maxResults">Max results.</param>
        /// <param name="continuationToken">Continuation token.</param>
        /// <param name="nameFilter">Name filter.</param>
        /// <param name="activeFilter">Active filter.</param>
        /// <returns>Enumeration result.</returns>
        public async Task<EnumerationResult<TenantMetadata>> Enumerate(
            int? maxResults = null,
            string continuationToken = null,
            string nameFilter = null,
            bool? activeFilter = null)
        {
            EnumerationRequest request = new EnumerationRequest();

            if (maxResults.HasValue)
                request.MaxResults = maxResults.Value;

            request.ContinuationToken = continuationToken;
            request.NameFilter = nameFilter;

            if (activeFilter.HasValue)
                request.ActiveFilter = activeFilter.Value;

            return await Database.Tenant.EnumerateAsync(request);
        }

        /// <summary>
        /// List only the caller's own tenant. Used for authenticated tenant users who are not global admins: they may see
        /// their own tenant in tenant pickers, but never other tenants.
        /// </summary>
        /// <param name="tenantId">The caller's tenant identifier. Null or empty returns an empty list.</param>
        /// <returns>An enumeration result containing at most one tenant. Never null.</returns>
        public async Task<EnumerationResult<TenantMetadata>> EnumerateOwn(string tenantId)
        {
            List<TenantMetadata> data = new List<TenantMetadata>();
            if (!String.IsNullOrEmpty(tenantId))
            {
                TenantMetadata tenant = await Database.Tenant.ReadAsync(tenantId).ConfigureAwait(false);
                if (tenant != null) data.Add(tenant);
            }

            return new EnumerationResult<TenantMetadata>
            {
                Data = data,
                TotalCount = data.Count,
                HasMore = false
            };
        }
    }
}
