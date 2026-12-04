namespace Test.Shared.Core.Helpers
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Conductor.Core.Helpers;
    using Conductor.Core.Models;
    using FluentAssertions;

    /// <summary>
    /// Tests for reading every page of a paginated enumeration.
    /// </summary>
    public class EnumerationHelperTests
    {
        public async Task EnumerateAllAsync_FollowsContinuationTokensAcrossPages()
        {
            List<int> source = Enumerable.Range(0, 2503).ToList();
            List<int> pageSizes = new List<int>();

            List<int> result = await EnumerationHelper.EnumerateAllAsync<int>((request, token) =>
            {
                pageSizes.Add(request.MaxResults);
                return Task.FromResult(Page(source, request));
            }).ConfigureAwait(false);

            result.Should().Equal(source);
            pageSizes.Should().Equal(1000, 1000, 1000);
        }

        public async Task EnumerateAllAsync_HonorsPageSize()
        {
            List<int> source = Enumerable.Range(0, 7).ToList();
            int calls = 0;

            List<int> result = await EnumerationHelper.EnumerateAllAsync<int>((request, token) =>
            {
                calls++;
                return Task.FromResult(Page(source, request));
            }, pageSize: 3).ConfigureAwait(false);

            result.Should().Equal(source);
            calls.Should().Be(3);
        }

        public async Task EnumerateAllAsync_EmptyAndNullResults_ReturnEmptyList()
        {
            List<int> empty = await EnumerationHelper.EnumerateAllAsync<int>(
                (request, token) => Task.FromResult(new EnumerationResult<int>())).ConfigureAwait(false);
            empty.Should().BeEmpty();

            List<int> fromNull = await EnumerationHelper.EnumerateAllAsync<int>(
                (request, token) => Task.FromResult<EnumerationResult<int>>(null)).ConfigureAwait(false);
            fromNull.Should().BeEmpty();
        }

        public async Task EnumerateAllAsync_RepeatedContinuationToken_Throws()
        {
            Func<Task> act = async () => await EnumerationHelper.EnumerateAllAsync<int>((request, token) =>
                Task.FromResult(new EnumerationResult<int>(new List<int> { 1 }) { HasMore = true, ContinuationToken = "same" })).ConfigureAwait(false);

            await act.Should().ThrowAsync<InvalidOperationException>().ConfigureAwait(false);
        }

        public async Task EnumerateAllAsync_Cancelled_Throws()
        {
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                cts.Cancel();
                Func<Task> act = async () => await EnumerationHelper.EnumerateAllAsync<int>(
                    (request, token) => Task.FromResult(new EnumerationResult<int>()), token: cts.Token).ConfigureAwait(false);

                await act.Should().ThrowAsync<OperationCanceledException>().ConfigureAwait(false);
            }
        }

        public async Task EnumerateAllAsync_NullEnumerator_Throws()
        {
            Func<Task> act = async () => await EnumerationHelper.EnumerateAllAsync<int>(null).ConfigureAwait(false);
            await act.Should().ThrowAsync<ArgumentNullException>().ConfigureAwait(false);
        }

        private static EnumerationResult<int> Page(List<int> source, EnumerationRequest request)
        {
            int offset = String.IsNullOrEmpty(request.ContinuationToken) ? 0 : Int32.Parse(request.ContinuationToken);
            List<int> data = source.Skip(offset).Take(request.MaxResults).ToList();
            bool hasMore = offset + data.Count < source.Count;
            return new EnumerationResult<int>(data)
            {
                HasMore = hasMore,
                ContinuationToken = hasMore ? (offset + data.Count).ToString() : null,
                TotalCount = source.Count
            };
        }
    }
}
