namespace Conductor.Server.Controllers
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using ConductorConstants = Conductor.Core.Constants;
    using Conductor.Core.Database;
    using Conductor.Core.Enums;
    using Conductor.Core.Helpers;
    using Conductor.Core.Models;
    using Conductor.Core.Serialization;
    using Conductor.Core.Settings;
    using Conductor.Core.Telemetry;
    using Conductor.Server.Services;
    using SyslogLogging;
    using WatsonWebserver.Core;

    using HttpMethod = WatsonWebserver.Core.HttpMethod;
    /// <summary>
    /// Proxy controller for virtual model runner requests.
    /// </summary>
    public class ProxyController : BaseController
    {
        private static readonly string _Header = "[ProxyController] ";
        private const string _UpstreamTimeoutErrorCode = "UpstreamTimeout";
        private const string _RunnerLoadTimeoutErrorCode = "RunnerLoadTimeout";
        private readonly HealthCheckService _HealthCheckService;
        private readonly RequestHistoryService _RequestHistoryService;
        private readonly RoutingDecisionService _RoutingDecisionService;
        private readonly OperationalMetricsService _Metrics;
        private readonly EndpointRuntimeStatsService _RuntimeStatsService;
        private readonly ModelAccessControlSettings _ModelAccessControlSettings;
        private readonly ClientIpResolver _ClientIpResolver;
        private readonly ModelAccessListModelsResponseFilter _ModelAccessListModelsResponseFilter;
        private readonly AnthropicSettings _AnthropicSettings;
        private readonly TypeSafeSettings _TypeSafeSettings;
        private static readonly HashSet<string> _NeverForwardedRequestHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "authorization",
            "x-api-key",
            "anthropic-api-key",
            "x-goog-api-key",
            "host",
            "content-length",
            "content-type"
        };

        /// <summary>
        /// Buffer size for streaming responses. Default is 8KB.
        /// </summary>
        public int StreamingBufferSize { get; set; } = 8192;

        /// <summary>
        /// Longest interval, in milliseconds, between re-checks while an admitted request waits for a free endpoint
        /// slot. The wait also ends early whenever endpoint capacity changes. Minimum 50, default 500.
        /// </summary>
        public int EndpointSlotRecheckIntervalMs
        {
            get => _EndpointSlotRecheckIntervalMs;
            set => _EndpointSlotRecheckIntervalMs = (value < 50 ? 50 : value);
        }

        private int _EndpointSlotRecheckIntervalMs = 500;

        private readonly Services.QosAdmissionService _QosAdmissionService;

        /// <summary>
        /// Instantiate the proxy controller.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="authService">Authentication service.</param>
        /// <param name="serializer">Serializer.</param>
        /// <param name="logging">Logging module.</param>
        /// <param name="healthCheckService">Health check service (optional).</param>
        /// <param name="sessionAffinityService">Session affinity service (optional).</param>
        /// <param name="requestHistoryService">Request history service (optional).</param>
        /// <param name="routingDecisionService">Shared routing-decision service (optional).</param>
        /// <param name="metrics">Operational metrics service (optional).</param>
        /// <param name="modelAccessControlSettings">Model access control settings (optional).</param>
        /// <param name="modelAccessControlService">Model access control service (optional).</param>
        /// <param name="runtimeStatsService">Runtime stats service (optional).</param>
        /// <param name="qosAdmissionService">QoS admission service (optional); when null, requests bypass QoS admission control.</param>
        /// <param name="clientIpResolver">Client IP resolver (optional); when null, forwarded-for headers are ignored and the connecting peer address is used.</param>
        /// <param name="anthropicSettings">Anthropic settings (optional); when null, defaults are used.</param>
        /// <param name="typeSafeSettings">TypeSafe settings (optional); when null, defaults are used.</param>
        public ProxyController(
            DatabaseDriverBase database,
            AuthenticationService authService,
            Serializer serializer,
            LoggingModule logging,
            HealthCheckService healthCheckService = null,
            SessionAffinityService sessionAffinityService = null,
            RequestHistoryService requestHistoryService = null,
            RoutingDecisionService routingDecisionService = null,
            OperationalMetricsService metrics = null,
            ModelAccessControlSettings modelAccessControlSettings = null,
            IModelAccessControlService modelAccessControlService = null,
            EndpointRuntimeStatsService runtimeStatsService = null,
            Services.QosAdmissionService qosAdmissionService = null,
            ClientIpResolver clientIpResolver = null,
            AnthropicSettings anthropicSettings = null,
            TypeSafeSettings typeSafeSettings = null)
            : base(database, authService, serializer, logging)
        {
            _AnthropicSettings = anthropicSettings ?? new AnthropicSettings();
            _TypeSafeSettings = typeSafeSettings ?? new TypeSafeSettings();
            _QosAdmissionService = qosAdmissionService;
            _HealthCheckService = healthCheckService;
            _RequestHistoryService = requestHistoryService;
            _RoutingDecisionService = routingDecisionService;
            _Metrics = metrics;
            _RuntimeStatsService = runtimeStatsService;
            _ModelAccessControlSettings = modelAccessControlSettings ?? new ModelAccessControlSettings();
            _ClientIpResolver = clientIpResolver ?? new ClientIpResolver();
            if (modelAccessControlService != null)
            {
                _ModelAccessListModelsResponseFilter = new ModelAccessListModelsResponseFilter(
                    database,
                    modelAccessControlService,
                    _ModelAccessControlSettings,
                    logging);
            }
        }

        /// <summary>
        /// Handle incoming proxy request.
        /// Supports standard HTTP responses, chunked transfer encoding, and Server-Sent Events (SSE).
        /// </summary>
        /// <param name="ctx">The HTTP context.</param>
        /// <param name="requestContext">Request context containing the pre-read request body.</param>
        /// <param name="cancellationToken">Cancellation token for the operation.</param>
        /// <exception cref="ArgumentNullException">Thrown if requestContext is null.</exception>
        /// <exception cref="OperationCanceledException">Thrown if the operation is cancelled.</exception>
        public async Task HandleRequest(HttpContextBase ctx, RequestContext requestContext, CancellationToken cancellationToken = default)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            Activity proxyActivity = ConductorTelemetry.InferenceSource.StartActivity("inference.proxy", ActivityKind.Server);
            RequestHistoryDetail historyDetail = null;
            RoutingExecutionResult routingResult = null;
            ModelRunnerEndpoint endpoint = null;
            VirtualModelRunner vmr = null;
            bool incrementedInFlight = false;
            bool runtimeStatsAdmitted = false;
            bool runtimeStatsCompleted = false;
            RequestAnalyticsCapture analyticsCapture = new RequestAnalyticsCapture();
            Services.QosAdmissionResult qosAdmission = null;

            try
            {
                UrlContext urlContext = UrlContext.Parse(ctx.Request.Url.RawWithQuery, ctx.Request.Method.ToString());
                if (urlContext == null || String.IsNullOrEmpty(urlContext.BasePath))
                {
                    await SendNotFound(ctx, null).ConfigureAwait(false);
                    return;
                }

                vmr = await Database.VirtualModelRunner.ReadByBasePathAsync(urlContext.BasePath, cancellationToken).ConfigureAwait(false);
                if (vmr == null || !vmr.Active)
                {
                    await SendNotFound(ctx, null).ConfigureAwait(false);
                    return;
                }

                // GET/HEAD on the VMR base URL is a health probe: answered from Conductor's own endpoint
                // health state without authentication, QoS admission, endpoint capacity, or an upstream call.
                if (IsHealthProbe(ctx.Request.Method, urlContext))
                {
                    await SendHealthProbeResponseAsync(ctx, vmr, cancellationToken).ConfigureAwait(false);
                    return;
                }

                // Route-level authentication defers failures on Anthropic runners so they can be answered in Anthropic shape.
                if (ctx.Metadata is ProxyAuthenticationFailure deferredFailure)
                {
                    AuditModelAccessAuthenticationFailure(ctx, vmr, "AuthenticationFailed");
                    await SendUnauthorized(ctx, vmr, deferredFailure.Message, "AuthenticationFailed").ConfigureAwait(false);
                    return;
                }

                // Classification uses the runner's configured API type: nothing is inferred from the path. A path outside
                // the type's namespace, or an unsupported stateful route, is answered with 404 and never forwarded.
                urlContext.Classify(vmr.ApiType, ctx.Request.Method.ToString());
                if (urlContext.IsNotFound)
                {
                    string notFoundMessage;
                    string notFoundCode;
                    if (urlContext.HasUnsafePathSegments)
                    {
                        notFoundMessage = "The path contains dot segments or encoded path separators, which Conductor does not forward.";
                        notFoundCode = "UnsafePath";
                    }
                    else if (urlContext.IsUnsupportedRoute)
                    {
                        notFoundMessage = "Message Batches and Files are not supported through Conductor.";
                        notFoundCode = "UnsupportedRoute";
                    }
                    else
                    {
                        notFoundMessage = "The path '" + urlContext.RelativePath + "' is outside the '" + UrlContext.GetApiNamespace(vmr.ApiType) + "' namespace of this " + vmr.ApiType + " virtual model runner.";
                        notFoundCode = "OutsideApiNamespace";
                    }

                    await SendErrorResponse(ctx, Conductor.Core.Models.ApiErrorResponse.NotFound(notFoundMessage), vmr, notFoundCode).ConfigureAwait(false);
                    return;
                }

                if (!await AuthenticateProxyForModelAccessAsync(ctx, vmr, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                PopulateRequestContext(ctx, requestContext, urlContext, vmr);
                analyticsCapture.RequestBytes = requestContext?.Data?.LongLength;

                if (proxyActivity != null)
                {
                    proxyActivity.SetTag("conductor.vmr", vmr.Name);
                    proxyActivity.SetTag("conductor.vmr_id", vmr.Id);
                    proxyActivity.SetTag("conductor.tenant_id", vmr.TenantId);
                    proxyActivity.SetTag("conductor.api_family", ApiFamilyResolver.Resolve(requestContext.RequestType));
                    proxyActivity.SetTag("conductor.request_type", requestContext.RequestType.ToString());
                    proxyActivity.SetTag("conductor.model", requestContext.ModelName);
                    proxyActivity.SetTag("http.request.method", ctx.Request.Method.ToString());
                }

                if (_RequestHistoryService != null && _RequestHistoryService.IsEnabled && vmr.RequestHistoryEnabled)
                {
                    Dictionary<string, string> requestHeaders = GetRequestHeaders(ctx);
                    string requestBody = requestContext.Data != null ? Encoding.UTF8.GetString(requestContext.Data) : null;

                    historyDetail = await _RequestHistoryService.CreateEntryAsync(
                        vmr,
                        requestContext,
                        ctx.Request.Url.RawWithoutQuery,
                        requestHeaders,
                        requestBody,
                        cancellationToken).ConfigureAwait(false);
                }

                if (urlContext.IsDecisionRequest)
                {
                    string decisionError = ValidateDecisionRequest(requestContext.Data, out int questionCount);
                    analyticsCapture.DecisionQuestionCount = questionCount > 0 ? questionCount : (int?)null;
                    if (questionCount > 0)
                    {
                        proxyActivity?.SetTag(ConductorTelemetry.MetricDecisionQuestionCount, questionCount);
                        ConductorTelemetry.DecisionQuestionCount.Record(questionCount, new KeyValuePair<string, object>(ConductorTelemetry.TagVmr, vmr.Name));
                    }

                    if (decisionError != null)
                    {
                        analyticsCapture.ErrorType = "DecisionRequestInvalid";
                        analyticsCapture.ErrorMessage = decisionError;
                        Conductor.Core.Models.ApiErrorResponse badRequest = new Conductor.Core.Models.ApiErrorResponse
                        {
                            Error = decisionError,
                            StatusCode = 400,
                            Code = "DecisionRequestInvalid"
                        };
                        await SendErrorResponse(ctx, badRequest, vmr, "DecisionRequestInvalid").ConfigureAwait(false);
                        await RecordDenialAsync(historyDetail, null, null, 400, stopwatch, analyticsCapture, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                }

                routingResult = await EvaluateRoutingAsync(vmr, urlContext, requestContext, cancellationToken).ConfigureAwait(false);
                analyticsCapture.RoutingDurationMs = (int)stopwatch.ElapsedMilliseconds;
                endpoint = routingResult.Endpoint;

                // A capacity-only denial is not final when QoS is active: the request queues for admission instead.
                if (!IsRouted(routingResult) && !(IsCapacityDenial(routingResult) && _QosAdmissionService != null))
                {
                    await DenyWithRoutingDecisionAsync(ctx, vmr, routingResult, null, historyDetail, stopwatch, analyticsCapture, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (_QosAdmissionService != null)
                {
                    Services.QosClassificationContext qosContext = BuildQosContext(ctx, requestContext, vmr);
                    using (Activity qosActivity = ConductorTelemetry.InferenceSource.StartActivity("inference.qos.admit", ActivityKind.Internal))
                    {
                        // The cancellation token is the Watson per-request token, which is cancelled on client
                        // disconnect/abort (WatsonWebserver 7.1). A client that gives up while parked in admission
                        // therefore releases its slot promptly rather than occupying capacity until the profile's
                        // MaxQueueWaitMs deadline. Parked waiters are still released on server shutdown via the
                        // admission service's own token.
                        qosAdmission = await _QosAdmissionService.AdmitAsync(vmr, qosContext, cancellationToken).ConfigureAwait(false);
                        if (qosActivity != null && qosAdmission != null)
                        {
                            qosActivity.SetTag("conductor.qos_class", qosAdmission.ClassKey);
                            qosActivity.SetTag("conductor.qos_outcome", qosAdmission.Outcome.ToString());
                        }
                    }

                    if (qosAdmission != null && !qosAdmission.Admitted)
                    {
                        analyticsCapture.ErrorType = "Qos" + qosAdmission.Outcome;
                        analyticsCapture.ErrorMessage = qosAdmission.Reason;
                        string qosMessage = GetQosRejectionMessage(qosAdmission);
                        ApplyQosDenial(routingResult.Decision, qosAdmission, qosMessage);
                        await SendQosRejection(ctx, vmr, qosAdmission, qosMessage).ConfigureAwait(false);
                        await RecordDenialAsync(historyDetail, routingResult, null, qosAdmission.StatusCode, stopwatch, analyticsCapture, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (qosAdmission != null && qosAdmission.ClassKey != null)
                    {
                        AddTimelineStage(routingResult.Decision, "QosAdmission", "QoS Admission", "Admitted",
                            "Admitted as class '" + qosAdmission.ClassKey + "' after waiting " + qosAdmission.WaitMs.ToString("F0") + " ms.");
                    }
                }

                // Take an endpoint slot. When the endpoint is saturated (for example by another runner sharing it),
                // an admitted request waits for a slot until its QoS deadline instead of failing immediately.
                int limiterStartMs = (int)stopwatch.ElapsedMilliseconds;
                while (true)
                {
                    if (IsRouted(routingResult))
                    {
                        endpoint = routingResult.Endpoint;
                        if (_HealthCheckService == null) break;
                        incrementedInFlight = _HealthCheckService.TryIncrementInFlight(endpoint.Id, endpoint.MaxParallelRequests);
                        if (incrementedInFlight) break;
                    }
                    else if (!IsCapacityDenial(routingResult))
                    {
                        // While waiting, routing changed to a non-capacity denial (for example, the endpoint became unhealthy).
                        analyticsCapture.EndpointLimiterWaitMs = Math.Max(0, (int)stopwatch.ElapsedMilliseconds - limiterStartMs);
                        await DenyWithRoutingDecisionAsync(ctx, vmr, routingResult, null, historyDetail, stopwatch, analyticsCapture, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    int remainingMs = GetEndpointSlotWaitRemainingMs(qosAdmission);
                    if (remainingMs <= 0 || _HealthCheckService == null)
                    {
                        analyticsCapture.EndpointLimiterWaitMs = Math.Max(0, (int)stopwatch.ElapsedMilliseconds - limiterStartMs);
                        if (qosAdmission != null && qosAdmission.ClassKey != null)
                        {
                            _QosAdmissionService.RecordEndpointSlotTimeout(vmr.Id, qosAdmission.ClassKey);
                        }

                        ApplyEndpointAtCapacityDenial(routingResult);
                        await DenyWithRoutingDecisionAsync(ctx, vmr, routingResult, routingResult.Endpoint, historyDetail, stopwatch, analyticsCapture, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    await _HealthCheckService.WaitForCapacityChangeAsync(Math.Min(remainingMs, EndpointSlotRecheckIntervalMs), cancellationToken).ConfigureAwait(false);
                    routingResult = await EvaluateRoutingAsync(vmr, urlContext, requestContext, cancellationToken).ConfigureAwait(false);
                }

                analyticsCapture.EndpointLimiterWaitMs = Math.Max(0, (int)stopwatch.ElapsedMilliseconds - limiterStartMs);
                if (analyticsCapture.EndpointLimiterWaitMs > 0 && incrementedInFlight)
                {
                    AddTimelineStage(routingResult.Decision, "EndpointSlot", "Endpoint Slot", "Acquired",
                        "Waited " + analyticsCapture.EndpointLimiterWaitMs + " ms for a free slot on endpoint '" + endpoint.Name + "'.");
                }

                // Same-request retry: an attempt that fails before any byte reaches the client is routed again, excluding
                // every endpoint already tried, until it succeeds, no untried endpoint is available, or MaxAttempts is reached.
                RetrySettings retrySettings = vmr.Retry ?? new RetrySettings();
                int maxAttempts = (retrySettings.Enabled && IsRetryableRequest(urlContext)) ? retrySettings.MaxAttempts : 1;
                List<string> attemptedEndpointIds = new List<string>();
                int attempt = 1;

                while (true)
                {
                    if (_RuntimeStatsService != null)
                    {
                        _RuntimeStatsService.RecordAdmission(vmr, endpoint);
                        runtimeStatsAdmitted = true;
                        runtimeStatsCompleted = false;
                    }

                    if (proxyActivity != null)
                    {
                        proxyActivity.SetTag(ConductorTelemetry.AttributeEndpointApiType, endpoint.ApiType.ToString());
                    }

                    // Set before forwarding, so every outcome, including an exception from the last attempt, reports it.
                    ApplyAttemptCount(ctx, routingResult.Decision, attempt);
                    string targetUrl = BuildTargetUrl(endpoint, routingResult.UrlContext);
                    analyticsCapture.UpstreamStartOffsetMs = (int)stopwatch.ElapsedMilliseconds;
                    HttpResponseMessage response = null;
                    Exception attemptFailure = null;
                    try
                    {
                        response = await ForwardRequestAsync(
                            ctx,
                            targetUrl,
                            vmr,
                            endpoint,
                            routingResult.RequestBody,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (UpstreamTimeoutException ex) when (attempt < maxAttempts && retrySettings.RetryOnTimeout)
                    {
                        attemptFailure = ex;
                    }
                    catch (HttpRequestException ex) when (attempt < maxAttempts && retrySettings.RetryOnConnectionFailure && !cancellationToken.IsCancellationRequested)
                    {
                        attemptFailure = ex;
                    }

                    string retryReason = null;
                    if (attemptFailure != null)
                    {
                        retryReason = MapRuntimeErrorCode(attemptFailure);
                    }
                    else if (attempt < maxAttempts && IsRetryableResponse(response, retrySettings))
                    {
                        retryReason = "Upstream" + ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }

                    if (retryReason == null)
                    {
                        using (response)
                        {
                            analyticsCapture.UpstreamHeadersOffsetMs = (int)stopwatch.ElapsedMilliseconds;
                            await SendProxyResponse(
                                ctx,
                                response,
                                vmr,
                                routingResult,
                                requestContext,
                                historyDetail,
                                stopwatch,
                                analyticsCapture,
                                () => runtimeStatsCompleted = true,
                                cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    }

                    // The attempt failed in a retryable way: look for an endpoint not yet tried.
                    attemptedEndpointIds.Add(endpoint.Id);
                    AddTimelineStage(routingResult.Decision, "UpstreamAttempt", "Upstream Attempt " + attempt.ToString(System.Globalization.CultureInfo.InvariantCulture), "Failed",
                        "Attempt " + attempt + " on endpoint '" + endpoint.Name + "' failed (" + retryReason + ").");

                    RoutingExecutionResult retryRouting;
                    try
                    {
                        retryRouting = await EvaluateRoutingAsync(vmr, urlContext, requestContext, cancellationToken, attemptedEndpointIds).ConfigureAwait(false);
                    }
                    catch
                    {
                        response?.Dispose();
                        throw;
                    }

                    bool retrySlotAcquired = IsRouted(retryRouting)
                        && (_HealthCheckService == null || _HealthCheckService.TryIncrementInFlight(retryRouting.Endpoint.Id, retryRouting.Endpoint.MaxParallelRequests));

                    if (!retrySlotAcquired)
                    {
                        // No other endpoint can take the request now: return the last attempt's failure unchanged. Its runtime
                        // stats are recorded by the outer exception handlers or by SendProxyResponse, as for any failure.
                        string noRetryMessage = IsRouted(retryRouting)
                            ? "No retry: the next endpoint, '" + retryRouting.Endpoint.Name + "', has no free slot."
                            : "No retry: " + (retryRouting?.Decision?.DenialReason ?? "no untried endpoint is available.");
                        AddTimelineStage(routingResult.Decision, "Retry", "Retry", "NotRetried", noRetryMessage);
                        if (attemptFailure != null)
                        {
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(attemptFailure).Throw();
                        }

                        using (response)
                        {
                            analyticsCapture.UpstreamHeadersOffsetMs = (int)stopwatch.ElapsedMilliseconds;
                            await SendProxyResponse(
                                ctx,
                                response,
                                vmr,
                                routingResult,
                                requestContext,
                                historyDetail,
                                stopwatch,
                                analyticsCapture,
                                () => runtimeStatsCompleted = true,
                                cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    }

                    RecordFailedAttempt(vmr, endpoint, response, attemptFailure, retryReason, stopwatch, analyticsCapture);
                    runtimeStatsCompleted = true;
                    response?.Dispose();
                    if (incrementedInFlight && _HealthCheckService != null)
                    {
                        _HealthCheckService.DecrementInFlight(endpoint.Id);
                    }

                    incrementedInFlight = _HealthCheckService != null;
                    AddTimelineStage(retryRouting.Decision, "Retry", "Retry", "Rerouted",
                        "Retrying on endpoint '" + retryRouting.Endpoint.Name + "' after attempt " + attempt + " failed (" + retryReason + ").");
                    retryRouting.Decision.Timeline.InsertRange(0, routingResult.Decision.Timeline);
                    routingResult = retryRouting;
                    endpoint = retryRouting.Endpoint;
                    attempt++;

                    ConductorTelemetry.InferenceRetries.Add(1, new TagList
                    {
                        { ConductorTelemetry.TagApiFamily, ApiFamilyResolver.Resolve(requestContext.RequestType) },
                        { ConductorTelemetry.TagVmr, vmr.Name },
                        { "reason", retryReason }
                    });
                    Logging.Info(_Header + "retrying request on endpoint " + endpoint.Id + " (attempt " + attempt + " of " + maxAttempts + ") after " + retryReason);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The client disconnected/aborted before the upstream response completed, cancelling the
                // per-request token (distinct from a timeout, where only the linked timeout token fires and
                // cancellationToken.IsCancellationRequested stays false). The upstream HttpClient call was
                // already cancelled by the linked token, so capacity is released promptly. The client is gone,
                // so no response is written, and this is not an endpoint fault, so endpoint health is not
                // penalized. In-flight/limiter accounting is released in the finally block below.
                Logging.Debug(_Header + "client disconnected; upstream request cancelled");
                analyticsCapture.ErrorType = "ClientCancelled";
                analyticsCapture.ErrorMessage = "Client disconnected before the response completed.";

                if (proxyActivity != null)
                {
                    proxyActivity.SetTag("conductor.client_cancelled", true);
                    proxyActivity.SetStatus(ActivityStatusCode.Error, "Client disconnected");
                }

                if (historyDetail != null && _RequestHistoryService != null)
                {
                    // Use a fresh token: the request token is already cancelled and would abort the write.
                    // 499 (client closed request) distinguishes an abandoned request from a 504 timeout.
                    await _RequestHistoryService.UpdateWithResponseAsync(
                        historyDetail,
                        routingResult?.Decision,
                        endpoint,
                        routingResult?.ModelDefinition,
                        routingResult?.ModelConfiguration,
                        499,
                        null,
                        "Client disconnected before the response completed.",
                        stopwatch,
                        CancellationToken.None,
                        null,
                        analyticsCapture).ConfigureAwait(false);
                }

                if (runtimeStatsAdmitted && !runtimeStatsCompleted && _RuntimeStatsService != null && vmr != null && endpoint != null)
                {
                    _RuntimeStatsService.RecordCancellation(vmr, endpoint);
                    runtimeStatsCompleted = true;
                }
            }
            catch (UpstreamTimeoutException ex)
            {
                Logging.Warn(_Header + ex.Message);
                analyticsCapture.ErrorType = _UpstreamTimeoutErrorCode;
                analyticsCapture.ErrorMessage = ex.Message;

                TagList errorTags = new TagList
                {
                    { ConductorTelemetry.TagApiFamily, ApiFamilyResolver.Resolve(requestContext != null ? requestContext.RequestType : RequestTypeEnum.Unknown) },
                    { ConductorTelemetry.TagVmr, vmr != null ? vmr.Name : "unknown" },
                    { "exception_type", ex.GetType().Name }
                };
                ConductorTelemetry.InferenceUpstreamErrors.Add(1, errorTags);

                if (proxyActivity != null)
                {
                    proxyActivity.SetTag("exception.type", ex.GetType().FullName);
                    proxyActivity.SetTag("conductor.timeout_ms", ex.Timeout.TimeoutMs);
                    proxyActivity.SetTag("conductor.timeout_source", ex.Timeout.Source.ToString());
                    proxyActivity.SetStatus(ActivityStatusCode.Error, ex.Message);
                }

                ctx.Response.Headers.Add(ConductorConstants.HeaderErrorCode, _UpstreamTimeoutErrorCode);
                await SendErrorResponse(ctx, Conductor.Core.Models.ApiErrorResponse.GatewayTimeout(ex.Message, _UpstreamTimeoutErrorCode), vmr, _UpstreamTimeoutErrorCode).ConfigureAwait(false);

                if (historyDetail != null && _RequestHistoryService != null)
                {
                    await _RequestHistoryService.UpdateWithResponseAsync(
                        historyDetail,
                        routingResult?.Decision,
                        endpoint,
                        routingResult?.ModelDefinition,
                        routingResult?.ModelConfiguration,
                        504,
                        null,
                        ex.Message,
                        stopwatch,
                        cancellationToken,
                        null,
                        analyticsCapture).ConfigureAwait(false);
                }

                if (runtimeStatsAdmitted && !runtimeStatsCompleted && _RuntimeStatsService != null && vmr != null && endpoint != null)
                {
                    _RuntimeStatsService.RecordFailure(
                        vmr,
                        endpoint,
                        MapRuntimeErrorCode(ex),
                        GetUpstreamElapsedMs(stopwatch, analyticsCapture),
                        vmr.AdaptiveLoadBalancing);
                    runtimeStatsCompleted = true;
                }
            }
            catch (Exception ex)
            {
                Logging.Warn(_Header + "proxy exception:" + Environment.NewLine + ex.ToString());
                analyticsCapture.ErrorType = ex.GetType().Name;
                analyticsCapture.ErrorMessage = ex.Message;

                TagList errorTags = new TagList
                {
                    { ConductorTelemetry.TagApiFamily, ApiFamilyResolver.Resolve(requestContext != null ? requestContext.RequestType : RequestTypeEnum.Unknown) },
                    { ConductorTelemetry.TagVmr, vmr != null ? vmr.Name : "unknown" },
                    { "exception_type", ex.GetType().Name }
                };
                ConductorTelemetry.InferenceUpstreamErrors.Add(1, errorTags);

                if (proxyActivity != null)
                {
                    proxyActivity.SetTag("exception.type", ex.GetType().FullName);
                    proxyActivity.SetStatus(ActivityStatusCode.Error, ex.Message);
                }

                await SendBadGateway(ctx, vmr, "Proxy error: " + ex.Message).ConfigureAwait(false);

                if (historyDetail != null && _RequestHistoryService != null)
                {
                    await _RequestHistoryService.UpdateWithResponseAsync(
                        historyDetail,
                        routingResult?.Decision,
                        endpoint,
                        routingResult?.ModelDefinition,
                        routingResult?.ModelConfiguration,
                        502,
                        null,
                        "Proxy error: " + ex.Message,
                        stopwatch,
                        cancellationToken,
                        null,
                        analyticsCapture).ConfigureAwait(false);
                }

                if (runtimeStatsAdmitted && !runtimeStatsCompleted && _RuntimeStatsService != null && vmr != null && endpoint != null)
                {
                    _RuntimeStatsService.RecordFailure(
                        vmr,
                        endpoint,
                        MapRuntimeErrorCode(ex),
                        GetUpstreamElapsedMs(stopwatch, analyticsCapture),
                        vmr.AdaptiveLoadBalancing);
                    runtimeStatsCompleted = true;
                }
            }
            finally
            {
                if (qosAdmission != null)
                {
                    try { qosAdmission.Complete(); } catch { /* best effort */ }
                }

                if (incrementedInFlight && _HealthCheckService != null && endpoint != null)
                {
                    _HealthCheckService.DecrementInFlight(endpoint.Id);
                }

                proxyActivity?.Dispose();
            }
        }

        /// <summary>
        /// Build a QoS classification context from the resolved request context.
        /// </summary>
        /// <param name="ctx">HTTP context.</param>
        /// <param name="rc">Resolved request context.</param>
        /// <param name="vmr">Resolved virtual model runner.</param>
        /// <returns>Classification context.</returns>
        private Services.QosClassificationContext BuildQosContext(HttpContextBase ctx, RequestContext rc, VirtualModelRunner vmr)
        {
            Services.QosClassificationContext qosContext = new Services.QosClassificationContext
            {
                Headers = rc?.Headers,
                Model = rc?.ModelName,
                ApiFamily = ApiFamilyResolver.Resolve(rc != null ? rc.RequestType : RequestTypeEnum.Unknown),
                RequestType = rc != null ? rc.RequestType.ToString() : null,
                TenantId = rc?.TenantId ?? vmr?.TenantId,
                CredentialId = rc?.CredentialId,
                UserId = rc?.UserId,
                ClientIp = rc?.ClientIpAddress,
                Vmr = vmr?.Name,
                BodyValues = ExtractBodyValues(rc?.Data),
                QueryValues = ExtractQueryValues(ctx)
            };
            return qosContext;
        }

        private Dictionary<string, string> ExtractBodyValues(byte[] data)
        {
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (data == null || data.Length < 1) return values;

            try
            {
                Dictionary<string, object> parsed = Serializer.DeserializeJson<Dictionary<string, object>>(Encoding.UTF8.GetString(data));
                if (parsed != null)
                {
                    foreach (KeyValuePair<string, object> kvp in parsed)
                    {
                        if (kvp.Value != null) values[kvp.Key] = kvp.Value.ToString();
                    }
                }
            }
            catch
            {
                // Non-JSON body; no body attributes to classify on.
            }

            return values;
        }

        private Dictionary<string, string> ExtractQueryValues(HttpContextBase ctx)
        {
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                System.Collections.Specialized.NameValueCollection elements = ctx?.Request?.Query?.Elements;
                if (elements != null)
                {
                    foreach (string key in elements.AllKeys)
                    {
                        if (!String.IsNullOrEmpty(key)) values[key] = elements.Get(key);
                    }
                }
            }
            catch
            {
                // Query not enumerable; ignore.
            }

            return values;
        }

        private async Task SendQosRejection(HttpContextBase ctx, VirtualModelRunner vmr, Services.QosAdmissionResult admission, string message)
        {
            try
            {
                if (admission.IncludeRetryAfter)
                {
                    ctx.Response.Headers.Add("Retry-After", admission.RetryAfterSeconds.ToString());
                }

                Conductor.Core.Models.ApiErrorResponse error = Conductor.Core.Models.ApiErrorResponse.TooManyRequests(message);
                error.StatusCode = admission.StatusCode;
                await SendErrorResponse(ctx, error, vmr, "Qos" + admission.Outcome).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The client may have disconnected; nothing more to do.
                Logging.Debug(_Header + "failed to send QoS rejection: " + ex.Message);
            }
        }

        private static string GetQosRejectionMessage(Services.QosAdmissionResult admission)
        {
            switch (admission.Outcome)
            {
                case Services.QosAdmissionOutcomeEnum.TimedOut:
                    return "The request exceeded the QoS queue wait deadline.";
                case Services.QosAdmissionOutcomeEnum.Aborted:
                    return "The client disconnected while the request was queued.";
                default:
                    if (String.Equals(admission.Reason, "shutdown", StringComparison.Ordinal)) return "The server is shutting down; the request was not admitted.";
                    if (String.Equals(admission.Reason, "service_rejected", StringComparison.Ordinal) || String.Equals(admission.Reason, "internal_error", StringComparison.Ordinal))
                    {
                        return "The QoS queue could not hold the request; it was not admitted.";
                    }

                    return "The QoS queue is full; the request was not admitted.";
            }
        }

        private async Task<RoutingExecutionResult> EvaluateRoutingAsync(
            VirtualModelRunner vmr,
            UrlContext urlContext,
            RequestContext requestContext,
            CancellationToken cancellationToken,
            ICollection<string> excludedEndpointIds = null)
        {
            using (Activity routingActivity = ConductorTelemetry.RoutingSource.StartActivity("routing.evaluate", ActivityKind.Internal))
            {
                RoutingExecutionResult result = await _RoutingDecisionService.EvaluateAsync(vmr, urlContext, requestContext, true, cancellationToken, excludedEndpointIds).ConfigureAwait(false);
                if (routingActivity != null)
                {
                    bool routed = IsRouted(result);
                    routingActivity.SetTag("conductor.outcome", routed ? "Routed" : "Denied");
                    if (result?.Endpoint != null) routingActivity.SetTag("conductor.endpoint_id", result.Endpoint.Id);
                    if (!routed && result?.Decision != null) routingActivity.SetTag("conductor.denial_reason", result.Decision.DenialReasonCode);
                }

                return result;
            }
        }

        private static bool IsRetryableRequest(UrlContext urlContext)
        {
            // Only classified request types whose repetition has no lasting side effect are retried. Model management
            // (pull, delete) and unclassified passthrough requests are never retried.
            if (urlContext == null || urlContext.IsModelManagementRequest) return false;
            return urlContext.IsCompletionsRequest
                || urlContext.IsEmbeddingsRequest
                || urlContext.IsDecisionRequest
                || urlContext.IsModelListingRequest
                || urlContext.IsTokenCountRequest;
        }

        private static bool IsRetryableResponse(HttpResponseMessage response, RetrySettings settings)
        {
            if (response == null || settings == null) return false;
            if (!settings.IsRetryableStatusCode((int)response.StatusCode)) return false;

            // Anthropic (and some other providers) say explicitly when a retry cannot help.
            if (response.Headers.TryGetValues("x-should-retry", out IEnumerable<string> values))
            {
                foreach (string value in values)
                {
                    if (String.Equals(value?.Trim(), "false", StringComparison.OrdinalIgnoreCase)) return false;
                }
            }

            return true;
        }

        private static void ApplyAttemptCount(HttpContextBase ctx, RoutingDecision decision, int attempt)
        {
            if (decision != null) decision.AttemptCount = attempt;
            if (attempt > 1 && String.IsNullOrEmpty(ctx.Response.Headers.Get(ConductorConstants.HeaderAttemptCount)))
            {
                ctx.Response.Headers.Add(ConductorConstants.HeaderAttemptCount, attempt.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        private void RecordFailedAttempt(
            VirtualModelRunner vmr,
            ModelRunnerEndpoint endpoint,
            HttpResponseMessage response,
            Exception failure,
            string retryReason,
            Stopwatch stopwatch,
            RequestAnalyticsCapture analyticsCapture)
        {
            Logging.Warn(_Header + "attempt on endpoint " + endpoint.Id + " failed (" + retryReason + "); retrying on another endpoint");
            if (_RuntimeStatsService == null) return;

            double upstreamElapsedMs = GetUpstreamElapsedMs(stopwatch, analyticsCapture);
            if (failure != null)
            {
                _RuntimeStatsService.RecordFailure(vmr, endpoint, MapRuntimeErrorCode(failure), upstreamElapsedMs, vmr.AdaptiveLoadBalancing);
            }
            else if (response != null)
            {
                _RuntimeStatsService.RecordCompletion(
                    vmr,
                    endpoint,
                    (int)response.StatusCode,
                    upstreamElapsedMs,
                    null,
                    vmr.AdaptiveLoadBalancing,
                    response.Headers,
                    response.Content?.Headers);
            }
        }

        private static double GetUpstreamElapsedMs(Stopwatch stopwatch, RequestAnalyticsCapture analyticsCapture)
        {
            // Measured from when the request was sent upstream, so Conductor's own QoS and slot waits are not charged
            // to the endpoint.
            int upstreamStartMs = analyticsCapture?.UpstreamStartOffsetMs ?? 0;
            return Math.Max(0, stopwatch.Elapsed.TotalMilliseconds - upstreamStartMs);
        }

        private static bool IsTokenStream(HttpResponseMessage response)
        {
            // Only true token streams measure time to first token. A non-streaming response, even one sent with chunked
            // transfer encoding, delivers its first byte only after generation ends.
            string contentType = response?.Content?.Headers?.ContentType?.MediaType;
            if (String.IsNullOrEmpty(contentType)) return false;
            return contentType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase)
                || contentType.Equals("application/x-ndjson", StringComparison.OrdinalIgnoreCase)
                || contentType.Equals("application/stream+json", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRouted(RoutingExecutionResult result)
        {
            return result?.Decision != null && result.Decision.Success && result.Endpoint != null;
        }

        private static bool IsCapacityDenial(RoutingExecutionResult result)
        {
            return result?.Decision != null
                && !result.Decision.Success
                && String.Equals(result.Decision.DenialReasonCode, "AllEndpointsAtCapacity", StringComparison.Ordinal);
        }

        private static int GetEndpointSlotWaitRemainingMs(Services.QosAdmissionResult admission)
        {
            if (admission == null) return 0;
            if (!admission.DeadlineUtc.HasValue) return Int32.MaxValue;
            double remaining = (admission.DeadlineUtc.Value - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0) return 0;
            return remaining >= Int32.MaxValue ? Int32.MaxValue : (int)Math.Ceiling(remaining);
        }

        private static void ApplyEndpointAtCapacityDenial(RoutingExecutionResult routingResult)
        {
            RoutingDecision decision = routingResult?.Decision;
            if (decision == null) return;

            decision.Success = false;
            decision.OutcomeCode = "Denied";
            decision.HttpStatusCode = 429;
            decision.DenialReasonCode = "EndpointAtCapacity";
            decision.DenialReason = "No endpoint slot became free before the request's admission deadline.";
            decision.Message = decision.DenialReason;
        }

        private static void ApplyQosDenial(RoutingDecision decision, Services.QosAdmissionResult admission, string message)
        {
            if (decision == null || admission == null) return;

            decision.Success = false;
            decision.OutcomeCode = "Denied";
            decision.HttpStatusCode = admission.StatusCode;
            decision.DenialReasonCode = "Qos" + admission.Outcome;
            decision.DenialReason = message;
            decision.Message = message;
            AddTimelineStage(decision, "QosAdmission", "QoS Admission", admission.Outcome.ToString(),
                message + " Class '" + (admission.ClassKey ?? "default") + "', reason '" + (admission.Reason ?? String.Empty) + "', waited " + admission.WaitMs.ToString("F0") + " ms.");
        }

        private static void AddTimelineStage(RoutingDecision decision, string code, string title, string outcome, string message)
        {
            if (decision == null) return;
            decision.Timeline.Add(new RoutingDecisionStage
            {
                Code = code,
                Title = title,
                Outcome = outcome,
                Message = message
            });
        }

        private async Task DenyWithRoutingDecisionAsync(
            HttpContextBase ctx,
            VirtualModelRunner vmr,
            RoutingExecutionResult routingResult,
            ModelRunnerEndpoint historyEndpoint,
            RequestHistoryDetail historyDetail,
            Stopwatch stopwatch,
            RequestAnalyticsCapture analyticsCapture,
            CancellationToken cancellationToken)
        {
            analyticsCapture.ErrorType = routingResult?.Decision?.DenialReasonCode ?? "RoutingDenied";
            analyticsCapture.ErrorMessage = routingResult?.Decision?.DenialReason;
            await SendRoutingDecisionResponse(ctx, vmr, routingResult?.Decision).ConfigureAwait(false);
            await RecordDenialAsync(historyDetail, routingResult, historyEndpoint, routingResult?.Decision?.HttpStatusCode ?? 502, stopwatch, analyticsCapture, cancellationToken).ConfigureAwait(false);
        }

        private async Task RecordDenialAsync(
            RequestHistoryDetail historyDetail,
            RoutingExecutionResult routingResult,
            ModelRunnerEndpoint historyEndpoint,
            int statusCode,
            Stopwatch stopwatch,
            RequestAnalyticsCapture analyticsCapture,
            CancellationToken cancellationToken)
        {
            if (historyDetail == null || _RequestHistoryService == null) return;

            await _RequestHistoryService.UpdateWithResponseAsync(
                historyDetail,
                routingResult?.Decision,
                historyEndpoint,
                routingResult?.ModelDefinition,
                routingResult?.ModelConfiguration,
                statusCode,
                null,
                null,
                stopwatch,
                cancellationToken,
                null,
                analyticsCapture).ConfigureAwait(false);
        }

        private string BuildTargetUrl(ModelRunnerEndpoint endpoint, UrlContext urlContext)
        {
            string scheme = endpoint.UseSsl ? "https" : "http";
            string baseUrl = scheme + "://" + endpoint.Hostname + ":" + endpoint.Port;

            // For Gemini endpoints, replace the ?key= query parameter (which holds the
            // Conductor credential) with the endpoint's own upstream API key.
            string endpointApiKey = endpoint.ApiType == ApiTypeEnum.Gemini ? endpoint.ApiKey : null;
            return urlContext.BuildTargetUrl(baseUrl, endpointApiKey);
        }

        private async Task<HttpResponseMessage> ForwardRequestAsync(
            HttpContextBase ctx,
            string targetUrl,
            VirtualModelRunner vmr,
            ModelRunnerEndpoint endpoint,
            byte[] requestBody,
            CancellationToken cancellationToken)
        {
            Logging.Info(
                _Header + "forwarding " + ctx.Request.Method + " to " + targetUrl
                + " endpoint " + endpoint.Id
                + " (body: " + (requestBody != null ? requestBody.Length.ToString() : "null") + " bytes)");

            HttpRequestMessage request = new HttpRequestMessage();
            request.RequestUri = new Uri(targetUrl);

            // Set HTTP method
            switch (ctx.Request.Method)
            {
                case HttpMethod.GET:
                    request.Method = System.Net.Http.HttpMethod.Get;
                    break;
                case HttpMethod.POST:
                    request.Method = System.Net.Http.HttpMethod.Post;
                    break;
                case HttpMethod.PUT:
                    request.Method = System.Net.Http.HttpMethod.Put;
                    break;
                case HttpMethod.DELETE:
                    request.Method = System.Net.Http.HttpMethod.Delete;
                    break;
                default:
                    request.Method = System.Net.Http.HttpMethod.Get;
                    break;
            }

            // Set request body
            if (requestBody != null && requestBody.Length > 0)
            {
                request.Content = new ByteArrayContent(requestBody);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            }

            // Add the endpoint's upstream credential and per-family headers. Inbound credentials (authorization, x-api-key,
            // anthropic-api-key) are never copied upstream for any family.
            string anthropicVersion = UpstreamAuthHeaders.Apply(request, endpoint, _AnthropicSettings, name => ctx.Request.Headers.Get(name));
            if (anthropicVersion != null)
            {
                Activity.Current?.SetTag(ConductorTelemetry.AttributeAnthropicVersion, anthropicVersion);
            }

            if (endpoint.ApiType == ApiTypeEnum.Anthropic)
            {
                foreach (string headerName in _AnthropicSettings.ForwardedRequestHeaders)
                {
                    if (String.IsNullOrWhiteSpace(headerName)) continue;
                    if (_NeverForwardedRequestHeaders.Contains(headerName)) continue;
                    if (String.Equals(headerName, "anthropic-version", StringComparison.OrdinalIgnoreCase)) continue;
                    string headerValue = ctx.Request.Headers.Get(headerName);
                    if (String.IsNullOrEmpty(headerValue)) continue;
                    request.Headers.TryAddWithoutValidation(headerName, headerValue);
                }
            }

            // Forward relevant headers
            string contentType = ctx.Request.Headers.Get("Content-Type");
            if (!String.IsNullOrEmpty(contentType) && request.Content != null)
            {
                request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            }

            // Add proxy headers
            string clientIp = ctx.Request.Source.IpAddress;
            string existingForwardedFor = ctx.Request.Headers.Get(ConductorConstants.HeaderXForwardedFor);
            if (!String.IsNullOrEmpty(existingForwardedFor))
            {
                request.Headers.TryAddWithoutValidation(ConductorConstants.HeaderXForwardedFor, existingForwardedFor + ", " + clientIp);
            }
            else
            {
                request.Headers.TryAddWithoutValidation(ConductorConstants.HeaderXForwardedFor, clientIp);
            }

            string host = ctx.Request.Headers.Get("Host");
            if (!String.IsNullOrEmpty(host))
            {
                request.Headers.TryAddWithoutValidation(ConductorConstants.HeaderXForwardedHost, host);
            }

            string proto = !String.IsNullOrEmpty(ctx.Request.Url.Scheme)
                ? ctx.Request.Url.Scheme
                : "http";
            request.Headers.TryAddWithoutValidation(ConductorConstants.HeaderXForwardedProto, proto);

            EffectiveRequestTimeout effectiveTimeout = EffectiveRequestTimeout.Resolve(vmr, endpoint);

            HttpClient httpClient = ProxyHttpClientCache.GetHttpClient(endpoint);

            // The timeout bounds time to first byte only: SendAsync returns once response headers arrive
            // (ResponseHeadersRead), and the body then streams without a deadline.
            using (CancellationTokenSource timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(effectiveTimeout.TimeoutMs)))
            using (CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token))
            using (Activity forwardActivity = ConductorTelemetry.InferenceSource.StartActivity("inference.forward", ActivityKind.Client))
            {
                if (forwardActivity != null)
                {
                    forwardActivity.SetTag("http.request.method", request.Method.Method);
                    forwardActivity.SetTag("server.address", endpoint.Hostname);
                    forwardActivity.SetTag("server.port", endpoint.Port);
                    forwardActivity.SetTag("conductor.endpoint_id", endpoint.Id);
                }

                try
                {
                    // Use ResponseHeadersRead to enable streaming - we get the response as soon as headers arrive
                    // rather than waiting for the entire response body
                    HttpResponseMessage response = await httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        linkedCts.Token).ConfigureAwait(false);

                    if (forwardActivity != null)
                    {
                        forwardActivity.SetTag("http.response.status_code", (int)response.StatusCode);
                        if ((int)response.StatusCode >= 500) forwardActivity.SetStatus(ActivityStatusCode.Error);
                        else forwardActivity.SetStatus(ActivityStatusCode.Ok);
                    }

                    return response;
                }
                catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // Conductor's own deadline fired, not a client disconnect: report it as such.
                    UpstreamTimeoutException timeoutEx = new UpstreamTimeoutException(effectiveTimeout, ex);
                    if (forwardActivity != null)
                    {
                        forwardActivity.SetTag("exception.type", typeof(UpstreamTimeoutException).FullName);
                        forwardActivity.SetStatus(ActivityStatusCode.Error, timeoutEx.Message);
                    }
                    request.Dispose();
                    throw timeoutEx;
                }
                catch (Exception ex)
                {
                    if (forwardActivity != null)
                    {
                        forwardActivity.SetTag("exception.type", ex.GetType().FullName);
                        forwardActivity.SetStatus(ActivityStatusCode.Error, ex.Message);
                    }
                    request.Dispose();
                    throw;
                }
            }
        }

        private async Task SendProxyResponse(
            HttpContextBase ctx,
            HttpResponseMessage response,
            VirtualModelRunner vmr,
            RoutingExecutionResult routingResult,
            RequestContext requestContext,
            RequestHistoryDetail historyDetail,
            Stopwatch stopwatch,
            RequestAnalyticsCapture analyticsCapture,
            Action runtimeStatsCompletionRecorded,
            CancellationToken cancellationToken)
        {
            RoutingDecision decision = routingResult?.Decision ?? new RoutingDecision();
            ModelRunnerEndpoint endpoint = routingResult?.Endpoint;
            ModelDefinition modelDefinition = routingResult?.ModelDefinition;
            ModelConfiguration modelConfiguration = routingResult?.ModelConfiguration;

            ctx.Response.StatusCode = (int)response.StatusCode;

            // Add Conductor identification headers
            if (!String.IsNullOrEmpty(vmr?.Id))
            {
                ctx.Response.Headers.Add(ConductorConstants.HeaderVmrId, vmr.Id);
            }

            if (!String.IsNullOrEmpty(endpoint?.Id))
            {
                ctx.Response.Headers.Add(ConductorConstants.HeaderEndpointId, endpoint.Id);
            }

            if (!String.IsNullOrEmpty(routingResult?.EffectiveModel))
            {
                ctx.Response.Headers.Add(ConductorConstants.HeaderModelName, routingResult.EffectiveModel);
            }

            // Add session affinity header
            ctx.Response.Headers.Add(ConductorConstants.HeaderSessionPinned, decision.SessionPinUsed ? "true" : "false");

            // Copy allowlisted upstream response headers (Anthropic request-id, retry-after, rate-limit headers).
            CopyAllowlistedResponseHeaders(ctx, response, endpoint);

            // Copy content type
            if (response.Content?.Headers?.ContentType != null)
            {
                ctx.Response.ContentType = response.Content.Headers.ContentType.ToString();
            }

            // Determine if this is a streaming response
            bool isStreaming = IsStreamingResponse(response);
            string responseBodyString = null;
            int? firstTokenTimeMs = null;

            // Set transfer type indicators on history detail
            if (historyDetail != null)
            {
                // Request transfer type
                if (requestContext != null && requestContext.IsChunkedRequest)
                {
                    historyDetail.RequestTransferType = TransferTypeEnum.Chunked;
                }

                // Response transfer type
                string responseContentType = response.Content?.Headers?.ContentType?.MediaType;
                if (!String.IsNullOrEmpty(responseContentType) &&
                    responseContentType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    historyDetail.ResponseTransferType = TransferTypeEnum.ServerSentEvents;
                }
                else if (response.Headers.TransferEncodingChunked == true ||
                    (!String.IsNullOrEmpty(responseContentType) &&
                     (responseContentType.Equals("application/x-ndjson", StringComparison.OrdinalIgnoreCase) ||
                      responseContentType.Equals("application/stream+json", StringComparison.OrdinalIgnoreCase))))
                {
                    historyDetail.ResponseTransferType = TransferTypeEnum.Chunked;
                }
            }

            if (isStreaming)
            {
                if (analyticsCapture != null)
                {
                    analyticsCapture.IsStreaming = true;
                }

                // Capture streaming body when request history is enabled
                StringBuilder streamBody = null;
                int maxCaptureBytes = 0;
                if (historyDetail != null && _RequestHistoryService != null)
                {
                    maxCaptureBytes = _RequestHistoryService.MaxResponseBodyBytes;
                    streamBody = new StringBuilder(Math.Min(maxCaptureBytes, 65536));
                }

                firstTokenTimeMs = await SendStreamingResponseAsync(ctx, response, maxCaptureBytes, streamBody, stopwatch, analyticsCapture, cancellationToken).ConfigureAwait(false);
                responseBodyString = streamBody != null ? streamBody.ToString() : null;
            }
            else
            {
                // Standard response - read entire body and send
                byte[] responseBody = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                responseBody = await ApplyModelAccessListModelsResponseFilterAsync(
                    response,
                    vmr,
                    routingResult,
                    requestContext,
                    responseBody,
                    cancellationToken).ConfigureAwait(false);
                if (analyticsCapture != null)
                {
                    analyticsCapture.IsStreaming = false;
                    analyticsCapture.ResponseBytes = responseBody?.LongLength;
                }

                responseBodyString = responseBody != null ? Encoding.UTF8.GetString(responseBody) : null;
                if ((int)response.StatusCode >= 500 && RunnerErrorClassifier.IsRunnerLoadTimeout(responseBodyString))
                {
                    // The runner, not Conductor, gave up loading the model. Pass its body through unchanged and
                    // label the outcome so clients and request history can tell it apart from other upstream errors.
                    ctx.Response.Headers.Add(ConductorConstants.HeaderErrorCode, _RunnerLoadTimeoutErrorCode);
                    if (analyticsCapture != null)
                    {
                        analyticsCapture.ErrorType = _RunnerLoadTimeoutErrorCode;
                        analyticsCapture.ErrorMessage = RunnerErrorClassifier.RunnerLoadTimeoutHint;
                    }

                    Logging.Warn(_Header + "endpoint " + (endpoint?.Name ?? "unknown") + " reported a model load timeout: "
                        + RunnerErrorClassifier.RunnerLoadTimeoutHint);
                }

                await ctx.Response.Send(responseBody).ConfigureAwait(false);
            }

            if (_RuntimeStatsService != null && vmr != null && endpoint != null)
            {
                // Runtime stats judge the endpoint, so both values are measured from when the request was sent upstream,
                // and time to first token is recorded only for token streams.
                int upstreamStartMs = analyticsCapture?.UpstreamStartOffsetMs ?? 0;
                int? upstreamFirstTokenMs = (isStreaming && firstTokenTimeMs.HasValue && IsTokenStream(response))
                    ? Math.Max(0, firstTokenTimeMs.Value - upstreamStartMs)
                    : (int?)null;
                _RuntimeStatsService.RecordCompletion(
                    vmr,
                    endpoint,
                    (int)response.StatusCode,
                    GetUpstreamElapsedMs(stopwatch, analyticsCapture),
                    upstreamFirstTokenMs,
                    vmr.AdaptiveLoadBalancing,
                    response.Headers,
                    response.Content?.Headers);
                runtimeStatsCompletionRecorded?.Invoke();
            }

            // Update request history with response
            if (historyDetail != null && _RequestHistoryService != null)
            {
                Dictionary<string, string> responseHeaders = GetResponseHeaders(response);

                await _RequestHistoryService.UpdateWithResponseAsync(
                    historyDetail,
                    decision,
                    endpoint,
                    modelDefinition,
                    modelConfiguration,
                    (int)response.StatusCode,
                    responseHeaders,
                    responseBodyString,
                    stopwatch,
                    cancellationToken,
                    firstTokenTimeMs,
                    analyticsCapture).ConfigureAwait(false);
            }

            if (_Metrics != null && vmr != null)
            {
                _Metrics.RecordRequestCompletion(
                    vmr.TenantId,
                    vmr.Id,
                    vmr.Name,
                    ApiFamilyResolver.Resolve(requestContext.RequestType),
                    stopwatch.Elapsed.TotalMilliseconds,
                    firstTokenTimeMs);
            }

            // Emit OpenTelemetry inference metrics and annotate the active proxy span.
            string apiFamily = ApiFamilyResolver.Resolve(requestContext != null ? requestContext.RequestType : RequestTypeEnum.Unknown);
            string vmrTag = vmr != null ? vmr.Name : "unknown";
            int statusCode = (int)response.StatusCode;
            TagList inferenceTags = new TagList
            {
                { ConductorTelemetry.TagApiFamily, apiFamily },
                { ConductorTelemetry.TagVmr, vmrTag },
                { ConductorTelemetry.TagHttpStatus, statusCode },
                { ConductorTelemetry.TagStreaming, isStreaming ? "true" : "false" }
            };

            ConductorTelemetry.InferenceRequests.Add(1, inferenceTags);
            ConductorTelemetry.InferenceRequestDuration.Record(stopwatch.Elapsed.TotalSeconds, inferenceTags);
            if (firstTokenTimeMs.HasValue)
            {
                ConductorTelemetry.InferenceFirstTokenDuration.Record(firstTokenTimeMs.Value / 1000.0, inferenceTags);
            }

            Activity activeSpan = Activity.Current;
            if (activeSpan != null)
            {
                activeSpan.SetTag("http.response.status_code", statusCode);
                activeSpan.SetTag("conductor.streaming", isStreaming);
                if (statusCode >= 500) activeSpan.SetStatus(ActivityStatusCode.Error);
                else activeSpan.SetStatus(ActivityStatusCode.Ok);
            }
        }

        private static string MapRuntimeErrorCode(Exception ex)
        {
            if (ex == null)
            {
                return "UpstreamFailure";
            }

            if (ex is UpstreamTimeoutException || ex is TaskCanceledException || ex is OperationCanceledException)
            {
                return "Timeout";
            }

            if (ex is HttpRequestException)
            {
                return "ConnectionFailure";
            }

            return ex.GetType().Name;
        }

        private async Task<byte[]> ApplyModelAccessListModelsResponseFilterAsync(
            HttpResponseMessage response,
            VirtualModelRunner vmr,
            RoutingExecutionResult routingResult,
            RequestContext requestContext,
            byte[] responseBody,
            CancellationToken cancellationToken)
        {
            if (_ModelAccessListModelsResponseFilter == null || response == null || !response.IsSuccessStatusCode)
            {
                return responseBody;
            }

            return await _ModelAccessListModelsResponseFilter.ApplyAsync(
                vmr,
                routingResult,
                requestContext,
                responseBody,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Determines if the response should be streamed based on content type and transfer encoding.
        /// </summary>
        /// <param name="response">The HTTP response message.</param>
        /// <returns>True if the response should be streamed, false otherwise.</returns>
        private bool IsStreamingResponse(HttpResponseMessage response)
        {
            // Check for Server-Sent Events content type
            string contentType = response.Content?.Headers?.ContentType?.MediaType;
            if (!String.IsNullOrEmpty(contentType))
            {
                if (contentType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // Check for chunked transfer encoding
            if (response.Headers.TransferEncodingChunked == true)
            {
                return true;
            }

            // Check for streaming indicators in Content-Type (e.g., application/x-ndjson for streaming JSON)
            if (!String.IsNullOrEmpty(contentType))
            {
                if (contentType.Equals("application/x-ndjson", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Equals("application/stream+json", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Streams the response body to the client chunk by chunk.
        /// Supports SSE (Server-Sent Events), chunked transfer encoding, and other streaming formats.
        /// </summary>
        /// <param name="ctx">The HTTP context.</param>
        /// <param name="response">The upstream HTTP response.</param>
        /// <param name="maxCaptureBytes">Maximum number of bytes to capture for request history. Zero disables capture.</param>
        /// <param name="capturedBody">StringBuilder to accumulate the captured body text. May be null to skip capture.</param>
        /// <param name="stopwatch">Stopwatch started at request beginning.</param>
        /// <param name="analyticsCapture">Captured proxy-stage timings and transfer sizes.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        private async Task<int?> SendStreamingResponseAsync(
            HttpContextBase ctx,
            HttpResponseMessage response,
            int maxCaptureBytes,
            StringBuilder capturedBody,
            Stopwatch stopwatch,
            RequestAnalyticsCapture analyticsCapture,
            CancellationToken cancellationToken)
        {
            // For SSE, set appropriate headers
            string contentType = response.Content?.Headers?.ContentType?.MediaType;
            if (!String.IsNullOrEmpty(contentType) && contentType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                // Ensure Cache-Control is set for SSE. Do not advertise keep-alive: the web server closes the
                // connection after a chunked response, and a proxy that pools the connection on the strength of
                // that header fails the next request it sends on it.
                ctx.Response.Headers.Add("Cache-Control", "no-cache");
            }

            // Use chunked transfer encoding for the client response
            ctx.Response.ChunkedTransfer = true;

            // Get the response stream for reading
            using (Stream responseStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            {
                byte[] buffer = new byte[StreamingBufferSize];
                int bytesRead;
                int? firstTokenTimeMs = null;
                long totalBytes = 0;
                int chunkCount = 0;

                while ((bytesRead = await responseStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalBytes += bytesRead;
                    chunkCount++;

                    if (!firstTokenTimeMs.HasValue)
                    {
                        firstTokenTimeMs = (int)stopwatch.ElapsedMilliseconds;
                    }

                    // Send this chunk to the client
                    byte[] chunk = new byte[bytesRead];
                    Buffer.BlockCopy(buffer, 0, chunk, 0, bytesRead);

                    // Capture streaming body for request history
                    if (capturedBody != null && capturedBody.Length < maxCaptureBytes)
                    {
                        string chunkText = Encoding.UTF8.GetString(chunk);
                        int remaining = maxCaptureBytes - capturedBody.Length;
                        capturedBody.Append(remaining >= chunkText.Length
                            ? chunkText
                            : chunkText.Substring(0, remaining));
                    }

                    // SendChunk(data, isFinal, cancellationToken) - send non-final chunk
                    bool success = await ctx.Response.SendChunk(chunk, false, cancellationToken).ConfigureAwait(false);
                    if (!success)
                    {
                        // Client disconnected or write failed
                        Logging.Debug(_Header + "client disconnected during streaming");
                        break;
                    }
                }

                if (analyticsCapture != null)
                {
                    analyticsCapture.ResponseBytes = totalBytes;
                    analyticsCapture.StreamingChunkCount = chunkCount;
                }

                // Send final empty chunk to signal end of stream
                await ctx.Response.SendChunk(Array.Empty<byte>(), true, cancellationToken).ConfigureAwait(false);

                return firstTokenTimeMs ?? (int)stopwatch.ElapsedMilliseconds;
            }
        }

        private async Task SendErrorResponse(HttpContextBase ctx, Conductor.Core.Models.ApiErrorResponse error, VirtualModelRunner vmr, string reasonCode = null)
        {
            ctx.Response.StatusCode = error.StatusCode;
            ctx.Response.ContentType = "application/json";

            // The X-Conductor-Error-Code header carries Conductor's own reason code on every API family, so clients can
            // tell, for example, ModelDoesNotSupportDecisions apart from other 404s without reading request history.
            string code = reasonCode ?? error.Code;
            if (!String.IsNullOrEmpty(code) && String.IsNullOrEmpty(ctx.Response.Headers.Get(ConductorConstants.HeaderErrorCode)))
            {
                ctx.Response.Headers.Add(ConductorConstants.HeaderErrorCode, code);
            }

            string json;
            if (vmr != null && vmr.ApiType == ApiTypeEnum.Anthropic)
            {
                // Errors Conductor generates on Anthropic runners use the Anthropic error shape so Anthropic SDKs can parse them.
                json = Serializer.SerializeJson(AnthropicErrorMapper.Build(error, reasonCode), false);
            }
            else
            {
                json = Serializer.SerializeJson(error, true);
            }

            await ctx.Response.Send(json).ConfigureAwait(false);
        }

        private async Task SendBadGateway(HttpContextBase ctx, VirtualModelRunner vmr, string message, string reasonCode = null)
        {
            await SendErrorResponse(ctx, Conductor.Core.Models.ApiErrorResponse.BadGateway(message), vmr, reasonCode).ConfigureAwait(false);
        }

        private async Task SendForbidden(HttpContextBase ctx, VirtualModelRunner vmr, string message, string reasonCode = null)
        {
            await SendErrorResponse(ctx, Conductor.Core.Models.ApiErrorResponse.Forbidden(message), vmr, reasonCode).ConfigureAwait(false);
        }

        private async Task SendNotFound(HttpContextBase ctx, VirtualModelRunner vmr, string message = null, string reasonCode = null)
        {
            Conductor.Core.Models.ApiErrorResponse error = message != null
                ? Conductor.Core.Models.ApiErrorResponse.NotFound(message)
                : Conductor.Core.Models.ApiErrorResponse.NotFound();
            await SendErrorResponse(ctx, error, vmr, reasonCode).ConfigureAwait(false);
        }

        private async Task SendTooManyRequests(HttpContextBase ctx, VirtualModelRunner vmr, string message, string reasonCode = null)
        {
            await SendErrorResponse(ctx, Conductor.Core.Models.ApiErrorResponse.TooManyRequests(message), vmr, reasonCode).ConfigureAwait(false);
        }

        private void CopyAllowlistedResponseHeaders(HttpContextBase ctx, HttpResponseMessage response, ModelRunnerEndpoint endpoint)
        {
            if (endpoint == null || endpoint.ApiType != ApiTypeEnum.Anthropic || response == null) return;

            try
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
                {
                    if (!IsAllowlistedResponseHeader(header.Key)) continue;
                    ctx.Response.Headers.Add(header.Key, String.Join(", ", header.Value));
                }
            }
            catch (Exception ex)
            {
                Logging.Warn(_Header + "failed to copy upstream response headers: " + ex.Message);
            }
        }

        private bool IsAllowlistedResponseHeader(string headerName)
        {
            if (String.IsNullOrEmpty(headerName)) return false;

            foreach (string allowed in _AnthropicSettings.ForwardedResponseHeaders)
            {
                if (String.Equals(allowed, headerName, StringComparison.OrdinalIgnoreCase)) return true;
            }

            foreach (string prefix in _AnthropicSettings.ForwardedResponseHeaderPrefixes)
            {
                if (!String.IsNullOrEmpty(prefix) && headerName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private string ValidateDecisionRequest(byte[] body, out int questionCount)
        {
            questionCount = 0;
            if (body == null || body.Length < 1) return "The decision request body is required.";

            try
            {
                using (System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(body))
                {
                    if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                    {
                        return "The decision request body must be a JSON object.";
                    }

                    if (document.RootElement.TryGetProperty("questions", out System.Text.Json.JsonElement questions)
                        && questions.ValueKind != System.Text.Json.JsonValueKind.Object
                        && questions.ValueKind != System.Text.Json.JsonValueKind.Null)
                    {
                        return "'questions' must be an object keyed by question id, for example {\"q1\":{\"type\":\"noul\",\"instructions\":\"...\"}}.";
                    }
                }
            }
            catch (System.Text.Json.JsonException)
            {
                return "The decision request body is not valid JSON.";
            }

            Conductor.Core.ThirdParty.TypeSafe.Models.TypeSafeDecisionRequest parsed;
            try
            {
                parsed = System.Text.Json.JsonSerializer.Deserialize<Conductor.Core.ThirdParty.TypeSafe.Models.TypeSafeDecisionRequest>(body);
            }
            catch (System.Text.Json.JsonException ex)
            {
                return "The decision request body does not match the System One request shape: " + (ex.Path != null ? "the value at '" + ex.Path + "' has the wrong type." : "a field has the wrong type.");
            }

            questionCount = parsed?.Questions?.Count ?? 0;
            if (questionCount < 1) return "The decision request must include at least one question in 'questions'.";
            if (questionCount > _TypeSafeSettings.MaxQuestionsPerRequest)
            {
                return "The decision request has " + questionCount + " questions; the maximum is " + _TypeSafeSettings.MaxQuestionsPerRequest + ".";
            }

            return null;
        }

        /// <summary>
        /// Determine whether a request is a health probe: a GET or HEAD on a virtual model runner base URL
        /// (for example /v1.0/api/{vmr}/ or /v1.0/api/{vmr}). Health probes are answered without authentication.
        /// </summary>
        /// <param name="method">HTTP method.</param>
        /// <param name="urlContext">Parsed URL. Null returns false.</param>
        /// <returns>True when the request is a health probe.</returns>
        internal static bool IsHealthProbe(HttpMethod method, UrlContext urlContext)
        {
            if (method != HttpMethod.GET && method != HttpMethod.HEAD) return false;
            if (urlContext == null || !urlContext.IsValidVmrRequest) return false;
            return String.IsNullOrEmpty(urlContext.RelativePath) || urlContext.RelativePath == "/";
        }

        private async Task SendHealthProbeResponseAsync(HttpContextBase ctx, VirtualModelRunner vmr, CancellationToken cancellationToken)
        {
            bool healthy = _RoutingDecisionService != null
                && await _RoutingDecisionService.HasAvailableEndpointAsync(vmr, cancellationToken).ConfigureAwait(false);

            if (healthy)
            {
                ctx.Response.StatusCode = 204;
                await ctx.Response.Send(cancellationToken).ConfigureAwait(false);
                return;
            }

            if (ctx.Request.Method == HttpMethod.HEAD)
            {
                ctx.Response.StatusCode = 503;
                await ctx.Response.Send(cancellationToken).ConfigureAwait(false);
                return;
            }

            await SendErrorResponse(ctx, Conductor.Core.Models.ApiErrorResponse.ServiceUnavailable(
                "No healthy endpoint is available for virtual model runner '" + vmr.Name + "'."), vmr, "NoHealthyEndpoint").ConfigureAwait(false);
        }

        private async Task SendUnauthorized(HttpContextBase ctx, VirtualModelRunner vmr, string message, string reasonCode = null)
        {
            await SendErrorResponse(ctx, Conductor.Core.Models.ApiErrorResponse.Unauthorized(message), vmr, reasonCode).ConfigureAwait(false);
        }

        private async Task<bool> AuthenticateProxyForModelAccessAsync(HttpContextBase ctx, VirtualModelRunner vmr, CancellationToken cancellationToken)
        {
            if (_ModelAccessControlSettings == null
                || !_ModelAccessControlSettings.Enabled
                || _ModelAccessControlSettings.Mode == ModelAccessEnforcementModeEnum.Disabled)
            {
                return await TryPopulateProxyIdentityAsync(ctx, vmr, cancellationToken).ConfigureAwait(false);
            }

            bool requireCredential = _ModelAccessControlSettings.RequireCredentialForProxy;
            bool acceptApiKeyHeader = vmr.ApiType == ApiTypeEnum.Anthropic;
            bool credentialPresented = HasProxyCredential(ctx, acceptApiKeyHeader);
            if (!requireCredential && !credentialPresented)
            {
                return true;
            }

            AuthenticationResult authResult = await AuthService.AuthenticateAsync(ctx, acceptApiKeyHeader, cancellationToken).ConfigureAwait(false);
            if (!authResult.IsAuthenticated)
            {
                if (requireCredential)
                {
                    AuditModelAccessAuthenticationFailure(ctx, vmr, "AuthenticationFailed");
                    await SendUnauthorized(ctx, vmr, authResult.ErrorMessage ?? "Proxy credential authentication failed.", "AuthenticationFailed").ConfigureAwait(false);
                    return false;
                }

                return true;
            }

            if (requireCredential && authResult.Credential == null)
            {
                AuditModelAccessAuthenticationFailure(ctx, vmr, "CredentialMissing");
                await SendUnauthorized(ctx, vmr, "A valid API credential is required for proxy model access.", "CredentialMissing").ConfigureAwait(false);
                return false;
            }

            if (!String.Equals(authResult.Tenant?.Id, vmr.TenantId, StringComparison.Ordinal))
            {
                AuditModelAccessAuthenticationFailure(ctx, vmr, "CredentialTenantMismatch");
                await SendForbidden(ctx, vmr, "The proxy credential belongs to a different tenant than this virtual model runner.", "CredentialTenantMismatch").ConfigureAwait(false);
                return false;
            }

            ctx.Metadata = authResult;
            return true;
        }

        // Resolve the caller identity when model access control is disabled. A tenant credential (including a global admin
        // user's credential) may only use virtual model runners in its own tenant: any other tenant is answered with 403
        // CredentialTenantMismatch, regardless of model access settings. System administrator API keys carry no tenant and
        // are not subject to the check.
        private async Task<bool> TryPopulateProxyIdentityAsync(HttpContextBase ctx, VirtualModelRunner vmr, CancellationToken cancellationToken)
        {
            AuthenticationResult authResult = ctx.Metadata as AuthenticationResult;
            bool acceptApiKeyHeader = vmr.ApiType == ApiTypeEnum.Anthropic;
            if ((authResult == null || !authResult.IsAuthenticated) && HasProxyCredential(ctx, acceptApiKeyHeader))
            {
                AuthenticationResult resolved = await AuthService.AuthenticateAsync(ctx, acceptApiKeyHeader, cancellationToken).ConfigureAwait(false);
                if (resolved != null && resolved.IsAuthenticated) authResult = resolved;
            }

            if (authResult == null || !authResult.IsAuthenticated)
            {
                return true;
            }

            if (!String.Equals(authResult.Tenant?.Id, vmr.TenantId, StringComparison.Ordinal))
            {
                AuditModelAccessAuthenticationFailure(ctx, vmr, "CredentialTenantMismatch");
                await SendForbidden(ctx, vmr, "The proxy credential belongs to a different tenant than this virtual model runner.", "CredentialTenantMismatch").ConfigureAwait(false);
                return false;
            }

            ctx.Metadata = authResult;
            return true;
        }

        private void AuditModelAccessAuthenticationFailure(HttpContextBase ctx, VirtualModelRunner vmr, string reasonCode)
        {
            Logging.Warn(
                _Header
                + "model access proxy authentication failed"
                + " tenant=" + (vmr?.TenantId ?? String.Empty)
                + " vmr=" + (vmr?.Id ?? String.Empty)
                + " sourceIp=" + (ResolveClientIp(ctx) ?? String.Empty)
                + " reason=" + (reasonCode ?? String.Empty));
        }

        private static bool HasProxyCredential(HttpContextBase ctx, bool acceptApiKeyHeader)
        {
            string authHeader = ctx.Request.Headers.Get("Authorization");
            if (!String.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (acceptApiKeyHeader && !String.IsNullOrWhiteSpace(ctx.Request.Headers.Get("x-api-key")))
            {
                return true;
            }

            string geminiKey = ctx.Request.Query.Elements.Get("key");
            if (!String.IsNullOrWhiteSpace(geminiKey))
            {
                return true;
            }

            return !String.IsNullOrWhiteSpace(ctx.Request.Headers.Get("x-tenant-id"))
                && !String.IsNullOrWhiteSpace(ctx.Request.Headers.Get("x-email"))
                && !String.IsNullOrWhiteSpace(ctx.Request.Headers.Get("x-password"));
        }

        private string ResolveClientIp(HttpContextBase ctx)
        {
            string peerIp = ctx?.Request?.Source?.IpAddress;
            if (ctx?.Request?.Headers == null) return peerIp;
            return _ClientIpResolver.Resolve(peerIp, ctx.Request.Headers.Get(_ClientIpResolver.ForwardedForHeader));
        }

        private Dictionary<string, string> GetRequestHeaders(HttpContextBase ctx)
        {
            Dictionary<string, string> headers = new Dictionary<string, string>();
            try
            {
                if (ctx.Request.Headers != null && ctx.Request.Headers.Count > 0)
                {
                    foreach (string key in ctx.Request.Headers.AllKeys)
                    {
                        if (!String.IsNullOrEmpty(key))
                        {
                            headers[key] = ctx.Request.Headers.Get(key);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logging.Warn(_Header + "failed to extract request headers: " + ex.Message);
            }
            return headers;
        }

        private void PopulateRequestContext(HttpContextBase ctx, RequestContext requestContext, UrlContext urlContext, VirtualModelRunner vmr)
        {
            string rawUrl = ctx.Request.Url.RawWithQuery;
            int queryStart = String.IsNullOrEmpty(rawUrl) ? -1 : rawUrl.IndexOf('?');

            requestContext.HttpMethod = ctx.Request.Method.ToString();
            requestContext.OriginalUrl = rawUrl;
            requestContext.Path = ctx.Request.Url.RawWithoutQuery;
            requestContext.QueryString = queryStart >= 0 ? rawUrl.Substring(queryStart) : null;
            requestContext.ClientIpAddress = ResolveClientIp(ctx);
            requestContext.Headers = GetRequestHeaders(ctx);
            requestContext.ContentType = ctx.Request.ContentType;
            requestContext.ContentLength = requestContext.Data?.LongLength ?? 0;
            requestContext.ModelName = urlContext.RequestedModel;
            requestContext.RequestType = urlContext.RequestType;
            requestContext.ApiType = urlContext.ApiType;
            requestContext.TenantId = vmr?.TenantId;
            requestContext.VirtualModelRunnerId = vmr?.Id;

            if (ctx.Metadata is AuthenticationResult authResult)
            {
                requestContext.UserId = authResult.User?.Id;
                requestContext.UserEmail = authResult.User?.Email;
                requestContext.IsUserAdmin = authResult.IsAdmin;
                requestContext.IsUserTenantAdmin = authResult.IsTenantAdmin;
                requestContext.CredentialId = authResult.Credential?.Id;
                requestContext.CredentialName = authResult.Credential?.Name;
                requestContext.TenantId = authResult.Tenant?.Id ?? requestContext.TenantId;
            }
        }

        private async Task SendRoutingDecisionResponse(HttpContextBase ctx, VirtualModelRunner vmr, RoutingDecision decision)
        {
            if (decision == null)
            {
                await SendBadGateway(ctx, vmr, "Conductor could not evaluate the request.").ConfigureAwait(false);
                return;
            }

            string reasonCode = decision.DenialReasonCode;
            switch (decision.HttpStatusCode)
            {
                case 400:
                    await SendErrorResponse(ctx, Conductor.Core.Models.ApiErrorResponse.BadRequest(decision.Message ?? decision.DenialReason ?? "The request is invalid.", reasonCode ?? "BadRequest"), vmr, reasonCode).ConfigureAwait(false);
                    break;
                case 401:
                    await SendUnauthorized(ctx, vmr, decision.Message ?? decision.DenialReason ?? "Unauthorized", reasonCode).ConfigureAwait(false);
                    break;
                case 403:
                    await SendForbidden(ctx, vmr, decision.Message ?? decision.DenialReason ?? "Forbidden", reasonCode).ConfigureAwait(false);
                    break;
                case 404:
                    await SendNotFound(ctx, vmr, decision.Message ?? decision.DenialReason, reasonCode).ConfigureAwait(false);
                    break;
                case 429:
                    await SendTooManyRequests(ctx, vmr, decision.Message ?? decision.DenialReason ?? "All endpoints at capacity", reasonCode).ConfigureAwait(false);
                    break;
                case 503:
                    await SendErrorResponse(ctx, Conductor.Core.Models.ApiErrorResponse.ServiceUnavailable(decision.Message ?? decision.DenialReason ?? "Service unavailable"), vmr, reasonCode).ConfigureAwait(false);
                    break;
                default:
                    await SendBadGateway(ctx, vmr, decision.Message ?? decision.DenialReason ?? "Routing denied.", reasonCode).ConfigureAwait(false);
                    break;
            }
        }

        private Dictionary<string, string> GetResponseHeaders(HttpResponseMessage response)
        {
            Dictionary<string, string> headers = new Dictionary<string, string>();
            try
            {
                if (response.Headers != null)
                {
                    foreach (System.Collections.Generic.KeyValuePair<string, System.Collections.Generic.IEnumerable<string>> header in response.Headers)
                    {
                        headers[header.Key] = String.Join(", ", header.Value);
                    }
                }
                if (response.Content?.Headers != null)
                {
                    foreach (System.Collections.Generic.KeyValuePair<string, System.Collections.Generic.IEnumerable<string>> header in response.Content.Headers)
                    {
                        headers[header.Key] = String.Join(", ", header.Value);
                    }
                }
            }
            catch (Exception ex)
            {
                Logging.Warn(_Header + "failed to extract response headers: " + ex.Message);
            }
            return headers;
        }
    }
}
