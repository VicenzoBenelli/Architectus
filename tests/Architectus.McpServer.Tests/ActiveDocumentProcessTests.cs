using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;
using Architectus.RevitAddin;
using ModelContextProtocol.Client;
using Xunit;

namespace Architectus.McpServer.Tests
{
    public sealed partial class McpServerProcessTests
    {
        private const string ActiveDocumentTool = "architectus_active_document";
        private static readonly byte[] DocumentCommand = "architectus_active_document\n"u8.ToArray();

        [Fact]
        public async Task BridgeKeepsHealthReadyWhenExternalEventCreationFails()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();
            const string failure = "Falha injetada em ExternalEvent.Create";
            using var diagnostics = new StringWriter();
            using var listener = new TextWriterTraceListener(diagnostics);
            Trace.Listeners.Add(listener);
            try
            {
                using var bridge = new RevitBridgeSession(
                    _pipeName, session,
                    () => throw new InvalidOperationException(failure),
                    (_, _) => throw new InvalidOperationException(failure));

                var health = await CallHealthAsync(client, timeout.Token);
                AssertReady(health, session.SessionId, session.ProcessId);
                var document = await CallDocumentAsync(client, timeout.Token);
                AssertDocument(document, "Unavailable");
                AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);

                var trace = diagnostics.ToString();
                Assert.Contains(session.SessionId, trace);
                Assert.Contains(nameof(InvalidOperationException), trace);
                Assert.Contains(failure, trace);
                output.WriteLine($"Saúde: {health.GetRawText()}");
                output.WriteLine($"Documento: {document.GetRawText()}");
                output.WriteLine(trace);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
            }
        }

        [Fact]
        public async Task ActiveDocumentReportsDisconnectedWhenNoBridgeAccepts()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token, documentTimeoutMs: 200);
            AssertDocument(await CallDocumentAsync(client, timeout.Token), "Disconnected");
        }

        [Theory]
        [InlineData("NoActiveDocument", null, null)]
        [InlineData("ActiveDocument", "Amostra proj. arquitetura", false)]
        [InlineData("ActiveDocument", "Família de portas", true)]
        [InlineData("ActiveDocument", "", false)]
        public async Task ActiveDocumentReportsSnapshot(string state, string? title, bool? isFamily)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var snapshot = title is null ? RevitActiveDocumentSnapshot.NoActiveDocument
                : RevitActiveDocumentSnapshot.Active(title, isFamily!.Value);
            using var bridge = new RevitHealthPipeServer(
                _pipeName, CreateSession().ToSnapshot(), _ => Task.FromResult(snapshot));
            AssertDocument(await CallDocumentAsync(client, timeout.Token), state, title, isFamily);
        }

        [Fact]
        public async Task ActiveDocumentTracksChangesOnSameMcpServer()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var snapshot = RevitActiveDocumentSnapshot.NoActiveDocument;
            using var bridge = new RevitHealthPipeServer(
                _pipeName, CreateSession().ToSnapshot(), _ => Task.FromResult(Volatile.Read(ref snapshot)));

            AssertDocument(await CallDocumentAsync(client, timeout.Token), "NoActiveDocument");
            Volatile.Write(ref snapshot, RevitActiveDocumentSnapshot.Active("Projeto A", false));
            AssertDocument(await CallDocumentAsync(client, timeout.Token), "ActiveDocument", "Projeto A", false);
            Volatile.Write(ref snapshot, RevitActiveDocumentSnapshot.Active("Projeto B", false));
            AssertDocument(await CallDocumentAsync(client, timeout.Token), "ActiveDocument", "Projeto B", false);
            Volatile.Write(ref snapshot, RevitActiveDocumentSnapshot.Active("Família A", true));
            AssertDocument(await CallDocumentAsync(client, timeout.Token), "ActiveDocument", "Família A", true);
            Volatile.Write(ref snapshot, RevitActiveDocumentSnapshot.NoActiveDocument);
            AssertDocument(await CallDocumentAsync(client, timeout.Token), "NoActiveDocument");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task BusyDocumentQueriesKeepHealthReadyAndMcpServerRecovers(bool bridgeReportsUnavailable)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            int deadlineMs = bridgeReportsUnavailable ? 1800 : 200;
            int occupiedCount = bridgeReportsUnavailable ? 3 : 1;
            await using var client = await StartMcpAsync(timeout.Token, documentTimeoutMs: deadlineMs);
            var session = CreateSession().ToSnapshot();
            var allOccupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int started = 0;
            using var bridge = new RevitHealthPipeServer(_pipeName, session, async stopping =>
            {
                int query = Interlocked.Increment(ref started);
                if (query <= occupiedCount)
                {
                    if (query == occupiedCount)
                    {
                        allOccupied.TrySetResult();
                    }

                    await release.Task.WaitAsync(stopping);
                    return RevitActiveDocumentSnapshot.Unavailable;
                }

                return RevitActiveDocumentSnapshot.Active("Projeto após expiração", false);
            });

            try
            {
                var elapsed = Stopwatch.StartNew();
                var queries = new Task<JsonElement>[occupiedCount];
                for (int i = 0; i < queries.Length; i++)
                {
                    queries[i] = CallDocumentAsync(client, timeout.Token);
                }

                var pending = Task.WhenAll(queries);
                await allOccupied.Task.WaitAsync(timeout.Token);
                AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
                if (bridgeReportsUnavailable)
                {
                    Assert.False(pending.IsCompleted);
                    release.SetResult();
                }

                foreach (var result in await pending)
                {
                    AssertDocument(result, "Unavailable");
                }

                if (!bridgeReportsUnavailable)
                {
                    output.WriteLine($"Prazo de pipe {deadlineMs} ms, consultas concluídas em {elapsed.ElapsedMilliseconds} ms");
                    Assert.InRange(elapsed.ElapsedMilliseconds, 150, 1500);
                }
            }
            finally
            {
                release.TrySetResult();
            }

            AssertDocument(await CallDocumentAsync(client, timeout.Token), "ActiveDocument", "Projeto após expiração", false);
            AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
        }

        [Theory]
        [InlineData("")]
        [InlineData("{\"protocolVersion\":\"0.1.0\",\"state\":\"NoActiveDocument\"")]
        public async Task AcceptedPipeThatClosesWithoutACompleteFrameReportsUnavailable(string partialResponse)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            using var pipe = Listen();
            var pending = CallDocumentAsync(client, timeout.Token);
            await ReceiveDocumentCommandAsync(pipe, timeout.Token);
            if (partialResponse.Length > 0)
            {
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(partialResponse), timeout.Token);
                await pipe.FlushAsync(timeout.Token);
            }

            pipe.Dispose();
            AssertDocument(await pending, "Unavailable");
        }

        [Theory]
        [InlineData("incompatible")]
        [InlineData("invalid-json")]
        [InlineData("invalid-utf8")]
        [InlineData("missing-title")]
        [InlineData("missing-family")]
        [InlineData("contradictory")]
        [InlineData("unknown-state")]
        [InlineData("duplicate-state")]
        [InlineData("oversized")]
        public async Task InvalidActiveDocumentPayloadReportsDisconnectedAndMcpServerRecovers(string reason)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            const string version = ProtocolInfo.ProtocolVersion;
            string response = reason switch
            {
                "incompatible" => """{"protocolVersion":"99.0.0","state":"NoActiveDocument","title":null,"isFamily":null}""",
                "invalid-json" => "{",
                "invalid-utf8" => $$"""{"protocolVersion":"{{version}}","state":"ActiveDocument","title":"?","isFamily":false}""",
                "missing-title" => $$"""{"protocolVersion":"{{version}}","state":"NoActiveDocument","isFamily":null}""",
                "missing-family" => $$"""{"protocolVersion":"{{version}}","state":"ActiveDocument","title":"Projeto"}""",
                "contradictory" => $$"""{"protocolVersion":"{{version}}","state":"NoActiveDocument","title":"Projeto","isFamily":false}""",
                "unknown-state" => $$"""{"protocolVersion":"{{version}}","state":"Unknown","title":null,"isFamily":null}""",
                "duplicate-state" => $$"""{"protocolVersion":"{{version}}","state":"Unknown","state":"NoActiveDocument","title":null,"isFamily":null}""",
                "oversized" => new string(' ', ProtocolInfo.MaxActiveDocumentResponseBytes),
                _ => throw new ArgumentOutOfRangeException(nameof(reason))
            };

            using (var pipe = Listen())
            {
                var pending = CallDocumentAsync(client, timeout.Token);
                await ReceiveDocumentCommandAsync(pipe, timeout.Token);
                var bytes = Encoding.UTF8.GetBytes(response + "\n");
                if (reason == "invalid-utf8")
                {
                    bytes[Array.IndexOf(bytes, (byte)'?')] = 0xFF;
                }

                await pipe.WriteAsync(bytes, timeout.Token);
                AssertDocument(await pending, "Disconnected");
            }

            using var bridge = new RevitHealthPipeServer(
                _pipeName, CreateSession().ToSnapshot(), _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument));
            AssertDocument(await CallDocumentAsync(client, timeout.Token), "NoActiveDocument");
        }

        private static async Task ReceiveDocumentCommandAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
        {
            await pipe.WaitForConnectionAsync(cancellationToken);
            var request = new byte[DocumentCommand.Length];
            await pipe.ReadExactlyAsync(request, cancellationToken);
            Assert.Equal(DocumentCommand, request);
        }

        private async Task<JsonElement> CallDocumentAsync(McpClient client, CancellationToken cancellationToken)
        {
            var result = await client.CallToolAsync(ActiveDocumentTool, cancellationToken: cancellationToken);
            Assert.NotEqual(true, result.IsError);
            Assert.True(result.StructuredContent.HasValue);
            var document = result.StructuredContent.Value;
            output.WriteLine($"tools/call {ActiveDocumentTool}: {document.GetRawText()}");
            return document;
        }

        private static void AssertDocument(JsonElement document, string state, string? title = null, bool? isFamily = null)
        {
            Assert.Equal(state, document.GetProperty("state").GetString());
            Assert.Equal(title, document.GetProperty("title").GetString());
            var family = document.GetProperty("isFamily");
            if (isFamily is null)
            {
                Assert.Equal(JsonValueKind.Null, family.ValueKind);
            }
            else
            {
                Assert.Equal(isFamily.Value, family.GetBoolean());
            }

            if (state == "Unavailable")
            {
                Assert.False(string.IsNullOrWhiteSpace(document.GetProperty("message").GetString()));
            }
        }
    }
}
