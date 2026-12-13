using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;
using Architectus.RevitAddin;
using ModelContextProtocol.Client;
using Xunit;
using Xunit.Abstractions;

namespace Architectus.McpServer.Tests
{
    public sealed partial class McpServerProcessTests(ITestOutputHelper output)
    {
        private const string PipeNameVariable = "ARCHITECTUS_HEALTH_PIPE_NAME";
        private const string TimeoutVariable = "ARCHITECTUS_HEALTH_TIMEOUT_MS";
        private const string HealthTool = "architectus_health";
        private const string HealthPrefix =
            "component=" + ProtocolInfo.McpServerComponent + ";protocol=" + ProtocolInfo.ProtocolVersion + ";state=";
        private static readonly byte[] Ping = "architectus_health\n"u8.ToArray();
        private readonly string _pipeName = "Architectus.Health.Tests." + Guid.NewGuid().ToString("N");

        private static string ServerFileName => OperatingSystem.IsWindows()
            ? "Architectus.McpServer.exe"
            : "Architectus.McpServer";

        [Fact]
        public async Task StdioClientDiscoversReadOnlyToolAndReportsAbsentBridge()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            Assert.NotNull(client.ServerInfo);
            Assert.Equal(ProtocolInfo.McpServerComponent, client.ServerInfo.Name);
            output.WriteLine($"initialize: {client.ServerInfo.Name}");

            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            Assert.Equal(new[] { ActiveDocumentTool, HealthTool, ProtocolInfo.ListLevelsTool }, tools.Select(tool => tool.Name).Order());
            foreach (var tool in tools)
            {
                Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint);
                Assert.NotNull(tool.ProtocolTool.OutputSchema);
                output.WriteLine($"tools/list: {tool.Name}, readOnlyHint=true");
            }

            AssertDisconnected(await CallHealthAsync(client, timeout.Token));
        }

        [Theory]
        [InlineData("--version", ProtocolInfo.McpServerComponent + " " + ProtocolInfo.ProtocolVersion)]
        [InlineData("--health", HealthPrefix + "Disconnected")]
        public async Task DiagnosticFlagExitsSuccessfully(string flag, string expectedOutput)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await AssertDiagnosticAsync(flag, expectedOutput, timeout.Token);
        }

        [Fact]
        public async Task ValidResponseReportsReadyInStdioAndCli()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();
            using var host = new RevitHealthPipeServer(_pipeName, session);
            AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
            await AssertDiagnosticAsync("--health", HealthPrefix + "Ready", timeout.Token);
        }

        [Fact]
        public async Task AddinListenersSupportReconnectsCoexistenceAndShutdown()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var first = CreateSession().ToSnapshot();
            var second = CreateSession().ToSnapshot();
            using (var firstHost = new RevitHealthPipeServer(_pipeName, first))
            {
                AssertReady(await CallHealthAsync(client, timeout.Token), first.SessionId, first.ProcessId);
                using (var secondHost = new RevitHealthPipeServer(_pipeName, second))
                {
                    var responses = await Task.WhenAll(Enumerable.Range(0, 12)
                        .Select(_ => CallHealthAsync(client, timeout.Token)));
                    foreach (var response in responses)
                    {
                        var id = response.GetProperty("revitSession").GetProperty("sessionId").GetString();
                        Assert.Contains(id, new[] { first.SessionId, second.SessionId });
                        AssertReady(response, id!, first.ProcessId);
                    }

                    firstHost.Dispose();
                    for (int i = 0; i < 4; i++)
                    {
                        AssertReady(await CallHealthAsync(client, timeout.Token), second.SessionId, second.ProcessId);
                    }

                    using var idleClient = new NamedPipeClientStream(
                        ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await idleClient.ConnectAsync(timeout.Token);
                    secondHost.Dispose();
                }
            }

            // Reabre o nome com instância exclusiva, inclusive após encerrar um host com cliente ocioso.
            using (Listen())
            {
                output.WriteLine("O nome do pipe foi liberado após o encerramento dos listeners.");
            }

            AssertDisconnected(await CallHealthAsync(client, timeout.Token));
        }

        [Theory]
        [InlineData("incompatible")]
        [InlineData("invalid-json")]
        [InlineData("invalid-session-id")]
        [InlineData("invalid-process-id")]
        [InlineData("oversized")]
        public async Task InvalidResponseReportsDisconnected(string reason)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            byte[] response = reason switch
            {
                "incompatible" => Encode(CreateSession(protocolVersion: "99.0.0")),
                "invalid-json" => "{\n"u8.ToArray(),
                "invalid-session-id" => Encode(CreateSession(sessionId: Guid.Empty.ToString("D"))),
                "invalid-process-id" => Encode(CreateSession(processId: 0)),
                "oversized" => Encode(CreateSession(), new string(' ', ProtocolInfo.MaxHealthResponseBytes)),
                _ => throw new ArgumentOutOfRangeException(nameof(reason))
            };

            using var pipe = Listen();
            var reply = ReplyAsync(pipe, response, timeout.Token);
            AssertDisconnected(await CallHealthAsync(client, timeout.Token));
            await reply;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TimedOutResponseDoesNotInterruptSameMcpServer(bool sendPartialResponse)
        {
            const int pipeTimeoutMs = 200;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token, pipeTimeoutMs);
            var session = CreateSession();

            using (var stalled = Listen())
            {
                var elapsed = Stopwatch.StartNew();
                var pendingHealth = CallHealthAsync(client, timeout.Token);
                await ReceivePingAsync(stalled, timeout.Token);
                if (sendPartialResponse)
                {
                    var response = Encode(session);
                    await stalled.WriteAsync(response.AsMemory(0, response.Length - 1), timeout.Token);
                }

                var health = await pendingHealth;
                output.WriteLine($"200 ms pipe deadline, tools/call elapsed: {elapsed.ElapsedMilliseconds} ms");
                Assert.InRange(elapsed.ElapsedMilliseconds, 150, 1500);
                AssertDisconnected(health);
            }

            using var responsive = Listen();
            var reply = ReplyAsync(responsive, Encode(session), timeout.Token);
            AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
            await reply;
        }

        private async Task<McpClient> StartMcpAsync(
            CancellationToken cancellationToken, int pipeTimeoutMs = 750, int documentTimeoutMs = 1800, int levelsTimeoutMs = 1800)
        {
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = Path.Combine(".", ServerFileName),
                WorkingDirectory = AppContext.BaseDirectory,
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    [PipeNameVariable] = _pipeName,
                    [TimeoutVariable] = pipeTimeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["ARCHITECTUS_ACTIVE_DOCUMENT_TIMEOUT_MS"] =
                        documentTimeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["ARCHITECTUS_LIST_LEVELS_TIMEOUT_MS"] =
                        levelsTimeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture)
                },
                StandardErrorLines = line => output.WriteLine($"stderr: {line}")
            });

            return await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
        }

        private async Task<JsonElement> CallHealthAsync(McpClient client, CancellationToken cancellationToken)
        {
            var result = await client.CallToolAsync(HealthTool, cancellationToken: cancellationToken);
            Assert.NotEqual(true, result.IsError);
            Assert.True(result.StructuredContent.HasValue);
            var health = result.StructuredContent.Value;
            output.WriteLine($"tools/call: {health.GetRawText()}");
            Assert.Equal(ProtocolInfo.McpServerComponent, health.GetProperty("component").GetString());
            Assert.Equal(ProtocolInfo.ProtocolVersion, health.GetProperty("protocolVersion").GetString());
            Assert.Equal("operational", health.GetProperty("serverStatus").GetString());
            return health;
        }

        private async Task AssertDiagnosticAsync(string flag, string expectedOutput, CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, ServerFileName))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add(flag);
            startInfo.Environment[PipeNameVariable] = _pipeName;
            startInfo.Environment[TimeoutVariable] = "750";
            using var process = Process.Start(startInfo)!;

            try
            {
                var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
                var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
                await process.WaitForExitAsync(cancellationToken);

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

        private NamedPipeServerStream Listen() => new(
            _pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, inBufferSize: 0, outBufferSize: 8192);

        private static async Task ReceivePingAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
        {
            await pipe.WaitForConnectionAsync(cancellationToken);
            var request = new byte[Ping.Length];
            await pipe.ReadExactlyAsync(request, cancellationToken);
            Assert.Equal(Ping, request);
        }

        private static async Task ReplyAsync(NamedPipeServerStream pipe, byte[] response, CancellationToken cancellationToken)
        {
            await ReceivePingAsync(pipe, cancellationToken);
            await pipe.WriteAsync(response, cancellationToken);
        }

        private static TestSession CreateSession(
            string protocolVersion = ProtocolInfo.ProtocolVersion, string? sessionId = null, int? processId = null) =>
            new(sessionId ?? Guid.NewGuid().ToString("D"), processId ?? Environment.ProcessId, protocolVersion);

        private static byte[] Encode(TestSession session, string prefix = "") =>
            Encoding.UTF8.GetBytes(prefix + JsonSerializer.Serialize(session, JsonSerializerOptions.Web) + "\n");

        private static void AssertDisconnected(JsonElement health)
        {
            Assert.False(health.GetProperty("revitConnected").GetBoolean());
            Assert.Equal("Disconnected", health.GetProperty("revitBridgeState").GetString());
            Assert.Equal(JsonValueKind.Null, health.GetProperty("revitSession").ValueKind);
        }

        private static void AssertReady(JsonElement health, string sessionId, int processId)
        {
            Assert.True(health.GetProperty("revitConnected").GetBoolean());
            Assert.Equal("Ready", health.GetProperty("revitBridgeState").GetString());
            var session = health.GetProperty("revitSession");
            Assert.Equal(sessionId, session.GetProperty("sessionId").GetString());
            Assert.Equal(processId, session.GetProperty("processId").GetInt32());
            Assert.Equal("Autodesk Revit 2027", session.GetProperty("versionName").GetString());
            Assert.Equal("2027.4", session.GetProperty("subVersionNumber").GetString());
            Assert.Equal("20261102_1315(x64)", session.GetProperty("versionBuild").GetString());
            Assert.Equal("27.4.0.31", session.GetProperty("productVersion").GetString());
            Assert.Equal(TestSession.Start, session.GetProperty("startedAtUtc").GetDateTimeOffset());
        }

        private sealed record TestSession(string SessionId, int ProcessId, string ProtocolVersion)
        {
            public static DateTimeOffset Start { get; } = new(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
            public DateTimeOffset StartedAtUtc => Start;
            public string ProcessName => "Revit";
            public string AddinName => "Architectus Revit Bridge";
            public string AddinId => "7F6E5D4C-3B2A-4190-8A7B-6C5D4E3F2A10";
            public string VersionName => "Autodesk Revit 2027";
            public string VersionNumber => "2027";
            public string SubVersionNumber => "2027.4";
            public string VersionBuild => "20261102_1315(x64)";
            public string Language => "English_USA";
            public string FileVersion => "27.4.0.31";
            public string ProductVersion => "27.4.0.31";

            public RevitSessionIdentity ToSnapshot() => new(
                SessionId, ProcessId, ProcessName, StartedAtUtc, ProtocolVersion, AddinName, AddinId, VersionName,
                VersionNumber, SubVersionNumber, VersionBuild, Language, FileVersion, ProductVersion);
        }
    }
}
