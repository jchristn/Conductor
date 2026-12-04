namespace Conductor.Core.Database
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Conductor.Core.Database.MySql;
    using Conductor.Core.Database.PostgreSql;
    using Conductor.Core.Database.Sqlite;
    using Conductor.Core.Database.SqlServer;
    using Conductor.Core.Enums;
    using Conductor.Core.Settings;

    /// <summary>
    /// Creates the database driver for the configured provider. Shared by the REST server and the MCP server so both
    /// processes resolve the same provider from the same settings.
    /// Thread safety: all members are stateless and safe to call concurrently.
    /// </summary>
    public static class DatabaseDriverFactory
    {
        /// <summary>
        /// Create a database driver for the configured provider without initializing it.
        /// </summary>
        /// <param name="settings">Database settings. Must not be null.</param>
        /// <returns>The database driver. Never null.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="settings"/> is null.</exception>
        /// <exception cref="ArgumentException">Thrown when the database type is not supported.</exception>
        public static DatabaseDriverBase Create(DatabaseSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);

            switch (settings.Type)
            {
                case DatabaseTypeEnum.Sqlite:
                    return new SqliteDatabaseDriver(settings);
                case DatabaseTypeEnum.PostgreSql:
                    return new PostgreSqlDatabaseDriver(settings);
                case DatabaseTypeEnum.SqlServer:
                    return new SqlServerDatabaseDriver(settings);
                case DatabaseTypeEnum.MySql:
                    return new MySqlDatabaseDriver(settings);
                default:
                    throw new ArgumentException("Unsupported database type: " + settings.Type, nameof(settings));
            }
        }

        /// <summary>
        /// Create a database driver for the configured provider and initialize it, creating or migrating the schema.
        /// Initialization is idempotent, so a process that starts after another has initialized the database is safe.
        /// </summary>
        /// <param name="settings">Database settings. Must not be null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The initialized database driver. Never null.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="settings"/> is null.</exception>
        /// <exception cref="ArgumentException">Thrown when the database type is not supported.</exception>
        /// <exception cref="OperationCanceledException">Thrown when cancellation is requested.</exception>
        public static async Task<DatabaseDriverBase> CreateAndInitializeAsync(DatabaseSettings settings, CancellationToken token = default)
        {
            DatabaseDriverBase driver = Create(settings);
            await driver.InitializeAsync(token).ConfigureAwait(false);
            return driver;
        }
    }
}
