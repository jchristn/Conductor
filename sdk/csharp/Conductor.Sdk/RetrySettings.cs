namespace Conductor.Sdk
{
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>
    /// Same-request retry settings for a virtual model runner, serialized as the <c>Retry</c> property. When a forwarded
    /// request fails before any response byte reaches the client, Conductor routes the same request again to an endpoint
    /// it has not yet tried. Retries apply in every load-balancing mode, to completions, embeddings, decisions, model
    /// listing, and token counting only. Not thread-safe; treat instances as values.
    /// </summary>
    public class RetrySettings
    {
        /// <summary>
        /// Smallest permitted <see cref="MaxAttempts"/> value.
        /// </summary>
        public const int MinimumAttempts = 1;

        /// <summary>
        /// Largest permitted <see cref="MaxAttempts"/> value.
        /// </summary>
        public const int MaximumAttempts = 10;

        /// <summary>
        /// Enable same-request retries on another endpoint. Default is true.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Total attempts per request, including the first. 1 disables retries. Minimum is 1, maximum is 10, default is 2.
        /// Values outside the range are clamped.
        /// </summary>
        public int MaxAttempts
        {
            get
            {
                return _MaxAttempts;
            }
            set
            {
                _MaxAttempts = value < MinimumAttempts ? MinimumAttempts : (value > MaximumAttempts ? MaximumAttempts : value);
            }
        }

        /// <summary>
        /// Retry when the upstream connection fails (refused, reset, DNS, or TLS errors). Default is true.
        /// </summary>
        public bool RetryOnConnectionFailure { get; set; } = true;

        /// <summary>
        /// Retry when the time-to-first-byte limit expires. Default is false, because a timeout is often a cold model load
        /// and retrying starts another load on a different endpoint.
        /// </summary>
        public bool RetryOnTimeout { get; set; } = false;

        /// <summary>
        /// Upstream HTTP status codes that trigger a retry. Default is 429, 500, 502, 503, 504. The server rejects codes
        /// outside 400 through 599. Never null; assigning null restores the default list. Duplicates are removed.
        /// </summary>
        public List<int> RetryOnStatusCodes
        {
            get
            {
                return _RetryOnStatusCodes;
            }
            set
            {
                _RetryOnStatusCodes = (value ?? DefaultRetryOnStatusCodes()).Distinct().ToList();
            }
        }

        private int _MaxAttempts = 2;
        private List<int> _RetryOnStatusCodes = DefaultRetryOnStatusCodes();

        /// <summary>
        /// Build the default list of retryable upstream status codes: 429, 500, 502, 503, 504.
        /// </summary>
        /// <returns>A new list. Never null.</returns>
        public static List<int> DefaultRetryOnStatusCodes()
        {
            return new List<int> { 429, 500, 502, 503, 504 };
        }
    }
}
