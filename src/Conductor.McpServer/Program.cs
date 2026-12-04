namespace Conductor.McpServer
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;
    using Conductor.Core.Database;
    using Conductor.Core.Serialization;
    using SyslogLogging;

    /// <summary>
    /// Entry point for the standalone Conductor MCP server. Runs alongside the Conductor REST server and exposes
    /// Conductor management operations as MCP tools, reading and writing the same database.
    /// </summary>
    public static class Program
    {
        #region Private-Members

        private static readonly string _Header = "[ConductorMcp] ";
        private static readonly string _DefaultSettingsFile = "conductor-mcp.json";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Main entry point. The optional first argument is the settings file path; the default is
        /// <c>conductor-mcp.json</c> in the working directory, which is created with default values when missing.
        /// Sets a non-zero exit code when startup fails.
        /// </summary>
        /// <param name="args">Command line arguments. Nullable.</param>
        /// <returns>Task.</returns>
        public static async Task Main(string[] args)
        {
            Serializer serializer = new Serializer();

            Console.WriteLine(Conductor.Core.Constants.Logo);
            Console.WriteLine("Conductor MCP Server");
            Console.WriteLine("");

            string settingsFile = (args != null && args.Length > 0 && !String.IsNullOrEmpty(args[0])) ? args[0] : _DefaultSettingsFile;
            McpServerSettings settings;
            try
            {
                settings = LoadSettings(settingsFile, serializer);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Text.Json.JsonException)
            {
                Console.Error.WriteLine("ERROR: unable to load settings from " + settingsFile + ": " + ex.Message);
                Environment.ExitCode = 1;
                return;
            }

            using (LoggingModule logging = CreateLogging(settings))
            using (CancellationTokenSource tokenSource = new CancellationTokenSource())
            using (PosixSignalRegistration sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => Shutdown(ctx, tokenSource)))
            using (PosixSignalRegistration sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => Shutdown(ctx, tokenSource)))
            {
                logging.Info(_Header + "loaded settings from " + settingsFile);

                DatabaseDriverBase database;
                try
                {
                    logging.Info(_Header + "connecting to " + settings.Database.Type + " database");
                    database = await DatabaseDriverFactory.CreateAndInitializeAsync(settings.Database, tokenSource.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logging.Error(_Header + "unable to initialize the " + settings.Database.Type + " database: " + ex.Message);
                    Environment.ExitCode = 1;
                    return;
                }

                using (ConductorMcpServer server = new ConductorMcpServer(database, settings.Mcp))
                {
                    server.Log += (sender, message) => logging.Debug(_Header + message);

                    try
                    {
                        await server.StartAsync(tokenSource.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        logging.Error(_Header + "unable to start: " + ex.Message);
                        Environment.ExitCode = 1;
                        return;
                    }

                    if (settings.Mcp.EnableHttpServer)
                    {
                        logging.Info(_Header + "Streamable HTTP listening on http://" + settings.Mcp.HttpHostname + ":" + settings.Mcp.HttpPort + settings.Mcp.HttpMcpPath);
                    }

                    if (settings.Mcp.EnableTcpServer)
                    {
                        logging.Info(_Header + "TCP listening on " + settings.Mcp.TcpBindAddress + ":" + settings.Mcp.TcpPort);
                    }

                    if (!settings.Mcp.EnableHttpServer && !settings.Mcp.EnableTcpServer)
                    {
                        logging.Warn(_Header + "both EnableHttpServer and EnableTcpServer are false; no transport is listening");
                    }

                    Console.WriteLine("Press CTRL+C to exit");

                    try
                    {
                        await Task.Delay(Timeout.Infinite, tokenSource.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Shutdown requested.
                    }

                    logging.Info(_Header + "shutting down");
                    server.Stop();
                }
            }
        }

        #endregion

        #region Private-Methods

        private static McpServerSettings LoadSettings(string settingsFile, Serializer serializer)
        {
            if (!File.Exists(settingsFile))
            {
                Console.WriteLine("Settings file " + settingsFile + " not found, creating with default values");
                File.WriteAllText(settingsFile, serializer.SerializeJson(new McpServerSettings(), true));
            }

            McpServerSettings settings = serializer.DeserializeJson<McpServerSettings>(File.ReadAllText(settingsFile));
            return settings ?? new McpServerSettings();
        }

        private static LoggingModule CreateLogging(McpServerSettings settings)
        {
            List<SyslogServer> syslogServers = new List<SyslogServer>();
            foreach (Conductor.Core.Settings.SyslogServer server in settings.Logging.Servers)
            {
                syslogServers.Add(new SyslogServer
                {
                    Hostname = server.Hostname,
                    Port = server.Port
                });
            }

            LoggingModule logging = syslogServers.Count > 0 ? new LoggingModule(syslogServers) : new LoggingModule();
            logging.Settings.EnableConsole = settings.Logging.ConsoleLogging;
            logging.Settings.MinimumSeverity = (Severity)settings.Logging.MinimumSeverity;

            if (settings.Logging.FileLogging
                && !String.IsNullOrEmpty(settings.Logging.LogDirectory)
                && !String.IsNullOrEmpty(settings.Logging.LogFilename))
            {
                Directory.CreateDirectory(settings.Logging.LogDirectory);
                logging.Settings.LogFilename = Path.Combine(settings.Logging.LogDirectory, settings.Logging.LogFilename);
                logging.Settings.FileLogging = settings.Logging.IncludeDateInFilename ? FileLoggingMode.FileWithDate : FileLoggingMode.SingleLogFile;
            }
            else
            {
                logging.Settings.FileLogging = FileLoggingMode.Disabled;
            }

            return logging;
        }

        private static void Shutdown(PosixSignalContext context, CancellationTokenSource tokenSource)
        {
            context.Cancel = true;
            try
            {
                tokenSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already shutting down.
            }
        }

        #endregion
    }
}
