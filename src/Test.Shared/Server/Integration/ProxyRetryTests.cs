namespace Test.Shared.Server.Integration
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Conductor.Core.Enums;
    using Conductor.Core.Models;
    using FluentAssertions;
    using Test.Shared.Server.Fakes;

    /// <summary>
    /// End-to-end tests for same-request retries through the real proxy: a retryable failure is retried on an endpoint
    /// not yet tried, non-retryable outcomes pass through unchanged, and runtime statistics charge each endpoint only for
    /// its own upstream time.
    /// </summary>
    public class ProxyRetryTests : IDisposable
    {
        private const string _ChatPath = "v1/chat/completions";
        private const string _ChatBody = "{\"model\":\"gpt-test\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}";
        private const string _ChatResponse = "{\"id\":\"chatcmpl_1\",\"object\":\"chat.completion\",\"choices\":[],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":2,\"total_tokens\":5}}";
        private readonly ProxyTestHost _Host = new ProxyTestHost();
        private readonly FakeUpstreamServer _Bad = new FakeUpstreamServer();
        private readonly FakeUpstreamServer _Good = new FakeUpstreamServer();

        /// <summary>
        /// Start the proxy. The good upstream answers chat completions and model pulls with 200.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task InitializeAsync()
        {
            _Good.Handler = request => new FakeUpstreamResponse { Body = _ChatResponse };
            _Bad.Handler = request => new FakeUpstreamResponse { StatusCode = 503, Body = "{\"error\":\"overloaded\"}" };
            await _Host.InitializeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Stop the proxy and the fakes.
        /// </summary>
        public void Dispose()
        {
            _Host.Dispose();
            _Bad.Dispose();
            _Good.Dispose();
        }

        /// <summary>
        /// A 503 from the first endpoint is retried on the second, and the client sees only the success.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task RetryableStatus_IsRetriedOnNextEndpoint()
        {
            VirtualModelRunner vmr = await CreateVmrAsync(_Bad, _Good).ConfigureAwait(false);

            HttpResponseMessage response = await SendChatAsync(vmr).ConfigureAwait(false);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Should().Contain("chatcmpl_1");
            ProxyTestHelpers.GetHeader(response, "X-Conductor-Attempt-Count").Should().Be("2");
            _Bad.GetRequests().Should().HaveCount(1);
            _Good.GetRequests().Should().HaveCount(1);
        }

        /// <summary>
        /// A refused connection is retried on the next endpoint.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task ConnectionFailure_IsRetriedOnNextEndpoint()
        {
            ModelRunnerEndpoint dead = await _Host.CreateEndpointAsync(ApiTypeEnum.OpenAI, _Bad, "sk-dead").ConfigureAwait(false);
            dead.Port = FakeUpstreamServer.GetFreePort();
            dead = await _Host.Database.ModelRunnerEndpoint.UpdateAsync(dead).ConfigureAwait(false);
            ModelRunnerEndpoint good = await _Host.CreateEndpointAsync(ApiTypeEnum.OpenAI, _Good, "sk-good").ConfigureAwait(false);
            VirtualModelRunner vmr = await _Host.CreateVmrAsync(ApiTypeEnum.OpenAI, new[] { dead, good }, ConfigureFirstAvailable).ConfigureAwait(false);

            HttpResponseMessage response = await SendChatAsync(vmr).ConfigureAwait(false);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            ProxyTestHelpers.GetHeader(response, "X-Conductor-Attempt-Count").Should().Be("2");
            _Good.GetRequests().Should().HaveCount(1);
            _Host.RuntimeStats.GetSnapshot(_Host.TenantId, vmr.Id, dead.Id).LastErrorCode.Should().Be("ConnectionFailure");
        }

        /// <summary>
        /// With retries disabled, the first endpoint's 503 is returned unchanged.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task RetriesDisabled_ReturnsFailureUnchanged()
        {
            VirtualModelRunner vmr = await CreateVmrAsync(_Bad, _Good, item => item.Retry.Enabled = false).ConfigureAwait(false);

            HttpResponseMessage response = await SendChatAsync(vmr).ConfigureAwait(false);

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            ProxyTestHelpers.GetHeader(response, "X-Conductor-Attempt-Count").Should().BeNull();
            _Good.GetRequests().Should().BeEmpty();
        }

        /// <summary>
        /// A status code outside the retry list (400) is returned without a retry.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task NonRetryableStatus_IsNotRetried()
        {
            _Bad.Handler = request => new FakeUpstreamResponse { StatusCode = 400, Body = "{\"error\":\"bad request\"}" };
            VirtualModelRunner vmr = await CreateVmrAsync(_Bad, _Good).ConfigureAwait(false);

            HttpResponseMessage response = await SendChatAsync(vmr).ConfigureAwait(false);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            _Good.GetRequests().Should().BeEmpty();
        }

        /// <summary>
        /// An upstream response with x-should-retry: false is never retried, even with a retryable status.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task ShouldRetryFalseHeader_IsNotRetried()
        {
            _Bad.Handler = request => new FakeUpstreamResponse
            {
                StatusCode = 500,
                Body = "{\"error\":\"do not retry\"}",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "x-should-retry", "false" } }
            };
            VirtualModelRunner vmr = await CreateVmrAsync(_Bad, _Good).ConfigureAwait(false);

            HttpResponseMessage response = await SendChatAsync(vmr).ConfigureAwait(false);

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            _Good.GetRequests().Should().BeEmpty();
        }

        /// <summary>
        /// When every endpoint fails, the last attempt's failure is returned once no untried endpoint remains, even if
        /// MaxAttempts allows more attempts.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task AllEndpointsFail_ReturnsLastFailureAfterTryingEach()
        {
            _Good.Handler = request => new FakeUpstreamResponse { StatusCode = 502, Body = "{\"error\":\"second\"}" };
            VirtualModelRunner vmr = await CreateVmrAsync(_Bad, _Good, item => item.Retry.MaxAttempts = 5).ConfigureAwait(false);

            HttpResponseMessage response = await SendChatAsync(vmr).ConfigureAwait(false);

            response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
            (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Should().Contain("second");
            ProxyTestHelpers.GetHeader(response, "X-Conductor-Attempt-Count").Should().Be("2");
            _Bad.GetRequests().Should().HaveCount(1);
            _Good.GetRequests().Should().HaveCount(1);
        }

        /// <summary>
        /// MaxAttempts caps the attempts: with 1, nothing is retried.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task MaxAttemptsOne_DoesNotRetry()
        {
            VirtualModelRunner vmr = await CreateVmrAsync(_Bad, _Good, item => item.Retry.MaxAttempts = 1).ConfigureAwait(false);

            HttpResponseMessage response = await SendChatAsync(vmr).ConfigureAwait(false);

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            _Good.GetRequests().Should().BeEmpty();
        }

        /// <summary>
        /// Model management (an Ollama pull) is never retried, because repeating it has side effects.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task ModelManagementRequest_IsNotRetried()
        {
            ModelRunnerEndpoint bad = await _Host.CreateEndpointAsync(ApiTypeEnum.Ollama, _Bad, null).ConfigureAwait(false);
            ModelRunnerEndpoint good = await _Host.CreateEndpointAsync(ApiTypeEnum.Ollama, _Good, null).ConfigureAwait(false);
            VirtualModelRunner vmr = await _Host.CreateVmrAsync(ApiTypeEnum.Ollama, new[] { bad, good }, item =>
            {
                ConfigureFirstAvailable(item);
                item.AllowModelManagement = true;
            }).ConfigureAwait(false);

            HttpResponseMessage response = await _Host.Client.SendAsync(ProxyTestHelpers.Build(HttpMethod.Post, vmr.BasePath + "api/pull",
                "{\"model\":\"llama3\",\"stream\":false}",
                new Dictionary<string, string> { { "Authorization", "Bearer " + _Host.BearerToken } })).ConfigureAwait(false);

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            _Good.GetRequests().Should().BeEmpty();
        }

        /// <summary>
        /// A time-to-first-byte timeout is not retried by default, and is retried when RetryOnTimeout is enabled.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task Timeout_IsRetriedOnlyWhenEnabled()
        {
            _Bad.Handler = request =>
            {
                Thread.Sleep(1500);
                return new FakeUpstreamResponse { Body = _ChatResponse };
            };

            VirtualModelRunner defaultVmr = await CreateVmrAsync(_Bad, _Good, item => item.TimeoutMs = 1000).ConfigureAwait(false);
            HttpResponseMessage defaultResponse = await SendChatAsync(defaultVmr).ConfigureAwait(false);
            defaultResponse.StatusCode.Should().Be(HttpStatusCode.GatewayTimeout);
            _Good.GetRequests().Should().BeEmpty();

            VirtualModelRunner retryVmr = await CreateVmrAsync(_Bad, _Good, item =>
            {
                item.TimeoutMs = 1000;
                item.Retry.RetryOnTimeout = true;
            }).ConfigureAwait(false);
            HttpResponseMessage retryResponse = await SendChatAsync(retryVmr).ConfigureAwait(false);
            retryResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            _Good.GetRequests().Should().HaveCount(1);
        }

        /// <summary>
        /// The retried request's history records the endpoint that served it, not the one that failed.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task RetriedRequest_HistoryRecordsAttempts()
        {
            VirtualModelRunner vmr = await CreateVmrAsync(_Bad, _Good).ConfigureAwait(false);

            HttpResponseMessage response = await SendChatAsync(vmr).ConfigureAwait(false);
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            RequestHistoryEntry entry = await ProxyTestHelpers.WaitForHistoryAsync(_Host.Database, _Host.TenantId, vmr.Id).ConfigureAwait(false);
            entry.HttpStatus.Should().Be(200);
            entry.ModelEndpointGuid.Should().Be(vmr.ModelRunnerEndpointIds[1]);
        }

        /// <summary>
        /// Runtime statistics record time to first token only for token streams; a non-streaming response leaves it unset.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task RuntimeStats_RecordTtftOnlyForTokenStreams()
        {
            ModelRunnerEndpoint good = await _Host.CreateEndpointAsync(ApiTypeEnum.OpenAI, _Good, "sk-good").ConfigureAwait(false);
            VirtualModelRunner vmr = await _Host.CreateVmrAsync(ApiTypeEnum.OpenAI, new[] { good }).ConfigureAwait(false);

            HttpResponseMessage plain = await SendChatAsync(vmr).ConfigureAwait(false);
            plain.StatusCode.Should().Be(HttpStatusCode.OK);
            EndpointRuntimeStatsSnapshot afterPlain = _Host.RuntimeStats.GetSnapshot(_Host.TenantId, vmr.Id, good.Id);
            afterPlain.CompletedCount.Should().Be(1);
            afterPlain.LatencyEwmaMs.Should().NotBeNull();
            afterPlain.TimeToFirstTokenEwmaMs.Should().BeNull();

            _Good.Handler = request => new FakeUpstreamResponse
            {
                ContentType = "text/event-stream",
                StreamChunks = new List<string> { "data: {\"choices\":[]}\n\n", "data: [DONE]\n\n" }
            };
            HttpResponseMessage streamed = await SendChatAsync(vmr).ConfigureAwait(false);
            streamed.StatusCode.Should().Be(HttpStatusCode.OK);
            await streamed.Content.ReadAsStringAsync().ConfigureAwait(false);
            EndpointRuntimeStatsSnapshot afterStream = _Host.RuntimeStats.GetSnapshot(_Host.TenantId, vmr.Id, good.Id);
            afterStream.CompletedCount.Should().Be(2);
            afterStream.TimeToFirstTokenEwmaMs.Should().NotBeNull();
        }

        /// <summary>
        /// A server-sent-events response does not advertise a keep-alive connection, because the server closes the
        /// connection once the stream ends. A pooling proxy that trusted the header reused the closed connection and failed.
        /// </summary>
        /// <returns>Task.</returns>
        public async Task StreamedResponse_DoesNotAdvertiseKeepAlive()
        {
            ModelRunnerEndpoint good = await _Host.CreateEndpointAsync(ApiTypeEnum.OpenAI, _Good, "sk-good").ConfigureAwait(false);
            VirtualModelRunner vmr = await _Host.CreateVmrAsync(ApiTypeEnum.OpenAI, new[] { good }).ConfigureAwait(false);
            _Good.Handler = request => new FakeUpstreamResponse
            {
                ContentType = "text/event-stream",
                StreamChunks = new List<string> { "data: {\"choices\":[]}\n\n", "data: [DONE]\n\n" }
            };

            HttpResponseMessage streamed = await SendChatAsync(vmr).ConfigureAwait(false);

            streamed.StatusCode.Should().Be(HttpStatusCode.OK);
            (await streamed.Content.ReadAsStringAsync().ConfigureAwait(false)).Should().Contain("[DONE]");
            streamed.Headers.Connection.Should().NotContain(value => value.Equals("keep-alive", StringComparison.OrdinalIgnoreCase));
        }

        private async Task<VirtualModelRunner> CreateVmrAsync(FakeUpstreamServer first, FakeUpstreamServer second, Action<VirtualModelRunner> configure = null)
        {
            ModelRunnerEndpoint firstEndpoint = await _Host.CreateEndpointAsync(ApiTypeEnum.OpenAI, first, "sk-first").ConfigureAwait(false);
            ModelRunnerEndpoint secondEndpoint = await _Host.CreateEndpointAsync(ApiTypeEnum.OpenAI, second, "sk-second").ConfigureAwait(false);
            return await _Host.CreateVmrAsync(ApiTypeEnum.OpenAI, new[] { firstEndpoint, secondEndpoint }, item =>
            {
                ConfigureFirstAvailable(item);
                configure?.Invoke(item);
            }).ConfigureAwait(false);
        }

        private static void ConfigureFirstAvailable(VirtualModelRunner vmr)
        {
            vmr.LoadBalancingMode = LoadBalancingModeEnum.FirstAvailable;
        }

        private async Task<HttpResponseMessage> SendChatAsync(VirtualModelRunner vmr)
        {
            return await _Host.Client.SendAsync(ProxyTestHelpers.Build(HttpMethod.Post, vmr.BasePath + _ChatPath, _ChatBody,
                new Dictionary<string, string> { { "Authorization", "Bearer " + _Host.BearerToken } })).ConfigureAwait(false);
        }
    }
}
