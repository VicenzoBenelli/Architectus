using System;
using System.ComponentModel;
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

        public BridgeHealthStatus GetStartupStatus()
        {
            return new BridgeHealthStatus(
                BridgeHealthState.Disconnected,
                ProtocolInfo.ProtocolVersion,
                DateTimeOffset.UtcNow,
                "Revit bridge is disconnected.");
        }

        [McpServerTool(Name = "architectus_health", ReadOnly = true, UseStructuredContent = true)]
        [Description("Reports whether the Architectus MCP server is operational and whether the Revit bridge is connected.")]
        private HealthResult GetHealth()
        {
            var bridgeStatus = GetStartupStatus();
            return new HealthResult(
                ComponentName,
                bridgeStatus.ProtocolVersion,
                "operational",
                bridgeStatus.State == BridgeHealthState.Ready,
                bridgeStatus.State.ToString());
        }

        private sealed record HealthResult(
            string Component,
            string ProtocolVersion,
            string ServerStatus,
            bool RevitConnected,
            string RevitBridgeState);
    }
}
