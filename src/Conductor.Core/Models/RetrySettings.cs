namespace Conductor.Core.Models
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>
    /// Same-request retry settings for a virtual model runner. When a forwarded request fails before any response byte is
    /// sent to the client, Conductor routes the same request again, excluding every endpoint it already tried, until it
    /// succeeds, runs out of eligible endpoints, or reaches <see cref="MaxAttempts"/>. Retries apply to classified,
    /// idempotent request types only (completions, embeddings, decisions, model listing, and token counting); model
    /// management and unclassified passthrough requests are never retried. A response that has started streaming to the
    /// client is never retried. Not thread-safe; treat instances as values.
    /// </summary>
    public class RetrySettings
    {
        #region Public-Members

        /// <summary>
        /// Enable same-request retries on another endpoint. Default: true.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Total attempts per request, including the first. 1 disables retries. Minimum: 1. Maximum: 10. Default: 2.
        /// Values outside the range are clamped.
        /// </summary>
        public int MaxAttempts
        {
            get => _MaxAttempts;
            set => _MaxAttempts = (value < MinimumAttempts ? MinimumAttempts : (value > MaximumAttempts ? MaximumAttempts : value));
        }

        /// <summary>
        /// Retry when the upstream connection fails (refused, reset, DNS, TLS). Default: true.
        /// </summary>
        public bool RetryOnConnectionFailure { get; set; } = true;

        /// <summary>
        /// Retry when Conductor's time-to-first-byte limit expires. Default: false, because a timeout is often a cold
        /// model load, and retrying starts another load on a different endpoint after the client has already waited the
        /// full limit.
        /// </summary>
        public bool RetryOnTimeout { get; set; } = false;

        /// <summary>
        /// Upstream HTTP status codes that trigger a retry. Default: 429, 500, 502, 503, 504. Never null; null assigns the
        /// default list. Duplicates are removed. Validation rejects codes outside 400 through 599. An upstream response
        /// carrying <c>x-should-retry: false</c> is never retried, whatever its status code.
        /// </summary>
        public List<int> RetryOnStatusCodes
        {
            get => _RetryOnStatusCodes;
            set => _RetryOnStatusCodes = (value ?? DefaultRetryOnStatusCodes()).Distinct().ToList();
        }

        /// <summary>
        /// Smallest permitted <see cref="MaxAttempts"/>.
        /// </summary>
        public const int MinimumAttempts = 1;

        /// <summary>
        /// Largest permitted <see cref="MaxAttempts"/>.
        /// </summary>
        public const int MaximumAttempts = 10;

        #endregion

        #region Private-Members

        private int _MaxAttempts = 2;
        private List<int> _RetryOnStatusCodes = DefaultRetryOnStatusCodes();

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the default list of retryable upstream status codes: 429, 500, 502, 503, 504.
        /// </summary>
        /// <returns>A new list. Never null.</returns>
        public static List<int> DefaultRetryOnStatusCodes()
        {
            return new List<int> { 429, 500, 502, 503, 504 };
        }

        /// <summary>
        /// Determine whether an upstream status code is configured as retryable.
        /// </summary>
        /// <param name="statusCode">Upstream HTTP status code.</param>
        /// <returns>True when the status code is in <see cref="RetryOnStatusCodes"/>.</returns>
        public bool IsRetryableStatusCode(int statusCode)
        {
            return _RetryOnStatusCodes.Contains(statusCode);
        }

        #endregion
    }
}
