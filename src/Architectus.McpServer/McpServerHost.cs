using System;
using System.ComponentModel;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Architectus.McpServer
{
    /// <summary>
    /// Hospeda o servidor MCP por stdio e fornece o estado da ponte com o Revit.
    /// </summary>
    public sealed class McpServerHost
    {
        private const int DefaultActiveDocumentTimeoutMs = 1800;
        private const string ActiveDocumentTimeoutVariable = "ARCHITECTUS_ACTIVE_DOCUMENT_TIMEOUT_MS";
        private static readonly byte[] ActiveDocumentCommand = Encoding.UTF8.GetBytes(ProtocolInfo.ActiveDocumentCommand);

        public string ComponentName => ProtocolInfo.McpServerComponent;

        public string ProtocolVersion => ProtocolInfo.ProtocolVersion;

        public Task RunAsync()
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

            builder.Services
                .AddMcpServer(options =>
                {
                    options.ServerInfo = new Implementation
                    {
                        Name = ComponentName,
                        Version = typeof(McpServerHost).Assembly.GetName().Version!.ToString()
                    };
                })
                .WithStdioServerTransport()
                .WithTools(this);

            return builder.Build().RunAsync();
        }

        [McpServerTool(Name = "architectus_health", ReadOnly = true, UseStructuredContent = true)]
        [Description("Reports whether the Architectus MCP server is operational and whether the Revit bridge is connected.")]
        internal async Task<HealthResult> GetHealthAsync(CancellationToken cancellationToken = default)
        {
            var session = await RevitHealthProbe.QueryAsync(cancellationToken);
            var state = session is null ? BridgeHealthState.Disconnected : BridgeHealthState.Ready;
            return new HealthResult(
                ComponentName,
                ProtocolVersion,
                "operational",
                state == BridgeHealthState.Ready,
                state.ToString(),
                session is null ? null : new SessionResult(
                    session.SessionId, session.ProcessId, session.VersionName, session.SubVersionNumber,
                    session.VersionBuild, session.ProductVersion, session.StartedAtUtc));
        }

        [McpServerTool(Name = ProtocolInfo.ActiveDocumentTool, ReadOnly = true, UseStructuredContent = true)]
        [Description("Reports the active Revit document title and whether it is a family, or why a document could not be reported.")]
        internal async Task<ActiveDocumentResult> GetActiveDocumentAsync(CancellationToken cancellationToken = default)
        {
            int timeoutMs = int.TryParse(Environment.GetEnvironmentVariable(ActiveDocumentTimeoutVariable), out int configured)
                && configured > 0 ? configured : DefaultActiveDocumentTimeoutMs;
            var (connected, snapshot) = await RevitPipeClient.QueryAsync<RevitActiveDocumentSnapshot>(
                ActiveDocumentCommand, ProtocolInfo.MaxActiveDocumentResponseBytes, timeoutMs, cancellationToken);

            if (snapshot is null)
            {
                return connected ? ActiveDocumentResult.Unavailable : ActiveDocumentResult.Disconnected;
            }

            if (!ProtocolInfo.IsCompatibleVersion(snapshot.ProtocolVersion))
            {
                return ActiveDocumentResult.Disconnected;
            }

            return snapshot switch
            {
                { State: RevitActiveDocumentSnapshot.ActiveState, Title: not null, IsFamily: not null } =>
                    new(snapshot.State, snapshot.Title, snapshot.IsFamily, null),
                { State: RevitActiveDocumentSnapshot.NoActiveState, Title: null, IsFamily: null } =>
                    new(snapshot.State, null, null, null),
                { State: RevitActiveDocumentSnapshot.UnavailableState, Title: null, IsFamily: null } =>
                    ActiveDocumentResult.Unavailable,
                _ => ActiveDocumentResult.Disconnected
            };
        }

        internal sealed record ActiveDocumentResult(string State, string? Title, bool? IsFamily, string? Message)
        {
            public static ActiveDocumentResult Disconnected { get; } = new("Disconnected", null, null, null);

            public static ActiveDocumentResult Unavailable { get; } = new(
                RevitActiveDocumentSnapshot.UnavailableState, null, null,
                "The active document could not be queried at this time.");
        }

        internal sealed record HealthResult(
            string Component,
            string ProtocolVersion,
            string ServerStatus,
            bool RevitConnected,
            string RevitBridgeState,
            SessionResult? RevitSession);

        internal sealed record SessionResult(
            string SessionId,
            int ProcessId,
            string VersionName,
            string SubVersionNumber,
            string VersionBuild,
            string? ProductVersion,
            DateTimeOffset StartedAtUtc);
    }
}
