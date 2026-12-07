using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;
using ModelContextProtocol.Client;
using Xunit;
using Xunit.Abstractions;

namespace Architectus.McpServer.Tests
{
    public sealed class McpServerProcessTests(ITestOutputHelper output)
    {
        private static string ServerFileName => OperatingSystem.IsWindows()
            ? "Architectus.McpServer.exe"
            : "Architectus.McpServer";

        [Fact]
        public async Task StdioClientDiscoversReadOnlyToolAndReceivesHealth()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = Path.Combine(".", ServerFileName),
                WorkingDirectory = AppContext.BaseDirectory
            });

            await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
            var serverInfo = client.ServerInfo;
            Assert.NotNull(serverInfo);
            Assert.Equal(ProtocolInfo.McpServerComponent, serverInfo.Name);
            output.WriteLine($"initialize: {serverInfo.Name}");

            var tool = Assert.Single(await client.ListToolsAsync(cancellationToken: timeout.Token));
            Assert.Equal("architectus_health", tool.Name);
            var readOnly = tool.ProtocolTool.Annotations?.ReadOnlyHint;
            Assert.True(readOnly);
            output.WriteLine($"tools/list: {tool.Name}, readOnlyHint={readOnly}");

            var result = await client.CallToolAsync(tool.Name, cancellationToken: timeout.Token);
            Assert.NotEqual(true, result.IsError);
            Assert.True(result.StructuredContent.HasValue);
            var health = result.StructuredContent.Value;
            output.WriteLine($"tools/call: {health.GetRawText()}");
            Assert.Equal(ProtocolInfo.McpServerComponent, health.GetProperty("component").GetString());
            Assert.Equal(ProtocolInfo.ProtocolVersion, health.GetProperty("protocolVersion").GetString());
            Assert.Equal("operational", health.GetProperty("serverStatus").GetString());
            Assert.False(health.GetProperty("revitConnected").GetBoolean());
            Assert.Equal("Disconnected", health.GetProperty("revitBridgeState").GetString());
        }

        [Theory]
        [InlineData("--version", ProtocolInfo.McpServerComponent + " " + ProtocolInfo.ProtocolVersion)]
        [InlineData("--health",
            "component=" + ProtocolInfo.McpServerComponent + ";protocol=" + ProtocolInfo.ProtocolVersion + ";state=Disconnected")]
        public async Task DiagnosticFlagExitsSuccessfully(string flag, string expectedOutput)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var startInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, ServerFileName))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add(flag);
            using var process = Process.Start(startInfo)!;

            try
            {
                var standardOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var standardError = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);

                var actualOutput = await standardOutput;
                var errorOutput = await standardError;
                output.WriteLine($"{flag}: exit={process.ExitCode}, stdout={actualOutput.TrimEnd()}, stderr={errorOutput.TrimEnd()}");
                Assert.Equal(0, process.ExitCode);
                Assert.Equal(expectedOutput + Environment.NewLine, actualOutput);
                Assert.Empty(errorOutput);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
        }
    }
}
