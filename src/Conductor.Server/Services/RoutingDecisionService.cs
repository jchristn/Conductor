namespace Conductor.Server.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Conductor.Core.Database;
    using Conductor.Core.Enums;
    using Conductor.Core.Models;
    using Conductor.Core.Settings;
    using SyslogLogging;

    /// <summary>
    /// Shared routing engine used by both the proxy path and management-plane simulations.
    /// </summary>
    public class RoutingDecisionService
    {
        private const string _Header = "[RoutingDecisionService] ";
        private const string _DefaultLeastRecentlyUsedScope = "global";
        private static readonly ConcurrentDictionary<string, long> _LeastRecentlyUsedSelections = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private static readonly object _RoundRobinLock = new object();
        private static readonly object _RandomLock = new object();
        private static readonly Random _Random = new Random();
        private static long _LeastRecentlyUsedSequence = 0;
        private static int _RoundRobinIndex = 0;

        private readonly DatabaseDriverBase _Database;
        private readonly LoggingModule _Logging;
        private readonly HealthCheckService _HealthCheckService;
        private readonly SessionAffinityService _SessionAffinityService;
        private readonly EndpointRuntimeStatsService _RuntimeStatsService;
        private readonly AdaptiveEndpointSelectionService _AdaptiveSelectionService = new AdaptiveEndpointSelectionService();
        private readonly LoadBalancingPolicyEvaluator _PolicyEvaluator = new LoadBalancingPolicyEvaluator();
        private readonly OperationalMetricsService _Metrics;
        private readonly RoutingModelMutationService _ModelMutationService;
        private readonly RoutingEffectiveConfigurationBuilder _EffectiveConfigurationBuilder;
        private readonly IModelAccessControlService _ModelAccessControlService;
        private readonly VirtualModelRunnerReservationService _ReservationService;

        /// <summary>
        /// Instantiate the routing decision service.
        /// </summary>
        public RoutingDecisionService(
            DatabaseDriverBase database,
            LoggingModule logging,
            HealthCheckService healthCheckService = null,
            SessionAffinityService sessionAffinityService = null,
            OperationalMetricsService metrics = null,
            IModelAccessControlService modelAccessControlService = null,
            ModelAccessControlSettings modelAccessSettings = null,
            EndpointRuntimeStatsService runtimeStatsService = null,
            AnthropicSettings anthropicSettings = null)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _ModelMutationService = new RoutingModelMutationService(_Database, anthropicSettings);
            _EffectiveConfigurationBuilder = new RoutingEffectiveConfigurationBuilder(_Database, modelAccessSettings);
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _HealthCheckService = healthCheckService;
            _SessionAffinityService = sessionAffinityService;
            _RuntimeStatsService = runtimeStatsService ?? new EndpointRuntimeStatsService();
            _Metrics = metrics;
            _ModelAccessControlService = modelAccessControlService;
            _ReservationService = new VirtualModelRunnerReservationService(_Database, _Logging);
        }

        /// <summary>
        /// Evaluate a live or simulated request against a specific virtual model runner. An unclassified URL context is
        /// classified first by the runner's configured API type.
        /// </summary>
        /// <param name="vmr">Virtual model runner. Must not be null.</param>
        /// <param name="urlContext">URL context. Must not be null.</param>
        /// <param name="requestContext">Request context. Must not be null.</param>
        /// <param name="persistSessionPin">Whether a newly selected endpoint is stored as the client's session-affinity pin.</param>
        /// <param name="token">Cancellation token.</param>
        /// <param name="excludedEndpointIds">Endpoints to exclude from selection, for example endpoints a retried request
        /// already tried. Excluded endpoints are listed as candidates with reason code EndpointAlreadyAttempted, and a
        /// session-affinity pin to an excluded endpoint is bypassed without being removed. Null excludes nothing.</param>
        /// <returns>The routing result. Never null.</returns>
        /// <exception cref="ArgumentNullException">Thrown when vmr, urlContext, or requestContext is null.</exception>
        public async Task<RoutingExecutionResult> EvaluateAsync(
            VirtualModelRunner vmr,
            UrlContext urlContext,
            RequestContext requestContext,
            bool persistSessionPin,
            CancellationToken token = default,
            ICollection<string> excludedEndpointIds = null)
        {
            if (vmr == null) throw new ArgumentNullException(nameof(vmr));
            if (urlContext == null) throw new ArgumentNullException(nameof(urlContext));
            if (requestContext == null) throw new ArgumentNullException(nameof(requestContext));

            // Requests are always classified by the runner's configured API type.
            if (!urlContext.IsClassified && urlContext.IsValidVmrRequest)
            {
                urlContext.Classify(vmr.ApiType, requestContext.HttpMethod);
            }

            DateTime decisionStart = DateTime.UtcNow;
            RoutingExecutionResult result = new RoutingExecutionResult();
            RoutingDecision decision = new RoutingDecision
            {
                TenantId = vmr.TenantId,
                VirtualModelRunnerId = vmr.Id,
                VirtualModelRunnerName = vmr.Name,
                ApiType = urlContext.ApiType,
                RequestType = urlContext.RequestType,
                HttpStatusCode = 200,
                SelectionStrategy = vmr.LoadBalancingMode.ToString()
            };

            result.Decision = decision;
            result.UrlContext = urlContext;
            result.RequestBody = requestContext.Data;

            AddTimeline(decision, "VmrResolved", "Virtual Model Runner", "Passed", "Resolved virtual model runner '" + vmr.Name + "'.");

            if (!vmr.Active)
            {
                Deny(decision, 404, "VirtualModelRunnerInactive", "The requested virtual model runner is inactive.");
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            requestContext.TenantId = vmr.TenantId;
            requestContext.VirtualModelRunnerId = vmr.Id;
            requestContext.ApiType = urlContext.ApiType;
            requestContext.RequestType = urlContext.RequestType;

            string reservationCredentialOwnerUserId = await ResolveReservationCredentialOwnerUserIdAsync(vmr.TenantId, requestContext, token).ConfigureAwait(false);
            ReservationEvaluationResult reservationResult = await _ReservationService.EvaluateAsync(new ReservationEvaluationContext
            {
                TenantId = vmr.TenantId,
                VirtualModelRunnerId = vmr.Id,
                UserId = requestContext.UserId,
                CredentialId = requestContext.CredentialId,
                CredentialOwnerUserId = reservationCredentialOwnerUserId,
                RequestType = urlContext.RequestType,
                AtUtc = DateTime.UtcNow
            }, token).ConfigureAwait(false);
            ApplyReservationResult(decision, reservationResult);
            if (reservationResult != null && !reservationResult.Allowed)
            {
                int statusCode = String.Equals(reservationResult.ReasonCode, "ReservationAuthenticationRequired", StringComparison.Ordinal)
                    ? 401
                    : 403;
                if (String.Equals(reservationResult.ReasonCode, "ReservationConflict", StringComparison.Ordinal))
                {
                    statusCode = 503;
                }
                Deny(decision, statusCode, reservationResult.ReasonCode, reservationResult.ReasonText);
                AddTimeline(decision, "ReservationGate", "Reservation Gate", "Denied", reservationResult.ReasonText, BuildReservationAttributes(reservationResult));
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            if (reservationResult != null && reservationResult.HasReservation)
            {
                AddTimeline(decision, "ReservationGate", "Reservation Gate", "Passed", reservationResult.ReasonText, BuildReservationAttributes(reservationResult));
            }
            else
            {
                AddTimeline(decision, "ReservationGate", "Reservation Gate", "Skipped", "No active reservation applies.");
            }

            if (urlContext.IsEmbeddingsRequest && !vmr.AllowEmbeddings)
            {
                Deny(decision, 403, "EmbeddingsNotAllowed", "Embeddings are not allowed on this virtual model runner.");
                AddTimeline(decision, "RequestTypeGate", "Request Type Gate", "Denied", decision.Message);
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            if (urlContext.IsCompletionsRequest && !vmr.AllowCompletions)
            {
                Deny(decision, 403, "CompletionsNotAllowed", "Completions are not allowed on this virtual model runner.");
                AddTimeline(decision, "RequestTypeGate", "Request Type Gate", "Denied", decision.Message);
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            if (urlContext.IsDecisionRequest && !vmr.AllowDecisions)
            {
                Deny(decision, 403, "DecisionsNotAllowed", "Decision requests are not allowed on this virtual model runner.");
                AddTimeline(decision, "RequestTypeGate", "Request Type Gate", "Denied", decision.Message);
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            if (urlContext.IsModelManagementRequest && !vmr.AllowModelManagement)
            {
                Deny(decision, 403, "ModelManagementNotAllowed", "Model-management operations are not allowed on this virtual model runner.");
                AddTimeline(decision, "RequestTypeGate", "Request Type Gate", "Denied", decision.Message);
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            AddTimeline(decision, "RequestTypeGate", "Request Type Gate", "Passed", "Request type is allowed.");

            RoutingModelMutationResult resolution = await _ModelMutationService.ResolveAsync(vmr, urlContext, requestContext.Data, token).ConfigureAwait(false);
            ApplyModelResolution(result, decision, resolution);
            if (!resolution.Success)
            {
                decision.HttpStatusCode = resolution.HttpStatusCode;
                decision.OutcomeCode = resolution.OutcomeCode;
                decision.Message = resolution.Message;
                decision.DenialReasonCode = resolution.OutcomeCode;
                decision.DenialReason = resolution.Message;
                AddTimeline(decision, "ModelResolution", "Model Resolution", "Denied", resolution.Message);
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            AddTimeline(decision, "ModelResolution", "Model Resolution", "Passed", !String.IsNullOrWhiteSpace(resolution.EffectiveModel)
                ? "Resolved effective model '" + resolution.EffectiveModel + "'."
                : "No request model resolution was required.");

            ModelAccessEvaluationResult accessResult = await EvaluateModelAccessAsync(vmr, urlContext, requestContext, resolution, decision, token).ConfigureAwait(false);
            if (accessResult != null && !accessResult.Allowed)
            {
                string message = !String.IsNullOrWhiteSpace(accessResult.ReasonText)
                    ? accessResult.ReasonText
                    : "Model access policy denied the request.";
                Deny(decision, 403, accessResult.ReasonCode ?? "ModelAccessDenied", message);
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            LoadBalancingPolicy policy = await ResolvePolicyAsync(vmr, decision, token).ConfigureAwait(false);
            result.Policy = policy;

            string clientKey = DeriveClientKey(vmr, requestContext);
            if (!String.IsNullOrEmpty(clientKey))
            {
                requestContext.ClientIdentifier = clientKey;
            }

            List<ModelRunnerEndpoint> endpoints = await ResolveEndpointsAsync(vmr, token).ConfigureAwait(false);
            if (endpoints.Count < 1)
            {
                Deny(decision, 502, "NoConfiguredEndpoints", "No model runner endpoints are configured for this virtual model runner.");
                AddTimeline(decision, "EndpointInventory", "Endpoint Inventory", "Denied", decision.Message);
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            // Hosted TypeSafe does not serve GET /v1/models, so on a mixed TypeSafe runner model listing is routed only to the
            // endpoints that serve it (Ollaya). Without this the answer alternated between 404 and 200 under round robin.
            if (urlContext.RequestType == RequestTypeEnum.TypeSafeListModels)
            {
                List<ModelRunnerEndpoint> listingEndpoints = endpoints.Where(item => item.ApiType != ApiTypeEnum.TypeSafe).ToList();
                if (listingEndpoints.Count < 1)
                {
                    Deny(decision, 404, "ModelListingUnsupported", "No endpoint attached to this TypeSafe virtual model runner serves GET /v1/models; hosted TypeSafe endpoints do not provide a model list. Attach an Ollaya endpoint to list models.");
                    AddTimeline(decision, "EndpointInventory", "Endpoint Inventory", "Denied", decision.Message);
                    return FinalizeMetrics(result, vmr, requestContext, decisionStart);
                }

                if (listingEndpoints.Count < endpoints.Count)
                {
                    AddTimeline(decision, "EndpointInventory", "Endpoint Inventory", "Filtered", "Excluded " + (endpoints.Count - listingEndpoints.Count) + " hosted TypeSafe endpoint(s), which do not serve GET /v1/models.");
                }

                endpoints = listingEndpoints;
            }

            AddTimeline(decision, "EndpointInventory", "Endpoint Inventory", "Passed", "Resolved " + endpoints.Count + " referenced endpoint(s).");

            ModelRunnerEndpoint selectedEndpoint = null;
            bool sessionPinUsed = false;

            if (!String.IsNullOrEmpty(clientKey) && _SessionAffinityService != null)
            {
                selectedEndpoint = await TryResolvePinnedEndpointAsync(vmr, clientKey, endpoints, policy, decision, excludedEndpointIds, token).ConfigureAwait(false);
                sessionPinUsed = selectedEndpoint != null;
            }
            else
            {
                decision.SessionAffinityOutcome = "None";
                AddTimeline(decision, "SessionAffinity", "Session Affinity", "Skipped", "Session affinity is not active for this request.");
            }

            List<EndpointGroup> endpointGroups = await ResolveEndpointGroupsAsync(vmr, token).ConfigureAwait(false);
            List<EndpointAvailability> availableEndpoints = new List<EndpointAvailability>();
            AvailabilitySummary availabilitySummary = new AvailabilitySummary();
            PopulateAvailability(decision, endpoints, availableEndpoints, availabilitySummary, excludedEndpointIds);

            if (selectedEndpoint == null)
            {
                if (availableEndpoints.Count < 1)
                {
                    ApplyAvailabilityDenial(decision, availabilitySummary);
                    return FinalizeMetrics(result, vmr, requestContext, decisionStart);
                }

                availableEndpoints = ApplyEndpointGroups(vmr, endpointGroups, availableEndpoints, decision);
                if (availableEndpoints.Count < 1)
                {
                    Deny(decision, 502, "NoEndpointGroupAvailable", "No configured endpoint group has available endpoints.");
                    AddTimeline(decision, "EndpointGroups", "Endpoint Groups", "Denied", decision.Message);
                    return FinalizeMetrics(result, vmr, requestContext, decisionStart);
                }

                if (policy != null)
                {
                    LoadBalancingPolicyEvaluator.EvaluationResult evaluation = _PolicyEvaluator.Evaluate(
                        policy,
                        availableEndpoints,
                        endpointId => _HealthCheckService?.GetHealthState(endpointId),
                        endpointId => _RuntimeStatsService.GetSnapshot(vmr.TenantId, vmr.Id, endpointId));

                    MergePolicyDiagnostics(decision, evaluation);
                    if (evaluation.TelemetryFreshnessFailures > 0 && _Metrics != null)
                    {
                        for (int i = 0; i < evaluation.TelemetryFreshnessFailures; i++)
                        {
                            _Metrics.RecordTelemetryFreshnessFailure(vmr.TenantId, vmr.Id, vmr.Name, ApiFamilyResolver.Resolve(urlContext.RequestType), policy.Id);
                        }
                    }

                    if (evaluation.Success && evaluation.Candidates.Count > 0)
                    {
                        decision.LoadBalancingPolicyId = policy.Id;
                        decision.LoadBalancingPolicyName = policy.Name;
                        if (vmr.LoadBalancingMode == LoadBalancingModeEnum.Adaptive)
                        {
                            availableEndpoints = evaluation.Candidates.Select(item => item.Availability).ToList();
                            AddTimeline(decision, "PolicyEvaluation", "Policy Evaluation", "Passed", "The attached policy retained " + evaluation.Candidates.Count + " candidate endpoint(s) for adaptive scoring.");
                        }
                        else
                        {
                            List<EndpointAvailability> tiedCandidates = GetTiedCandidates(evaluation.Candidates);
                            selectedEndpoint = SelectEndpointWithWeight(tiedCandidates, MapTieBreaker(policy.TieBreaker));
                            decision.SelectionStrategy = "Policy:" + policy.TieBreaker.ToString();
                            AddTimeline(decision, "PolicyEvaluation", "Policy Evaluation", "Passed", "The attached policy ranked " + evaluation.Candidates.Count + " candidate endpoint(s).");
                        }
                    }
                    else if (policy.FallbackMode == LoadBalancingPolicyFallbackModeEnum.FailClosed)
                    {
                        string message = !String.IsNullOrEmpty(evaluation.FailureReason)
                            ? evaluation.FailureReason
                            : "No endpoints satisfied the attached load-balancing policy.";
                        Deny(decision, 502, "PolicyRejected", message);
                        AddTimeline(decision, "PolicyEvaluation", "Policy Evaluation", "Denied", message);
                        return FinalizeMetrics(result, vmr, requestContext, decisionStart);
                    }
                    else
                    {
                        decision.PolicyFallbackUsed = true;
                        AddTimeline(decision, "PolicyEvaluation", "Policy Evaluation", "Fallback", evaluation.FailureReason ?? "The attached policy could not produce a candidate, so Conductor fell back to the route's legacy load-balancing mode.");
                    }
                }

                if (selectedEndpoint == null)
                {
                    if (vmr.LoadBalancingMode == LoadBalancingModeEnum.Adaptive)
                    {
                        decision.SelectionStrategy = LoadBalancingModeEnum.Adaptive.ToString();
                        selectedEndpoint = _AdaptiveSelectionService.SelectEndpoint(vmr, availableEndpoints, _RuntimeStatsService, decision);
                        if (selectedEndpoint == null)
                        {
                            decision.BackoffReason = FindBackoffReason(decision);
                            Deny(decision, 503, "AllEndpointsInTransientBackoff", "All eligible endpoints are currently in transient backoff.");
                            AddTimeline(decision, "EndpointSelection", "Endpoint Selection", "Denied", decision.Message);
                            return FinalizeMetrics(result, vmr, requestContext, decisionStart);
                        }
                    }
                    else
                    {
                        decision.SelectionStrategy = vmr.LoadBalancingMode.ToString();
                        selectedEndpoint = SelectEndpointWithWeight(availableEndpoints, vmr.LoadBalancingMode, BuildLoadBalancingScopeKey(vmr));
                    }
                    AddTimeline(decision, "EndpointSelection", "Endpoint Selection", "Passed", "Selected endpoint '" + selectedEndpoint.Name + "' using " + vmr.LoadBalancingMode + ".");
                }

                if (!String.IsNullOrEmpty(clientKey) && _SessionAffinityService != null && persistSessionPin && selectedEndpoint != null)
                {
                    _SessionAffinityService.SetPinnedEndpoint(vmr.Id, clientKey, selectedEndpoint.Id, vmr.SessionTimeoutMs, vmr.SessionMaxEntries);
                    decision.SessionAffinityOutcome = "Created";
                }
            }
            else
            {
                decision.SelectionStrategy = "SessionAffinity";
                AddTimeline(decision, "EndpointSelection", "Endpoint Selection", "Passed", "Reused session-affinity pin for endpoint '" + selectedEndpoint.Name + "'.");
            }

            if (selectedEndpoint == null)
            {
                Deny(decision, 502, "NoCandidateSelected", "Conductor could not select an endpoint.");
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            result.Endpoint = selectedEndpoint;
            decision.SelectedEndpointId = selectedEndpoint.Id;
            decision.SelectedEndpointName = selectedEndpoint.Name;
            decision.SelectedEndpointUrl = selectedEndpoint.GetBaseUrl();
            decision.SessionPinUsed = sessionPinUsed;
            requestContext.SelectedEndpointId = selectedEndpoint.Id;
            _RuntimeStatsService.RecordSelection(vmr, selectedEndpoint);

            RoutingModelMutationResult mutation = await _ModelMutationService.ApplyAsync(
                vmr,
                urlContext,
                requestContext.Data,
                token,
                selectedEndpoint,
                GetHeaderValue(requestContext.Headers, UpstreamAuthHeaders.AnthropicVersionHeader)).ConfigureAwait(false);
            result.RequestBody = mutation.RequestBody;
            result.ModelDefinition = mutation.ModelDefinition;
            result.ModelConfiguration = mutation.ModelConfiguration;

            decision.RequestedModel = mutation.RequestedModel;
            decision.EffectiveModel = mutation.EffectiveModel;
            decision.ModelDefinitionId = mutation.ModelDefinition?.Id;
            decision.ModelDefinitionName = mutation.ModelDefinition?.Name;
            decision.ModelConfigurationId = mutation.ModelConfiguration?.Id;
            decision.ModelConfigurationName = mutation.ModelConfiguration?.Name;
            decision.RequestWasMutated = mutation.MutationSummary.HasMutations;
            decision.MutationSummary = mutation.MutationSummary;

            result.EffectiveModel = mutation.EffectiveModel;

            if (!mutation.Success)
            {
                decision.HttpStatusCode = mutation.HttpStatusCode;
                decision.OutcomeCode = mutation.OutcomeCode;
                decision.Message = mutation.Message;
                decision.DenialReasonCode = mutation.OutcomeCode;
                decision.DenialReason = mutation.Message;
                return FinalizeMetrics(result, vmr, requestContext, decisionStart);
            }

            AddTimeline(decision, "RequestMutation", "Request Mutation", "Passed", mutation.MutationSummary.HasMutations
                ? "Applied model-definition or configuration mutations before forwarding."
                : "No model-definition or configuration mutation was required.");

            decision.Success = true;
            decision.OutcomeCode = "Routed";
            decision.Message = "Request routed to endpoint '" + selectedEndpoint.Name + "'.";
            MarkSelectedCandidate(decision, selectedEndpoint.Id);
            return FinalizeMetrics(result, vmr, requestContext, decisionStart);
        }

        /// <summary>
        /// Build a routing explanation for a representative request shape.
        /// </summary>
        public async Task<RoutingDecision> ExplainAsync(VirtualModelRunner vmr, RoutingSimulationRequest request, CancellationToken token = default)
        {
            if (vmr == null) throw new ArgumentNullException(nameof(vmr));
            if (request == null) throw new ArgumentNullException(nameof(request));

            string relativePath = String.IsNullOrWhiteSpace(request.RelativePath)
                ? GetDefaultRelativePath(vmr.ApiType)
                : request.RelativePath.Trim();
            if (!relativePath.StartsWith("/")) relativePath = "/" + relativePath;

            string fullPath = vmr.BasePath.TrimEnd('/') + relativePath;
            if (!String.IsNullOrWhiteSpace(request.QueryString))
            {
                fullPath += request.QueryString.StartsWith("?") ? request.QueryString : "?" + request.QueryString;
            }

            UrlContext urlContext = UrlContext.Parse(fullPath, request.Method ?? "POST", vmr.ApiType);
            RequestContext requestContext = new RequestContext
            {
                HttpMethod = request.Method ?? "POST",
                Path = fullPath,
                OriginalUrl = fullPath,
                QueryString = request.QueryString,
                Headers = request.Headers ?? new Dictionary<string, string>(StringComparer.InvariantCultureIgnoreCase),
                ClientIpAddress = String.IsNullOrWhiteSpace(request.SourceIp) ? "127.0.0.1" : request.SourceIp,
                Data = !String.IsNullOrWhiteSpace(request.Body) ? Encoding.UTF8.GetBytes(request.Body) : null
            };

            RoutingExecutionResult execution = await EvaluateAsync(vmr, urlContext, requestContext, false, token).ConfigureAwait(false);
            return execution.Decision;
        }

        /// <summary>
        /// Determine whether a virtual model runner has at least one endpoint able to accept new requests,
        /// using the same health and service-state rules as routing: the endpoint is active, in the Normal
        /// service state (not draining or quarantined), and its last health check passed (an endpoint with no
        /// recorded health state is treated as healthy). Endpoint capacity is not considered. Does not contact
        /// any endpoint. Safe for concurrent use.
        /// </summary>
        /// <param name="vmr">Virtual model runner. Must not be null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when at least one endpoint is available; false when none are, including when the runner has no endpoints.</returns>
        /// <exception cref="ArgumentNullException">Thrown when vmr is null.</exception>
        /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled.</exception>
        public async Task<bool> HasAvailableEndpointAsync(VirtualModelRunner vmr, CancellationToken token = default)
        {
            if (vmr == null) throw new ArgumentNullException(nameof(vmr));

            List<ModelRunnerEndpoint> endpoints = await ResolveEndpointsAsync(vmr, token).ConfigureAwait(false);
            return endpoints.Any(endpoint =>
            {
                if (!endpoint.Active || endpoint.ServiceState != EndpointServiceStateEnum.Normal) return false;
                EndpointHealthState state = _HealthCheckService?.GetHealthState(endpoint.Id);
                return state == null || state.IsHealthy;
            });
        }

        /// <summary>
        /// Resolve the endpoints a virtual model runner can route to: its directly referenced endpoints plus the
        /// members of its endpoint groups, without duplicates. Missing endpoints are skipped. Safe for concurrent use.
        /// </summary>
        /// <param name="vmr">Virtual model runner. Must not be null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The endpoints. Never null.</returns>
        /// <exception cref="ArgumentNullException">Thrown when vmr is null.</exception>
        /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled.</exception>
        public async Task<List<ModelRunnerEndpoint>> GetEndpointsAsync(VirtualModelRunner vmr, CancellationToken token = default)
        {
            if (vmr == null) throw new ArgumentNullException(nameof(vmr));
            return await ResolveEndpointsAsync(vmr, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Build a resolved, read-only effective view of a virtual model runner.
        /// </summary>
        public async Task<EffectiveVirtualModelRunnerConfiguration> BuildEffectiveConfigurationAsync(VirtualModelRunner vmr, CancellationToken token = default)
        {
            return await _EffectiveConfigurationBuilder.BuildAsync(vmr, token).ConfigureAwait(false);
        }

        private static void ApplyReservationResult(RoutingDecision decision, ReservationEvaluationResult reservationResult)
        {
            if (decision == null || reservationResult == null)
            {
                return;
            }

            decision.ReservationId = reservationResult.ReservationId;
            decision.ReservationName = reservationResult.ReservationName;
            decision.ReservationDecision = reservationResult.Decision;
            decision.ReservationReasonCode = reservationResult.ReasonCode;
            decision.ReservationWindowStartUtc = reservationResult.StartUtc;
            decision.ReservationWindowEndUtc = reservationResult.EndUtc;
        }

        private static Dictionary<string, string> BuildReservationAttributes(ReservationEvaluationResult reservationResult)
        {
            Dictionary<string, string> attributes = new Dictionary<string, string>(StringComparer.InvariantCultureIgnoreCase);
            if (reservationResult == null)
            {
                return attributes;
            }

            attributes["ReservationId"] = reservationResult.ReservationId ?? String.Empty;
            attributes["ReservationName"] = reservationResult.ReservationName ?? String.Empty;
            attributes["Decision"] = reservationResult.Decision.ToString();
            attributes["ReasonCode"] = reservationResult.ReasonCode ?? String.Empty;
            attributes["StartUtc"] = reservationResult.StartUtc.HasValue ? reservationResult.StartUtc.Value.ToString("O") : String.Empty;
            attributes["EndUtc"] = reservationResult.EndUtc.HasValue ? reservationResult.EndUtc.Value.ToString("O") : String.Empty;
            attributes["InActiveWindow"] = reservationResult.InActiveWindow ? "true" : "false";
            attributes["InDrainWindow"] = reservationResult.InDrainWindow ? "true" : "false";
            attributes["MatchedSubjectType"] = reservationResult.MatchedSubjectType.HasValue ? reservationResult.MatchedSubjectType.Value.ToString() : String.Empty;
            attributes["MatchedSubjectId"] = reservationResult.MatchedSubjectId ?? String.Empty;
            return attributes;
        }

        private async Task<string> ResolveReservationCredentialOwnerUserIdAsync(string tenantId, RequestContext requestContext, CancellationToken token)
        {
            if (requestContext == null)
            {
                return null;
            }

            if (!String.IsNullOrWhiteSpace(requestContext.UserId))
            {
                return requestContext.UserId;
            }

            if (String.IsNullOrWhiteSpace(tenantId) || String.IsNullOrWhiteSpace(requestContext.CredentialId))
            {
                return null;
            }

            Credential credential = await _Database.Credential.ReadAsync(tenantId, requestContext.CredentialId, token).ConfigureAwait(false);
            return credential?.UserId;
        }

        private async Task<ModelAccessEvaluationResult> EvaluateModelAccessAsync(
            VirtualModelRunner vmr,
            UrlContext urlContext,
            RequestContext requestContext,
            RoutingModelMutationResult resolution,
            RoutingDecision decision,
            CancellationToken token)
        {
            if (_ModelAccessControlService == null)
            {
                AddTimeline(decision, "ModelAccess", "Model Access", "Skipped", "No model access control service is configured.");
                return null;
            }

            ModelAccessEvaluationContext context = await BuildModelAccessEvaluationContextAsync(vmr, urlContext, requestContext, resolution, token).ConfigureAwait(false);
            ModelAccessEvaluationResult accessResult = await _ModelAccessControlService.EvaluateAsync(context, token).ConfigureAwait(false);
            ApplyModelAccessResult(decision, context, accessResult);
            AddModelAccessTimeline(decision, accessResult);
            AuditModelAccessDecision(vmr, requestContext, accessResult);
            return accessResult;
        }

        private void AuditModelAccessDecision(VirtualModelRunner vmr, RequestContext requestContext, ModelAccessEvaluationResult accessResult)
        {
            if (accessResult == null || (accessResult.Allowed && !accessResult.WouldDeny))
            {
                return;
            }

            _Logging.Warn(
                _Header
                + "model access " + (accessResult.WouldDeny ? "would-deny" : "denied")
                + " tenant=" + (vmr?.TenantId ?? String.Empty)
                + " vmr=" + (vmr?.Id ?? String.Empty)
                + " user=" + (requestContext?.UserId ?? String.Empty)
                + " credential=" + (requestContext?.CredentialId ?? String.Empty)
                + " policy=" + (accessResult.PolicyId ?? String.Empty)
                + " rule=" + (accessResult.RuleId ?? String.Empty)
                + " mode=" + accessResult.Mode
                + " decision=" + accessResult.Decision
                + " reason=" + (accessResult.ReasonCode ?? String.Empty));
        }

        private async Task<ModelAccessEvaluationContext> BuildModelAccessEvaluationContextAsync(
            VirtualModelRunner vmr,
            UrlContext urlContext,
            RequestContext requestContext,
            RoutingModelMutationResult resolution,
            CancellationToken token)
        {
            ModelAccessEvaluationContext context = new ModelAccessEvaluationContext
            {
                TenantId = vmr.TenantId,
                UserId = requestContext.UserId,
                IsUserAdmin = requestContext.IsUserAdmin,
                IsUserTenantAdmin = requestContext.IsUserTenantAdmin,
                CredentialId = requestContext.CredentialId,
                VirtualModelRunnerId = vmr.Id,
                ModelAccessPolicyId = vmr.ModelAccessPolicyId,
                RequestedModel = resolution.RequestedModel,
                EffectiveModel = resolution.EffectiveModel,
                ModelDefinitionId = resolution.ModelDefinition?.Id,
                ModelDefinitionName = resolution.ModelDefinition?.Name,
                ModelLabels = resolution.ModelDefinition?.Labels,
                Action = ModelAccessControlService.MapAction(urlContext.RequestType),
                RequestType = urlContext.RequestType,
                ApiType = urlContext.ApiType
            };

            if (!String.IsNullOrWhiteSpace(context.CredentialId))
            {
                Credential credential = await _Database.Credential.ReadAsync(vmr.TenantId, context.CredentialId, token).ConfigureAwait(false);
                if (credential != null)
                {
                    context.CredentialLabels = credential.Labels;
                    if (String.IsNullOrWhiteSpace(context.UserId))
                    {
                        context.UserId = credential.UserId;
                    }
                }
            }

            if (!String.IsNullOrWhiteSpace(context.UserId))
            {
                UserMaster user = await _Database.User.ReadAsync(vmr.TenantId, context.UserId, token).ConfigureAwait(false);
                if (user != null)
                {
                    context.UserLabels = user.Labels;
                    context.IsUserAdmin = user.IsAdmin;
                    context.IsUserTenantAdmin = user.IsTenantAdmin;
                }
            }

            return context;
        }

        private static void ApplyModelResolution(RoutingExecutionResult result, RoutingDecision decision, RoutingModelMutationResult resolution)
        {
            result.RequestBody = resolution.RequestBody;
            result.ModelDefinition = resolution.ModelDefinition;
            result.ModelConfiguration = resolution.ModelConfiguration;
            result.EffectiveModel = resolution.EffectiveModel;

            decision.RequestedModel = resolution.RequestedModel;
            decision.EffectiveModel = resolution.EffectiveModel;
            decision.ModelDefinitionId = resolution.ModelDefinition?.Id;
            decision.ModelDefinitionName = resolution.ModelDefinition?.Name;
            decision.ModelConfigurationId = resolution.ModelConfiguration?.Id;
            decision.ModelConfigurationName = resolution.ModelConfiguration?.Name;
        }

        private static void ApplyModelAccessResult(RoutingDecision decision, ModelAccessEvaluationContext context, ModelAccessEvaluationResult accessResult)
        {
            if (accessResult == null) return;

            decision.ModelAccessPolicyId = accessResult.PolicyId ?? context.ModelAccessPolicyId;
            decision.ModelAccessPolicyName = accessResult.PolicyName;
            decision.ModelAccessRuleId = accessResult.RuleId;
            decision.ModelAccessRuleName = accessResult.RuleName;
            decision.ModelAccessDecision = accessResult.Decision;
            decision.ModelAccessWouldDeny = accessResult.WouldDeny;
        }

        private static void AddModelAccessTimeline(RoutingDecision decision, ModelAccessEvaluationResult accessResult)
        {
            if (accessResult == null) return;

            AddModelAccessPolicyLoadTimeline(decision, accessResult);
            AddModelAccessDecisionSourceTimeline(decision, accessResult);
            AddModelAccessModeTimeline(decision, accessResult);
            AddModelAccessEnforcementTimeline(decision, accessResult);

            string outcome;
            if (accessResult.Mode == ModelAccessEnforcementModeEnum.Disabled)
            {
                outcome = "Skipped";
            }
            else if (accessResult.WouldDeny)
            {
                outcome = "WouldDeny";
            }
            else
            {
                outcome = accessResult.Allowed ? "Passed" : "Denied";
            }

            Dictionary<string, string> attributes = new Dictionary<string, string>
            {
                { "Mode", accessResult.Mode.ToString() },
                { "Decision", accessResult.Decision.ToString() },
                { "PolicyId", accessResult.PolicyId ?? String.Empty },
                { "RuleId", accessResult.RuleId ?? String.Empty },
                { "ReasonCode", accessResult.ReasonCode ?? String.Empty },
                { "WouldDeny", accessResult.WouldDeny ? "true" : "false" }
            };

            AddTimeline(decision, "ModelAccess", "Model Access", outcome, accessResult.ReasonText ?? accessResult.ReasonCode ?? "Model access evaluated.", attributes);
        }

        private static void AddModelAccessPolicyLoadTimeline(RoutingDecision decision, ModelAccessEvaluationResult accessResult)
        {
            Dictionary<string, string> attributes = new Dictionary<string, string>
            {
                { "PolicyId", accessResult.PolicyId ?? String.Empty },
                { "PolicyName", accessResult.PolicyName ?? String.Empty },
                { "ReasonCode", accessResult.ReasonCode ?? String.Empty }
            };

            if (accessResult.Mode == ModelAccessEnforcementModeEnum.Disabled)
            {
                AddTimeline(decision, "ModelAccessPolicyLoad", "Model Access Policy Load", "Skipped", "Model access control is disabled.", attributes);
                return;
            }

            if (String.Equals(accessResult.ReasonCode, "AdministratorBypass", StringComparison.Ordinal))
            {
                AddTimeline(decision, "ModelAccessPolicyLoad", "Model Access Policy Load", "Skipped", "Administrator bypass was applied before policy loading.", attributes);
                return;
            }

            if (String.Equals(accessResult.ReasonCode, "NoModelAccessPolicy", StringComparison.Ordinal))
            {
                AddTimeline(decision, "ModelAccessPolicyLoad", "Model Access Policy Load", "Skipped", "No model access policy is attached.", attributes);
                return;
            }

            if (String.Equals(accessResult.ReasonCode, "ModelAccessPolicyMissing", StringComparison.Ordinal)
                || String.Equals(accessResult.ReasonCode, "ModelAccessPolicyInactive", StringComparison.Ordinal))
            {
                AddTimeline(decision, "ModelAccessPolicyLoad", "Model Access Policy Load", "Warning", accessResult.ReasonText ?? accessResult.ReasonCode, attributes);
                return;
            }

            string outcome = String.IsNullOrWhiteSpace(accessResult.PolicyId) ? "Skipped" : "Passed";
            string message = String.IsNullOrWhiteSpace(accessResult.PolicyId)
                ? "No policy was loaded."
                : "Loaded the active model access policy.";
            AddTimeline(decision, "ModelAccessPolicyLoad", "Model Access Policy Load", outcome, message, attributes);
        }

        private static void AddModelAccessDecisionSourceTimeline(RoutingDecision decision, ModelAccessEvaluationResult accessResult)
        {
            Dictionary<string, string> attributes = new Dictionary<string, string>
            {
                { "Decision", accessResult.Decision.ToString() },
                { "DefaultSource", accessResult.DefaultSource ?? String.Empty },
                { "RuleId", accessResult.RuleId ?? String.Empty },
                { "RuleName", accessResult.RuleName ?? String.Empty },
                { "Effect", accessResult.Effect?.ToString() ?? String.Empty },
                { "ReasonCode", accessResult.ReasonCode ?? String.Empty }
            };

            if (!String.IsNullOrWhiteSpace(accessResult.RuleId))
            {
                AddTimeline(decision, "ModelAccessRuleMatch", "Model Access Rule Match", accessResult.Effect == ModelAccessRuleEffectEnum.Deny ? "Denied" : "Passed", "Matched model access rule '" + (accessResult.RuleName ?? accessResult.RuleId) + "'.", attributes);
                return;
            }

            AddTimeline(decision, "ModelAccessDefaultDecision", "Model Access Default Decision", accessResult.Decision == ModelAccessDefaultDecisionEnum.Deny ? "Denied" : "Passed", "Applied the " + (accessResult.DefaultSource ?? "unknown") + " default model access decision.", attributes);
        }

        private static void AddModelAccessModeTimeline(RoutingDecision decision, ModelAccessEvaluationResult accessResult)
        {
            if (accessResult.Mode != ModelAccessEnforcementModeEnum.Monitor)
            {
                return;
            }

            Dictionary<string, string> attributes = new Dictionary<string, string>
            {
                { "Decision", accessResult.Decision.ToString() },
                { "WouldDeny", accessResult.WouldDeny ? "true" : "false" }
            };

            AddTimeline(decision, "ModelAccessMonitorMode", "Model Access Monitor Mode", accessResult.WouldDeny ? "WouldDeny" : "Passed", accessResult.WouldDeny ? "Monitor mode observed that enforcement would deny this request." : "Monitor mode observed that enforcement would allow this request.", attributes);
        }

        private static void AddModelAccessEnforcementTimeline(RoutingDecision decision, ModelAccessEvaluationResult accessResult)
        {
            Dictionary<string, string> attributes = new Dictionary<string, string>
            {
                { "Mode", accessResult.Mode.ToString() },
                { "Decision", accessResult.Decision.ToString() },
                { "Allowed", accessResult.Allowed ? "true" : "false" },
                { "WouldDeny", accessResult.WouldDeny ? "true" : "false" }
            };

            string outcome = accessResult.Mode == ModelAccessEnforcementModeEnum.Disabled
                ? "Skipped"
                : accessResult.Allowed ? "Passed" : "Denied";
            AddTimeline(decision, "ModelAccessEnforcement", "Model Access Enforcement", outcome, accessResult.Allowed ? "Model access enforcement allowed the request to continue." : "Model access enforcement blocked the request.", attributes);
        }

        private RoutingExecutionResult FinalizeMetrics(RoutingExecutionResult result, VirtualModelRunner vmr, RequestContext requestContext, DateTime decisionStart)
        {
            RoutingDecision decision = result.Decision;
            double routeDecisionDurationMs = (DateTime.UtcNow - decisionStart).TotalMilliseconds;
            string apiFamily = ApiFamilyResolver.Resolve(requestContext.RequestType);

            if (_Metrics != null)
            {
                _Metrics.RecordRoutingDecision(
                    vmr.TenantId,
                    vmr.Id,
                    vmr.Name,
                    apiFamily,
                    decision.Success,
                    decision.OutcomeCode,
                    decision.DenialReasonCode,
                    decision.SessionAffinityOutcome,
                    decision.PolicyFallbackUsed,
                    routeDecisionDurationMs,
                    decision.SelectionStrategy,
                    decision.AdaptiveModeUsed,
                    decision.AdaptiveSampleCount,
                    decision.SelectedAdaptiveScore,
                    decision.SelectedEndpointGroupId,
                    decision.BackoffReason,
                    decision.SelectedEndpointId);
            }

            decision.EvaluatedUtc = DateTime.UtcNow;
            return result;
        }

        private async Task<LoadBalancingPolicy> ResolvePolicyAsync(VirtualModelRunner vmr, RoutingDecision decision, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(vmr.LoadBalancingPolicyId))
            {
                AddTimeline(decision, "PolicyResolution", "Policy Resolution", "Skipped", "No load-balancing policy is attached to this virtual model runner.");
                return null;
            }

            LoadBalancingPolicy policy = await _Database.LoadBalancingPolicy.ReadAsync(vmr.TenantId, vmr.LoadBalancingPolicyId, token).ConfigureAwait(false);
            if (policy == null)
            {
                AddTimeline(decision, "PolicyResolution", "Policy Resolution", "Warning", "The referenced load-balancing policy '" + vmr.LoadBalancingPolicyId + "' was not found. Conductor will use the route's legacy load-balancing mode.");
                return null;
            }

            if (!policy.Active)
            {
                AddTimeline(decision, "PolicyResolution", "Policy Resolution", "Warning", "The referenced load-balancing policy '" + policy.Name + "' is inactive. Conductor will use the route's legacy load-balancing mode.");
                return null;
            }

            decision.LoadBalancingPolicyId = policy.Id;
            decision.LoadBalancingPolicyName = policy.Name;
            AddTimeline(decision, "PolicyResolution", "Policy Resolution", "Passed", "Resolved active load-balancing policy '" + policy.Name + "'.");
            return policy;
        }

        private async Task<List<ModelRunnerEndpoint>> ResolveEndpointsAsync(VirtualModelRunner vmr, CancellationToken token)
        {
            List<ModelRunnerEndpoint> endpoints = new List<ModelRunnerEndpoint>();
            HashSet<string> endpointIds = new HashSet<string>(vmr.ModelRunnerEndpointIds ?? new List<string>(), StringComparer.Ordinal);

            foreach (EndpointGroup group in await ResolveEndpointGroupsAsync(vmr, token).ConfigureAwait(false))
            {
                foreach (string endpointId in group.EndpointIds ?? new List<string>())
                {
                    endpointIds.Add(endpointId);
                }
            }

            foreach (string endpointId in endpointIds)
            {
                ModelRunnerEndpoint endpoint = await _Database.ModelRunnerEndpoint.ReadAsync(vmr.TenantId, endpointId, token).ConfigureAwait(false);
                if (endpoint != null)
                {
                    endpoints.Add(endpoint);
                }
            }

            return endpoints;
        }

        private async Task<List<EndpointGroup>> ResolveEndpointGroupsAsync(VirtualModelRunner vmr, CancellationToken token)
        {
            List<EndpointGroup> groups = new List<EndpointGroup>();
            if (vmr == null)
            {
                return groups;
            }

            if (vmr.EndpointGroupIds != null && vmr.EndpointGroupIds.Count > 0)
            {
                foreach (string groupId in vmr.EndpointGroupIds)
                {
                    if (String.IsNullOrWhiteSpace(groupId)) continue;

                    EndpointGroup group = await _Database.EndpointGroup.ReadAsync(vmr.TenantId, groupId, token).ConfigureAwait(false);
                    if (group != null)
                    {
                        groups.Add(group);
                    }
                }

                return groups;
            }

            return vmr.EndpointGroups ?? new List<EndpointGroup>();
        }

        private async Task<ModelRunnerEndpoint> TryResolvePinnedEndpointAsync(
            VirtualModelRunner vmr,
            string clientKey,
            List<ModelRunnerEndpoint> endpoints,
            LoadBalancingPolicy policy,
            RoutingDecision decision,
            ICollection<string> excludedEndpointIds,
            CancellationToken token)
        {
            if (!_SessionAffinityService.TryGetPinnedEndpoint(vmr.Id, clientKey, out string pinnedEndpointId))
            {
                decision.SessionAffinityOutcome = "Miss";
                AddTimeline(decision, "SessionAffinity", "Session Affinity", "Miss", "No sticky-session pin exists for this client.");
                return null;
            }

            if (excludedEndpointIds != null && excludedEndpointIds.Contains(pinnedEndpointId))
            {
                // The pin is kept: when the retry succeeds on another endpoint, the new selection replaces it.
                decision.SessionAffinityOutcome = "RetryBypassed";
                AddTimeline(decision, "SessionAffinity", "Session Affinity", "Bypassed", "The pinned endpoint was already tried for this request, so the retry selects another endpoint.");
                return null;
            }

            ModelRunnerEndpoint pinnedEndpoint = endpoints.Find(item => String.Equals(item.Id, pinnedEndpointId, StringComparison.Ordinal));
            if (pinnedEndpoint == null)
            {
                _SessionAffinityService.RemovePinnedEndpoint(vmr.Id, clientKey);
                decision.SessionAffinityOutcome = "StaleRemoved";
                AddTimeline(decision, "SessionAffinity", "Session Affinity", "Warning", "Removed a stale sticky-session pin because the referenced endpoint no longer exists on this route.");
                return null;
            }

            if (!pinnedEndpoint.Active)
            {
                _SessionAffinityService.RemovePinnedEndpoint(vmr.Id, clientKey);
                decision.SessionAffinityOutcome = "StaleRemoved";
                AddTimeline(decision, "SessionAffinity", "Session Affinity", "Warning", "Removed a stale sticky-session pin because the referenced endpoint is inactive.");
                return null;
            }

            if (pinnedEndpoint.ServiceState == EndpointServiceStateEnum.Quarantined)
            {
                _SessionAffinityService.RemovePinnedEndpoint(vmr.Id, clientKey);
                decision.SessionAffinityOutcome = "Quarantined";
                AddTimeline(decision, "SessionAffinity", "Session Affinity", "Denied", "The pinned endpoint is quarantined and cannot be reused.");
                return null;
            }

            EndpointHealthState pinnedState = _HealthCheckService?.GetHealthState(pinnedEndpoint.Id);
            bool pinnedHealthy = pinnedState == null || pinnedState.IsHealthy;
            bool pinnedHasCapacity = pinnedEndpoint.MaxParallelRequests <= 0 || pinnedState == null || pinnedState.InFlightRequests < pinnedEndpoint.MaxParallelRequests;

            if (vmr.AdaptiveLoadBalancing?.BackoffBreaksSessionAffinity == true
                && _RuntimeStatsService.IsBackoffActive(vmr.TenantId, vmr.Id, pinnedEndpoint.Id))
            {
                _SessionAffinityService.RemovePinnedEndpoint(vmr.Id, clientKey);
                decision.SessionAffinityOutcome = "BackoffRemoved";
                AddTimeline(decision, "SessionAffinity", "Session Affinity", "Warning", "Removed a sticky-session pin because the pinned endpoint is in transient backoff.");
                return null;
            }

            if (!pinnedHealthy || !pinnedHasCapacity)
            {
                _SessionAffinityService.RemovePinnedEndpoint(vmr.Id, clientKey);
                decision.SessionAffinityOutcome = "StaleRemoved";
                AddTimeline(decision, "SessionAffinity", "Session Affinity", "Warning", "Removed a sticky-session pin because the pinned endpoint is unavailable.");
                return null;
            }

            if (policy != null)
            {
                EndpointAvailability availability = new EndpointAvailability(pinnedEndpoint, true, true);
                EndpointRuntimeStatsSnapshot runtimeStats = _RuntimeStatsService.GetSnapshot(vmr.TenantId, vmr.Id, pinnedEndpoint.Id, pinnedEndpoint.Name);
                if (!_PolicyEvaluator.IsEndpointEligible(policy, availability, pinnedState, runtimeStats))
                {
                    _SessionAffinityService.RemovePinnedEndpoint(vmr.Id, clientKey);
                    decision.SessionAffinityOutcome = "StaleRemoved";
                    AddTimeline(decision, "SessionAffinity", "Session Affinity", "Warning", "Removed a sticky-session pin because the pinned endpoint no longer satisfies the attached policy.");
                    return null;
                }
            }

            decision.SessionAffinityOutcome = "Hit";
            AddTimeline(decision, "SessionAffinity", "Session Affinity", "Hit", "Reused sticky-session pin for endpoint '" + pinnedEndpoint.Name + "'.");
            return pinnedEndpoint;
        }

        private void PopulateAvailability(
            RoutingDecision decision,
            List<ModelRunnerEndpoint> endpoints,
            List<EndpointAvailability> availableEndpoints,
            AvailabilitySummary availabilitySummary,
            ICollection<string> excludedEndpointIds = null)
        {
            foreach (ModelRunnerEndpoint endpoint in endpoints)
            {
                RoutingEndpointCandidate candidate = new RoutingEndpointCandidate
                {
                    EndpointId = endpoint.Id,
                    EndpointName = endpoint.Name,
                    EndpointUrl = endpoint.GetBaseUrl(),
                    Active = endpoint.Active,
                    ServiceState = endpoint.ServiceState
                };

                EndpointHealthState state = _HealthCheckService?.GetHealthState(endpoint.Id);
                candidate.IsHealthy = state == null || state.IsHealthy;
                candidate.HasCapacity = endpoint.MaxParallelRequests <= 0 || state == null || state.InFlightRequests < endpoint.MaxParallelRequests;
                candidate.RuntimeStats = _RuntimeStatsService.GetSnapshot(decision.TenantId, decision.VirtualModelRunnerId, endpoint.Id, endpoint.Name);

                if (excludedEndpointIds != null && excludedEndpointIds.Contains(endpoint.Id))
                {
                    availabilitySummary.AttemptedCount++;
                    candidate.ExclusionReasonCode = "EndpointAlreadyAttempted";
                    candidate.ExclusionReason = "The endpoint was already tried for this request.";
                }
                else if (!endpoint.Active)
                {
                    availabilitySummary.InactiveCount++;
                    candidate.ExclusionReasonCode = "EndpointInactive";
                    candidate.ExclusionReason = "The endpoint is inactive.";
                }
                else if (endpoint.ServiceState == EndpointServiceStateEnum.Quarantined)
                {
                    availabilitySummary.QuarantinedCount++;
                    candidate.ExclusionReasonCode = "EndpointQuarantined";
                    candidate.ExclusionReason = "The endpoint is quarantined and excluded from routing.";
                }
                else if (endpoint.ServiceState == EndpointServiceStateEnum.Draining)
                {
                    availabilitySummary.DrainingCount++;
                    candidate.ExclusionReasonCode = "EndpointDraining";
                    candidate.ExclusionReason = "The endpoint is draining and excluded from new assignments.";
                }
                else if (!candidate.IsHealthy)
                {
                    availabilitySummary.UnhealthyCount++;
                    candidate.ExclusionReasonCode = "EndpointUnhealthy";
                    candidate.ExclusionReason = "The endpoint is unhealthy.";
                }
                else if (!candidate.HasCapacity)
                {
                    availabilitySummary.AtCapacityCount++;
                    candidate.ExclusionReasonCode = "AllEndpointsAtCapacity";
                    candidate.ExclusionReason = "The endpoint is at capacity.";
                }
                else
                {
                    candidate.Included = true;
                    availableEndpoints.Add(new EndpointAvailability(endpoint, candidate.IsHealthy, candidate.HasCapacity));
                }

                decision.Candidates.Add(candidate);
            }

            AddTimeline(decision, "Availability", "Availability Screening", "Passed", availableEndpoints.Count + " endpoint(s) remain eligible after active, service-state, health, and capacity screening.");
        }

        private List<EndpointAvailability> ApplyEndpointGroups(VirtualModelRunner vmr, List<EndpointGroup> endpointGroups, List<EndpointAvailability> availableEndpoints, RoutingDecision decision)
        {
            if (endpointGroups == null || endpointGroups.Count < 1 || availableEndpoints == null || availableEndpoints.Count < 1)
            {
                AddTimeline(decision, "EndpointGroups", "Endpoint Groups", "Skipped", "No endpoint groups are configured; using the route endpoint list.");
                return availableEndpoints ?? new List<EndpointAvailability>();
            }

            Dictionary<string, EndpointAvailability> availableById = availableEndpoints
                .Where(item => item?.Endpoint != null)
                .ToDictionary(item => item.Endpoint.Id, item => item, StringComparer.Ordinal);

            List<EndpointGroup> viableGroups = endpointGroups
                .Where(group => group != null
                    && group.Active
                    && group.TrafficWeight > 0
                    && group.EndpointIds != null
                    && group.EndpointIds.Exists(endpointId => availableById.ContainsKey(endpointId)))
                .OrderBy(group => group.Priority)
                .ThenBy(group => group.Name)
                .ToList();

            if (viableGroups.Count < 1)
            {
                return new List<EndpointAvailability>();
            }

            int selectedPriority = viableGroups[0].Priority;
            List<EndpointGroup> priorityGroups = viableGroups.Where(group => group.Priority == selectedPriority).ToList();
            EndpointGroup selectedGroup = SelectTrafficSplitGroup(priorityGroups, decision);
            if (selectedGroup == null)
            {
                return new List<EndpointAvailability>();
            }

            decision.SelectedEndpointGroupId = selectedGroup.Id;
            decision.SelectedEndpointGroupName = selectedGroup.Name;
            decision.SelectedEndpointGroupPriority = selectedGroup.Priority;

            HashSet<string> selectedEndpointIds = new HashSet<string>(selectedGroup.EndpointIds ?? new List<string>(), StringComparer.Ordinal);
            List<EndpointAvailability> scoped = availableEndpoints
                .Where(item => item?.Endpoint != null && selectedEndpointIds.Contains(item.Endpoint.Id))
                .ToList();

            foreach (RoutingEndpointCandidate candidate in decision.Candidates)
            {
                if (candidate.Included && !selectedEndpointIds.Contains(candidate.EndpointId))
                {
                    candidate.Included = false;
                    candidate.ExclusionReasonCode = "EndpointGroupNotSelected";
                    candidate.ExclusionReason = "The endpoint was not in the selected endpoint group.";
                }
            }

            AddTimeline(decision, "EndpointGroups", "Endpoint Groups", "Passed", "Selected endpoint group '" + selectedGroup.Name + "' at priority " + selectedGroup.Priority + ".");
            return scoped;
        }

        private static EndpointGroup SelectTrafficSplitGroup(List<EndpointGroup> groups, RoutingDecision decision)
        {
            if (groups == null || groups.Count < 1)
            {
                return null;
            }

            if (groups.Count == 1)
            {
                decision.TrafficSplitBucket = 0;
                return groups[0];
            }

            int totalWeight = groups.Sum(group => group.TrafficWeight);
            if (totalWeight <= 0)
            {
                decision.TrafficSplitBucket = 0;
                return groups[0];
            }

            int bucket;
            lock (_RandomLock)
            {
                bucket = _Random.Next(totalWeight);
            }

            decision.TrafficSplitBucket = bucket;
            int cumulative = 0;
            foreach (EndpointGroup group in groups)
            {
                cumulative += group.TrafficWeight;
                if (bucket < cumulative)
                {
                    return group;
                }
            }

            return groups[groups.Count - 1];
        }

        private void ApplyAvailabilityDenial(RoutingDecision decision, AvailabilitySummary summary)
        {
            if (summary.AttemptedCount > 0)
            {
                Deny(decision, 502, "NoUntriedEndpointAvailable", "No endpoint that has not already been tried for this request is available.");
            }
            else if (summary.AtCapacityCount > 0 && summary.UnhealthyCount == 0 && summary.QuarantinedCount == 0 && summary.DrainingCount == 0)
            {
                Deny(decision, 429, "AllEndpointsAtCapacity", "All eligible endpoints are at capacity.");
            }
            else if (summary.QuarantinedCount > 0 && summary.QuarantinedCount == decision.Candidates.Count)
            {
                Deny(decision, 503, "AllEndpointsQuarantined", "All configured endpoints are quarantined.");
            }
            else if (summary.DrainingCount > 0 && summary.DrainingCount == decision.Candidates.Count)
            {
                Deny(decision, 503, "AllEndpointsDraining", "All configured endpoints are draining and unavailable for new work.");
            }
            else
            {
                Deny(decision, 502, "NoHealthyEndpointsAvailable", "No healthy endpoints are currently available for routing.");
            }

            AddTimeline(decision, "Availability", "Availability Screening", "Denied", decision.Message);
        }

        private void MergePolicyDiagnostics(RoutingDecision decision, LoadBalancingPolicyEvaluator.EvaluationResult evaluation)
        {
            foreach (LoadBalancingPolicyEvaluator.EndpointDiagnostic diagnostic in evaluation.Diagnostics ?? new List<LoadBalancingPolicyEvaluator.EndpointDiagnostic>())
            {
                RoutingEndpointCandidate candidate = decision.Candidates.Find(item => String.Equals(item.EndpointId, diagnostic.Availability?.Endpoint?.Id, StringComparison.Ordinal));
                if (candidate == null)
                {
                    continue;
                }

                if (!diagnostic.Included)
                {
                    candidate.Included = false;
                    candidate.ExclusionReasonCode = diagnostic.ExclusionReasonCode;
                    candidate.ExclusionReason = diagnostic.ExclusionReason;
                }
                candidate.PolicyScore = diagnostic.Score;

                foreach (LoadBalancingPolicyEvaluator.FilterDiagnostic filter in diagnostic.Filters)
                {
                    candidate.Evidence.Add(new RoutingDecisionStage
                    {
                        Code = "PolicyFilter",
                        Title = filter.Metric,
                        Outcome = filter.Passed ? "Passed" : "Failed",
                        Message = filter.Message,
                        Attributes = new Dictionary<string, string>
                        {
                            { "Expected", filter.ExpectedValue ?? String.Empty },
                            { "Actual", filter.ActualValue ?? String.Empty },
                            { "FailureCode", filter.FailureCode ?? String.Empty }
                        }
                    });
                }

                foreach (LoadBalancingPolicyEvaluator.RankingDiagnostic ranking in diagnostic.Ranking)
                {
                    candidate.Evidence.Add(new RoutingDecisionStage
                    {
                        Code = "PolicyRanking",
                        Title = ranking.Metric,
                        Outcome = String.IsNullOrEmpty(ranking.FailureCode) ? "Scored" : "Unavailable",
                        Message = ranking.Message,
                        Attributes = new Dictionary<string, string>
                        {
                            { "RawValue", ranking.RawValue.HasValue ? ranking.RawValue.Value.ToString("G") : String.Empty },
                            { "NormalizedValue", ranking.NormalizedValue.HasValue ? ranking.NormalizedValue.Value.ToString("G") : String.Empty },
                            { "WeightedContribution", ranking.WeightedContribution.HasValue ? ranking.WeightedContribution.Value.ToString("G") : String.Empty },
                            { "FailureCode", ranking.FailureCode ?? String.Empty }
                        }
                    });
                }
            }
        }

        private static List<EndpointAvailability> GetTiedCandidates(List<LoadBalancingPolicyEvaluator.EndpointCandidate> candidates)
        {
            List<EndpointAvailability> tiedCandidates = new List<EndpointAvailability>();
            if (candidates == null || candidates.Count < 1) return tiedCandidates;

            double topScore = candidates[0].Score;
            foreach (LoadBalancingPolicyEvaluator.EndpointCandidate candidate in candidates)
            {
                if (Math.Abs(candidate.Score - topScore) < 0.000001)
                {
                    tiedCandidates.Add(candidate.Availability);
                }
            }

            return tiedCandidates;
        }

        private static string GetDefaultRelativePath(ApiTypeEnum apiType)
        {
            switch (apiType)
            {
                case ApiTypeEnum.OpenAI:
                case ApiTypeEnum.OpenAICompatible:
                case ApiTypeEnum.vLLM:
                    return "/v1/chat/completions";
                case ApiTypeEnum.Anthropic:
                    return "/v1/messages";
                case ApiTypeEnum.TypeSafe:
                case ApiTypeEnum.Ollaya:
                    return "/v1/systemone";
                case ApiTypeEnum.Gemini:
                    return "/v1beta/models/gemini-1.5-flash:generateContent";
                case ApiTypeEnum.Ollama:
                default:
                    return "/api/chat";
            }
        }

        private static string GetHeaderValue(Dictionary<string, string> headers, string name)
        {
            if (headers == null || String.IsNullOrEmpty(name)) return null;
            foreach (KeyValuePair<string, string> header in headers)
            {
                if (String.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase)) return header.Value;
            }

            return null;
        }

        private static string DeriveClientKey(VirtualModelRunner vmr, RequestContext requestContext)
        {
            if (vmr == null || requestContext == null) return null;

            switch (vmr.SessionAffinityMode)
            {
                case SessionAffinityModeEnum.SourceIP:
                    // ClientIpAddress already honors X-Forwarded-For from trusted proxies (Webserver.TrustedProxies).
                    return requestContext.ClientIpAddress;
                case SessionAffinityModeEnum.ApiKey:
                    if (requestContext.Headers != null && requestContext.Headers.TryGetValue("Authorization", out string authorization) && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        return authorization.Substring(7).Trim();
                    }
                    return null;
                case SessionAffinityModeEnum.Header:
                    if (requestContext.Headers != null && !String.IsNullOrWhiteSpace(vmr.SessionAffinityHeader) && requestContext.Headers.TryGetValue(vmr.SessionAffinityHeader, out string headerValue))
                    {
                        return headerValue;
                    }
                    return null;
                case SessionAffinityModeEnum.None:
                default:
                    return null;
            }
        }

        private static LoadBalancingModeEnum MapTieBreaker(LoadBalancingPolicyTieBreakerEnum tieBreaker)
        {
            switch (tieBreaker)
            {
                case LoadBalancingPolicyTieBreakerEnum.Random:
                    return LoadBalancingModeEnum.Random;
                case LoadBalancingPolicyTieBreakerEnum.FirstAvailable:
                    return LoadBalancingModeEnum.FirstAvailable;
                case LoadBalancingPolicyTieBreakerEnum.RoundRobin:
                default:
                    return LoadBalancingModeEnum.RoundRobin;
            }
        }

        private static string BuildLoadBalancingScopeKey(VirtualModelRunner vmr)
        {
            if (vmr == null)
            {
                return _DefaultLeastRecentlyUsedScope;
            }

            return (vmr.TenantId ?? String.Empty) + ":" + (vmr.Id ?? String.Empty);
        }

        private static ModelRunnerEndpoint SelectEndpointWithWeight(List<EndpointAvailability> endpoints, LoadBalancingModeEnum mode, string routeScopeKey = null)
        {
            if (endpoints == null || endpoints.Count < 1) return null;
            if (endpoints.Count == 1)
            {
                if (mode == LoadBalancingModeEnum.LeastRecentlyUsed)
                {
                    MarkLeastRecentlyUsedSelection(routeScopeKey, endpoints[0].Endpoint.Id);
                }

                return endpoints[0].Endpoint;
            }

            switch (mode)
            {
                case LoadBalancingModeEnum.LeastRecentlyUsed:
                    return SelectLeastRecentlyUsedEndpoint(endpoints, routeScopeKey);
                case LoadBalancingModeEnum.Random:
                    int totalWeight = endpoints.Sum(item => item.Endpoint.Weight);
                    int randomValue;
                    lock (_RandomLock)
                    {
                        randomValue = _Random.Next(totalWeight);
                    }
                    int randomCumulative = 0;
                    foreach (EndpointAvailability item in endpoints)
                    {
                        randomCumulative += item.Endpoint.Weight;
                        if (randomValue < randomCumulative)
                        {
                            return item.Endpoint;
                        }
                    }
                    return endpoints[endpoints.Count - 1].Endpoint;
                case LoadBalancingModeEnum.FirstAvailable:
                    return endpoints[0].Endpoint;
                case LoadBalancingModeEnum.RoundRobin:
                default:
                    lock (_RoundRobinLock)
                    {
                        int totalRoundRobinWeight = endpoints.Sum(item => item.Endpoint.Weight);
                        int index = _RoundRobinIndex % totalRoundRobinWeight;
                        _RoundRobinIndex++;

                        int cumulative = 0;
                        foreach (EndpointAvailability item in endpoints)
                        {
                            cumulative += item.Endpoint.Weight;
                            if (index < cumulative)
                            {
                                return item.Endpoint;
                            }
                        }
                    }
                    return endpoints[endpoints.Count - 1].Endpoint;
            }
        }

        private static ModelRunnerEndpoint SelectLeastRecentlyUsedEndpoint(List<EndpointAvailability> endpoints, string routeScopeKey)
        {
            EndpointAvailability selected = endpoints[0];
            long selectedSequence = GetLeastRecentlyUsedSequence(routeScopeKey, selected.Endpoint.Id);

            for (int i = 1; i < endpoints.Count; i++)
            {
                EndpointAvailability candidate = endpoints[i];
                long candidateSequence = GetLeastRecentlyUsedSequence(routeScopeKey, candidate.Endpoint.Id);
                if (candidateSequence < selectedSequence)
                {
                    selected = candidate;
                    selectedSequence = candidateSequence;
                }
            }

            MarkLeastRecentlyUsedSelection(routeScopeKey, selected.Endpoint.Id);
            return selected.Endpoint;
        }

        private static long GetLeastRecentlyUsedSequence(string routeScopeKey, string endpointId)
        {
            if (_LeastRecentlyUsedSelections.TryGetValue(BuildLeastRecentlyUsedKey(routeScopeKey, endpointId), out long sequence))
            {
                return sequence;
            }

            return 0;
        }

        private static void MarkLeastRecentlyUsedSelection(string routeScopeKey, string endpointId)
        {
            if (String.IsNullOrWhiteSpace(endpointId))
            {
                return;
            }

            long sequence = Interlocked.Increment(ref _LeastRecentlyUsedSequence);
            _LeastRecentlyUsedSelections[BuildLeastRecentlyUsedKey(routeScopeKey, endpointId)] = sequence;
        }

        private static string BuildLeastRecentlyUsedKey(string routeScopeKey, string endpointId)
        {
            string scope = !String.IsNullOrWhiteSpace(routeScopeKey) ? routeScopeKey : _DefaultLeastRecentlyUsedScope;
            return scope + "|" + (endpointId ?? String.Empty);
        }

        private static void AddTimeline(RoutingDecision decision, string code, string title, string outcome, string message, Dictionary<string, string> attributes = null)
        {
            decision.Timeline.Add(new RoutingDecisionStage
            {
                Code = code,
                Title = title,
                Outcome = outcome,
                Message = message,
                Attributes = attributes ?? new Dictionary<string, string>(StringComparer.InvariantCultureIgnoreCase)
            });
        }

        private static void Deny(RoutingDecision decision, int httpStatusCode, string denialReasonCode, string message)
        {
            decision.Success = false;
            decision.HttpStatusCode = httpStatusCode;
            decision.OutcomeCode = "Denied";
            decision.DenialReasonCode = denialReasonCode;
            decision.DenialReason = message;
            decision.Message = message;
        }

        private static void MarkSelectedCandidate(RoutingDecision decision, string endpointId)
        {
            if (decision == null || String.IsNullOrWhiteSpace(endpointId)) return;

            RoutingEndpointCandidate candidate = decision.Candidates.Find(item => String.Equals(item.EndpointId, endpointId, StringComparison.Ordinal));
            if (candidate != null)
            {
                candidate.Selected = true;
                if (candidate.AdaptiveScore != null)
                {
                    decision.SelectedAdaptiveScore = candidate.AdaptiveScore.Score;
                }

                if (candidate.RuntimeStats != null && candidate.RuntimeStats.BackoffActive && String.IsNullOrWhiteSpace(decision.BackoffReason))
                {
                    decision.BackoffReason = candidate.RuntimeStats.BackoffReason;
                }
            }
        }

        private static string FindBackoffReason(RoutingDecision decision)
        {
            RoutingEndpointCandidate candidate = decision?.Candidates?.FirstOrDefault(item =>
                String.Equals(item.ExclusionReasonCode, "EndpointInTransientBackoff", StringComparison.Ordinal)
                && item.RuntimeStats != null
                && !String.IsNullOrWhiteSpace(item.RuntimeStats.BackoffReason));

            return candidate?.RuntimeStats?.BackoffReason;
        }

        private sealed class AvailabilitySummary
        {
            public int InactiveCount { get; set; }
            public int DrainingCount { get; set; }
            public int QuarantinedCount { get; set; }
            public int UnhealthyCount { get; set; }
            public int AtCapacityCount { get; set; }
            public int AttemptedCount { get; set; }
        }

    }
}
