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
    /// Model Configuration API controller.
    /// </summary>
    public class ModelConfigurationController : BaseController
    {
        private readonly ConfigurationValidationService _ValidationService;

        /// <summary>
        /// Instantiate the model configuration controller.
        /// </summary>
        public ModelConfigurationController(DatabaseDriverBase database, AuthenticationService authService, Serializer serializer, LoggingModule logging, ConfigurationValidationService validationService = null)
            : base(database, authService, serializer, logging)
        {
            _ValidationService = validationService;
        }

        /// <summary>
        /// Create a model configuration.
        /// </summary>
        public async Task<ModelConfiguration> Create(string tenantId, ModelConfiguration configuration)
        {
            if (configuration == null)
                throw new WebserverException(ApiResultEnum.BadRequest, "Invalid request body");

            if (String.IsNullOrEmpty(configuration.Name))
                throw new WebserverException(ApiResultEnum.BadRequest, "Name is required");

            configuration.Id = IdGenerator.NewModelConfigurationId();
            configuration.TenantId = tenantId;
            await ValidateAsync(tenantId, configuration, null).ConfigureAwait(false);
            configuration = await Database.ModelConfiguration.CreateAsync(configuration);

            return configuration;
        }

        /// <summary>
        /// Read a model configuration by ID.
        /// </summary>
        public async Task<ModelConfiguration> Read(string tenantId, string id)
        {
            if (String.IsNullOrEmpty(id))
                throw new WebserverException(ApiResultEnum.BadRequest, "ID is required");

            ModelConfiguration configuration;
            if (String.IsNullOrEmpty(tenantId))
                configuration = await Database.ModelConfiguration.ReadByIdAsync(id);
            else
                configuration = await Database.ModelConfiguration.ReadAsync(tenantId, id);

            if (configuration == null)
                throw new WebserverException(ApiResultEnum.NotFound);

            return configuration;
        }

        /// <summary>
        /// Update a model configuration.
        /// </summary>
        public async Task<ModelConfiguration> Update(string tenantId, string id, ModelConfiguration configuration)
        {
            if (String.IsNullOrEmpty(id))
                throw new WebserverException(ApiResultEnum.BadRequest, "ID is required");

            ModelConfiguration existing = await Database.ModelConfiguration.ReadAsync(tenantId, id);
            if (existing == null)
                throw new WebserverException(ApiResultEnum.NotFound);

            if (configuration == null)
                throw new WebserverException(ApiResultEnum.BadRequest, "Invalid request body");

            configuration.Id = id;
            configuration.TenantId = tenantId;
            configuration.CreatedUtc = existing.CreatedUtc;
            await ValidateAsync(tenantId, configuration, id).ConfigureAwait(false);
            configuration = await Database.ModelConfiguration.UpdateAsync(configuration);

            return configuration;
        }

        /// <summary>
        /// Validate a model configuration draft.
        /// </summary>
        public async Task<ResourceValidationResult> Validate(string tenantId, ModelConfiguration configuration, string existingId = null)
        {
            if (_ValidationService == null)
            {
                return new ResourceValidationResult
                {
                    ResourceType = "ModelConfiguration",
                    IsValid = true
                };
            }

            return await _ValidationService.ValidateModelConfigurationAsync(tenantId, configuration, existingId).ConfigureAwait(false);
        }

        /// <summary>
        /// Delete a model configuration and remove references from VMRs.
        /// </summary>
        public async Task Delete(string tenantId, string id)
        {
            if (String.IsNullOrEmpty(id))
                throw new WebserverException(ApiResultEnum.BadRequest, "ID is required");

            bool exists = await Database.ModelConfiguration.ExistsAsync(tenantId, id);
            if (!exists)
                throw new WebserverException(ApiResultEnum.NotFound);

            // Remove references from virtual model runners
            List<VirtualModelRunner> vmrs = await EnumerationHelper.EnumerateAllAsync<VirtualModelRunner>(
                (request, ct) => Database.VirtualModelRunner.EnumerateAsync(tenantId, request, ct)).ConfigureAwait(false);
            foreach (VirtualModelRunner vmr in vmrs)
            {
                if (vmr.ModelConfigurationIds != null && vmr.ModelConfigurationIds.Contains(id))
                {
                    vmr.ModelConfigurationIds.Remove(id);
                    await Database.VirtualModelRunner.UpdateAsync(vmr);
                }
            }

            await Database.ModelConfiguration.DeleteAsync(tenantId, id);
        }

        /// <summary>
        /// Enumerate model configurations.
        /// </summary>
        public async Task<EnumerationResult<ModelConfiguration>> Enumerate(
            string tenantId,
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

            return await Database.ModelConfiguration.EnumerateAsync(tenantId, request);
        }

        private async Task ValidateAsync(string tenantId, ModelConfiguration configuration, string existingId)
        {
            ResourceValidationResult validation = await Validate(tenantId, configuration, existingId).ConfigureAwait(false);
            if (!validation.IsValid)
            {
                throw new WebserverException(ApiResultEnum.BadRequest, String.Join(" ", validation.Errors.ConvertAll(item => item.Message)));
            }
        }
    }
}
