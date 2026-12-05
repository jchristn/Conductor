namespace Conductor.Server.Services
{
    using System;

    /// <summary>
    /// The version of a model runner endpoint that <see cref="HealthCheckService"/> last applied, and when it was
    /// applied. Used by endpoint reconciliation to detect endpoints that were created, changed, or deleted outside
    /// this process (for example by the MCP server, another Conductor instance, or a backup restore).
    /// Immutable and therefore thread-safe.
    /// </summary>
    internal sealed class EndpointReconcileRecord
    {
        /// <summary>
        /// The endpoint's LastUpdateUtc, truncated to whole milliseconds to match database precision.
        /// </summary>
        public long LastUpdateUtcMs { get; }

        /// <summary>
        /// Environment tick count when this version was applied.
        /// </summary>
        public long AppliedTicks { get; }

        /// <summary>
        /// Instantiate the record.
        /// </summary>
        /// <param name="lastUpdateUtc">The endpoint's last update time.</param>
        /// <param name="appliedTicks">Environment tick count when the version was applied.</param>
        public EndpointReconcileRecord(DateTime lastUpdateUtc, long appliedTicks)
        {
            LastUpdateUtcMs = ToMilliseconds(lastUpdateUtc);
            AppliedTicks = appliedTicks;
        }

        /// <summary>
        /// Truncate a timestamp to whole milliseconds, the precision every supported database stores.
        /// </summary>
        /// <param name="value">The timestamp.</param>
        /// <returns>Milliseconds since DateTime.MinValue.</returns>
        public static long ToMilliseconds(DateTime value)
        {
            return value.Ticks / TimeSpan.TicksPerMillisecond;
        }
    }
}
