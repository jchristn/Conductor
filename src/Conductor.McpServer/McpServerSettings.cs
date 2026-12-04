namespace Conductor.McpServer
{
    using System;
    using Conductor.Core.Settings;

    /// <summary>
    /// Settings for the standalone Conductor MCP server process, loaded from <c>conductor-mcp.json</c> by default.
    /// The <see cref="Database"/> section must point at the same database as the Conductor REST server.
    /// Not thread-safe; load once at startup and treat as read-only.
    /// </summary>
    public class McpServerSettings
    {
        #region Public-Members

        /// <summary>
        /// Database settings. Use the same values as the REST server's <c>conductor.json</c>.
        /// Never null; null assigns defaults (SQLite, <c>./conductor.db</c>).
        /// </summary>
        public DatabaseSettings Database
        {
            get => _Database;
            set => _Database = value ?? new DatabaseSettings();
        }

        /// <summary>
        /// Logging settings. Never null; null assigns defaults, which write to <c>./logs/conductor-mcp.log</c>.
        /// </summary>
        public LoggingSettings Logging
        {
            get => _Logging;
            set => _Logging = value ?? CreateDefaultLoggingSettings();
        }

        /// <summary>
        /// MCP transport settings: HTTP and TCP listeners, paths, and session timeout.
        /// Never null; null assigns defaults (HTTP on <c>localhost:9001</c>, TCP on <c>127.0.0.1:9002</c>).
        /// </summary>
        public McpSettings Mcp
        {
            get => _Mcp;
            set => _Mcp = value ?? new McpSettings();
        }

        #endregion

        #region Private-Members

        private DatabaseSettings _Database = new DatabaseSettings();
        private LoggingSettings _Logging = CreateDefaultLoggingSettings();
        private McpSettings _Mcp = new McpSettings();

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate the settings with default values.
        /// </summary>
        public McpServerSettings()
        {
        }

        #endregion

        #region Private-Methods

        private static LoggingSettings CreateDefaultLoggingSettings()
        {
            return new LoggingSettings
            {
                LogFilename = "conductor-mcp.log"
            };
        }

        #endregion
    }
}
