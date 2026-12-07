using System;
using System.ComponentModel;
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
