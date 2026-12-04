namespace Conductor.Core.Helpers
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Conductor.Core.Models;

    /// <summary>
    /// Helpers for reading every record from a paginated enumeration.
    /// Thread safety: all members are stateless and safe to call concurrently.
    /// </summary>
    public static class EnumerationHelper
    {
        /// <summary>
        /// Default page size used by <see cref="EnumerateAllAsync{T}"/>.
        /// Equal to the largest value <see cref="EnumerationRequest.MaxResults"/> accepts.
        /// </summary>
        public const int DefaultPageSize = 1000;

        /// <summary>
        /// Read every record from a paginated enumeration by following continuation tokens until no pages remain.
        /// All pages are read before the method returns, so callers may safely modify or delete the returned
        /// records afterward without disturbing offset-based pagination.
        /// </summary>
        /// <typeparam name="T">Record type.</typeparam>
        /// <param name="enumerator">
        /// Function that reads one page. It receives a request carrying the page size and continuation token, and
        /// the cancellation token. Must not be null. A null result is treated as an empty final page.
        /// </param>
        /// <param name="pageSize">Records per page. Values are clamped by <see cref="EnumerationRequest.MaxResults"/> to 1 through 1000. Default 1000.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Every record across all pages, in enumeration order. Never null.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="enumerator"/> is null.</exception>
        /// <exception cref="InvalidOperationException">Thrown when the enumeration returns a continuation token it already returned, which would otherwise loop forever.</exception>
        /// <exception cref="OperationCanceledException">Thrown when cancellation is requested.</exception>
        public static async Task<List<T>> EnumerateAllAsync<T>(
            Func<EnumerationRequest, CancellationToken, Task<EnumerationResult<T>>> enumerator,
            int pageSize = DefaultPageSize,
            CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(enumerator);

            List<T> records = new List<T>();
            HashSet<string> seenTokens = new HashSet<string>(StringComparer.Ordinal);
            string continuation = null;

            do
            {
                token.ThrowIfCancellationRequested();

                EnumerationRequest request = new EnumerationRequest
                {
                    MaxResults = pageSize,
                    ContinuationToken = continuation
                };

                EnumerationResult<T> page = await enumerator(request, token).ConfigureAwait(false);
                if (page == null) break;

                records.AddRange(page.Data);

                continuation = page.HasMore ? page.ContinuationToken : null;
                if (!String.IsNullOrEmpty(continuation) && !seenTokens.Add(continuation))
                {
                    throw new InvalidOperationException(
                        "Enumeration of " + typeof(T).Name + " returned continuation token '" + continuation + "' more than once.");
                }
            }
            while (!String.IsNullOrEmpty(continuation));

            return records;
        }
    }
}
