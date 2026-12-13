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
    public sealed partial class McpServerProcessTests
    {
        private const string ListLevelsTool = "architectus_list_levels";
        private static readonly byte[] LevelsCommand = "architectus_list_levels\n"u8.ToArray();

        [Fact]
        public async Task ListLevelsToolIsDiscoveredAndReadOnly()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            var listLevelsTool = Assert.Single(tools, t => t.Name == ListLevelsTool);
            Assert.True(listLevelsTool.ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.NotNull(listLevelsTool.ProtocolTool.OutputSchema);
        }

        [Fact]
        public async Task ListLevelsReportsDisconnectedWhenNoBridgeAccepts()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token, levelsTimeoutMs: 200);
            var result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Disconnected");
        }

        [Theory]
        [InlineData("NoActiveDocument")]
        [InlineData("Success")]
        [InlineData("FamilyDocument")]
        public async Task ListLevelsReportsSnapshot(string state)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            RevitLevelsSnapshot snapshot = state switch
            {
                "NoActiveDocument" => RevitLevelsSnapshot.NoActiveDocument(session.SessionId, session.ProcessId),
                "FamilyDocument" => RevitLevelsSnapshot.FamilyDocument(session.SessionId, session.ProcessId, "Família de teste"),
                "Success" => CreateSampleLevelsSnapshot(session),
                _ => throw new ArgumentOutOfRangeException(nameof(state))
            };

            using var bridge = new RevitHealthPipeServer(
                _pipeName, session, _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument), _ => Task.FromResult(snapshot));

            var result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, state, snapshot);
        }

        [Fact]
        public async Task ListLevelsTracksChangesOnSameMcpServer()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            var snapshot = RevitLevelsSnapshot.NoActiveDocument(session.SessionId, session.ProcessId);
            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(Volatile.Read(ref snapshot)));

            var result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "NoActiveDocument", snapshot);

            Volatile.Write(ref snapshot, CreateSampleLevelsSnapshot(session));
            result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Success", snapshot);

            Volatile.Write(ref snapshot, RevitLevelsSnapshot.FamilyDocument(session.SessionId, session.ProcessId, "Nova família"));
            result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "FamilyDocument", snapshot);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task BusyLevelsQueriesKeepHealthReadyAndMcpServerRecovers(bool bridgeReportsUnavailable)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            int deadlineMs = bridgeReportsUnavailable ? 1800 : 200;
            int occupiedCount = bridgeReportsUnavailable ? 3 : 1;
            await using var client = await StartMcpAsync(timeout.Token, levelsTimeoutMs: deadlineMs);
            var session = CreateSession().ToSnapshot();
            var allOccupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int started = 0;
            using var bridge = new RevitHealthPipeServer(_pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                async stopping =>
                {
                    int query = Interlocked.Increment(ref started);
                    if (query <= occupiedCount)
                    {
                        if (query == occupiedCount)
                        {
                            allOccupied.TrySetResult();
                        }

                        await release.Task.WaitAsync(stopping);
                        return RevitLevelsSnapshot.Unavailable;
                    }

                    return CreateSampleLevelsSnapshot(session);
                });

            try
            {
                var elapsed = Stopwatch.StartNew();
                var queries = new Task<JsonElement>[occupiedCount];
                for (int i = 0; i < queries.Length; i++)
                {
                    queries[i] = CallLevelsAsync(client, timeout.Token);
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
                    AssertLevels(result, "Unavailable");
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

            var finalResult = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(finalResult, "Success");
            AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
        }

        [Theory]
        [InlineData("")]
        [InlineData("{\"protocolVersion\":\"0.1.0\",\"state\":\"NoActiveDocument\"")]
        public async Task AcceptedPipeThatClosesWithoutACompleteFrameReportsUnavailable_Levels(string partialResponse)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            using var pipe = Listen();
            var pending = CallLevelsAsync(client, timeout.Token);
            await ReceiveLevelsCommandAsync(pipe, timeout.Token);
            if (partialResponse.Length > 0)
            {
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(partialResponse), timeout.Token);
                await pipe.FlushAsync(timeout.Token);
            }

            pipe.Dispose();
            AssertLevels(await pending, "Unavailable");
        }

        [Theory]
        [InlineData("incompatible")]
        [InlineData("invalid-json")]
        [InlineData("invalid-utf8")]
        [InlineData("missing-session")]
        [InlineData("missing-process")]
        [InlineData("missing-title")]
        [InlineData("missing-unit")]
        [InlineData("missing-elevation-ref")]
        [InlineData("negative-total")]
        [InlineData("stories-exceed-total")]
        [InlineData("levels-count-mismatch")]
        [InlineData("unknown-state")]
        [InlineData("oversized")]
        public async Task InvalidLevelsPayloadReportsDisconnectedAndMcpServerRecovers(string reason)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            const string version = ProtocolInfo.ProtocolVersion;
            string response = reason switch
            {
                "incompatible" => """{"protocolVersion":"99.0.0","state":"Success","sessionId":"00000000-0000-0000-0000-000000000000","processId":1234,"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":0,"buildingStoryLevels":0,"levels":[]}""",
                "invalid-json" => "{",
                "invalid-utf8" => $$"""{"protocolVersion":"{{version}}","state":"Success","sessionId":"{{Guid.NewGuid():D}}","processId":1234,"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":1,"buildingStoryLevels":1,"levels":[{"elementId":1,"uniqueId":"test","name":"?","elevationMeters":0,"isBuildingStory":true}]}""",
                "missing-session" => $$"""{"protocolVersion":"{{version}}","state":"Success","processId":1234,"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":0,"buildingStoryLevels":0,"levels":[]}""",
                "missing-process" => $$"""{"protocolVersion":"{{version}}","state":"Success","sessionId":"{{Guid.NewGuid():D}}","documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":0,"buildingStoryLevels":0,"levels":[]}""",
                "missing-title" => $$"""{"protocolVersion":"{{version}}","state":"Success","sessionId":"{{Guid.NewGuid():D}}","processId":1234,"unit":"meters","elevationReference":"ProjectElevation","totalLevels":0,"buildingStoryLevels":0,"levels":[]}""",
                "missing-unit" => $$"""{"protocolVersion":"{{version}}","state":"Success","sessionId":"{{Guid.NewGuid():D}}","processId":1234,"documentTitle":"Projeto","elevationReference":"ProjectElevation","totalLevels":0,"buildingStoryLevels":0,"levels":[]}""",
                "missing-elevation-ref" => $$"""{"protocolVersion":"{{version}}","state":"Success","sessionId":"{{Guid.NewGuid():D}}","processId":1234,"documentTitle":"Projeto","unit":"meters","totalLevels":0,"buildingStoryLevels":0,"levels":[]}""",
                "negative-total" => $$"""{"protocolVersion":"{{version}}","state":"Success","sessionId":"{{Guid.NewGuid():D}}","processId":1234,"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":-1,"buildingStoryLevels":0,"levels":[]}""",
                "stories-exceed-total" => $$"""{"protocolVersion":"{{version}}","state":"Success","sessionId":"{{Guid.NewGuid():D}}","processId":1234,"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":1,"buildingStoryLevels":2,"levels":[]}""",
                "levels-count-mismatch" => $$"""{"protocolVersion":"{{version}}","state":"Success","sessionId":"{{Guid.NewGuid():D}}","processId":1234,"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":1,"buildingStoryLevels":0,"levels":[]}""",
                "unknown-state" => $$"""{"protocolVersion":"{{version}}","state":"Unknown","sessionId":"{{Guid.NewGuid():D}}","processId":1234,"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":0,"buildingStoryLevels":0,"levels":[]}""",
                "oversized" => new string(' ', ProtocolInfo.MaxListLevelsResponseBytes),
                _ => throw new ArgumentOutOfRangeException(nameof(reason))
            };

            using (var pipe = Listen())
            {
                var pending = CallLevelsAsync(client, timeout.Token);
                await ReceiveLevelsCommandAsync(pipe, timeout.Token);
                var bytes = Encoding.UTF8.GetBytes(response + "\n");
                if (reason == "invalid-utf8")
                {
                    bytes[Array.IndexOf(bytes, (byte)'?')] = 0xFF;
                }

                await pipe.WriteAsync(bytes, timeout.Token);
                AssertLevels(await pending, "Disconnected");
            }

            using var bridge = new RevitHealthPipeServer(
                _pipeName, CreateSession().ToSnapshot(),
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(CreateSampleLevelsSnapshot(CreateSession().ToSnapshot())));
            AssertLevels(await CallLevelsAsync(client, timeout.Token), "Success");
        }

        [Fact]
        public async Task ConcurrentLevelsQueriesAllRespond()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();
            var snapshot = CreateSampleLevelsSnapshot(session);
            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(snapshot));

            const int concurrency = 5;
            var tasks = new Task<JsonElement>[concurrency];
            for (int i = 0; i < concurrency; i++)
            {
                tasks[i] = CallLevelsAsync(client, timeout.Token);
            }

            var results = await Task.WhenAll(tasks);
            foreach (var result in results)
            {
                AssertLevels(result, "Success", snapshot);
            }

            AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
        }

        [Fact]
        public async Task HealthRemainsReadyDuringLevelsQuery()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token, levelsTimeoutMs: 1800);
            var session = CreateSession().ToSnapshot();
            var allOccupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int started = 0;
            using var bridge = new RevitHealthPipeServer(_pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                async stopping =>
                {
                    int query = Interlocked.Increment(ref started);
                    if (query == 1)
                    {
                        allOccupied.TrySetResult();
                        await release.Task.WaitAsync(stopping);
                        return RevitLevelsSnapshot.Unavailable;
                    }
                    return CreateSampleLevelsSnapshot(session);
                });

            var levelsTask = CallLevelsAsync(client, timeout.Token);
            await allOccupied.Task.WaitAsync(timeout.Token);

            // Health deve continuar respondendo Ready enquanto a consulta de níveis está ocupada
            var health = await CallHealthAsync(client, timeout.Token);
            AssertReady(health, session.SessionId, session.ProcessId);

            release.SetResult();
            AssertLevels(await levelsTask, "Unavailable");

            // Health ainda Ready após recuperação
            AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
        }

        [Fact]
        public async Task FiveSuspendedLevelsQueriesPlusOneDocumentQueryHealthReadyBeforeRelease()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var client = await StartMcpAsync(timeout.Token, levelsTimeoutMs: 10000, documentTimeoutMs: 10000);
            var session = CreateSession().ToSnapshot();

            var allLevelsOccupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allDocumentOccupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLevels = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDocument = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            int levelsStarted = 0;
            int documentStarted = 0;

            using var bridge = new RevitHealthPipeServer(_pipeName, session,
                async stopping =>
                {
                    int query = Interlocked.Increment(ref documentStarted);
                    if (query == 1)
                    {
                        allDocumentOccupied.TrySetResult();
                        await releaseDocument.Task.WaitAsync(stopping);
                        return RevitActiveDocumentSnapshot.Active("Documento de teste", false);
                    }
                    return RevitActiveDocumentSnapshot.NoActiveDocument;
                },
                async stopping =>
                {
                    int query = Interlocked.Increment(ref levelsStarted);
                    if (query <= 5)
                    {
                        if (query == 5)
                        {
                            allLevelsOccupied.TrySetResult();
                        }
                        await releaseLevels.Task.WaitAsync(stopping);
                        return CreateSampleLevelsSnapshot(session);
                    }
                    return CreateSampleLevelsSnapshot(session);
                });

            try
            {
                // Iniciar 5 consultas de níveis + 1 consulta de documento simultaneamente
                var levelsTasks = new Task<JsonElement>[5];
                for (int i = 0; i < 5; i++)
                {
                    levelsTasks[i] = CallLevelsAsync(client, timeout.Token);
                }
                var documentTask = CallDocumentAsync(client, timeout.Token);

                // Aguardar todas as 6 entrarem (5 níveis + 1 documento)
                await Task.WhenAll(allLevelsOccupied.Task, allDocumentOccupied.Task).WaitAsync(timeout.Token);

                // Health deve estar Ready ANTES de liberar
                var healthBeforeRelease = await CallHealthAsync(client, timeout.Token);
                AssertReady(healthBeforeRelease, session.SessionId, session.ProcessId);

                // Liberar todas
                releaseLevels.SetResult();
                releaseDocument.SetResult();

                // Aguardar conclusão
                var levelsResults = await Task.WhenAll(levelsTasks);
                var documentResult = await documentTask;

                // Verificar: 5 Success para níveis
                foreach (var result in levelsResults)
                {
                    AssertLevels(result, "Success");
                }

                // Verificar: documento OK
                AssertDocument(documentResult, "ActiveDocument", "Documento de teste", false);

                // Health ainda Ready após liberar
                AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
            }
            finally
            {
                releaseLevels.TrySetResult();
                releaseDocument.TrySetResult();
            }
        }

        [Fact]
        public async Task ListLevelsEmptyProjectReturnsSuccessWithEmptyList()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            var snapshot = CreateEmptyProjectSnapshot(session);
            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(snapshot));

            var result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Success", snapshot);
            Assert.Equal(0, result.GetProperty("totalLevels").GetInt32());
            Assert.Equal(0, result.GetProperty("buildingStoryLevels").GetInt32());
            Assert.Equal(0, result.GetProperty("levels").GetArrayLength());
        }

        [Fact]
        public async Task ListLevelsTieInvertedElementIdOrdersByElementIdAscending()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            // Snapshot com elementIds INVERTIDOS para mesma elevação (200 antes de 100)
            // A função de produção RevitLevelsSnapshot.OrderLevels deve ordenar corretamente
            var levels = new List<RevitLevelInfo>
            {
                RevitLevelInfo.Create(200, "level-high-id", "Level High ID", 3.048, true),   // elementId maior - vem primeiro no input
                RevitLevelInfo.Create(100, "level-low-id", "Level Low ID", 3.048, true)     // elementId menor
            };
            var snapshot = RevitLevelsSnapshot.Success(session.SessionId, session.ProcessId, "Projeto com empate", levels);

            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(snapshot));

            var result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Success", snapshot);

            // Verificar que o desempate colocou elementId 100 antes de 200 (ordenação da função de produção)
            var levelsArray = result.GetProperty("levels");
            Assert.Equal(100, levelsArray[0].GetProperty("elementId").GetInt64());
            Assert.Equal(200, levelsArray[1].GetProperty("elementId").GetInt64());
        }

        [Fact]
        public async Task ListLevelsWrongOrderingReturnsDisconnectedAndRecovers()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            // JSON com ordenação INCORRETA (elementId 200 antes de 100 para mesma elevação)
            // Criado manualmente para não passar pela ordenação do Success factory
            var badJson = $$"""
                {"protocolVersion":"{{ProtocolInfo.ProtocolVersion}}","state":"Success","sessionId":"{{session.SessionId}}","processId":{{session.ProcessId}},"documentTitle":"Projeto com ordenação errada","unit":"meters","elevationReference":"ProjectElevation","totalLevels":2,"buildingStoryLevels":2,"levels":[{"elementId":200,"uniqueId":"level-high-id","name":"Level High ID","elevationMeters":3.048,"isBuildingStory":true},{"elementId":100,"uniqueId":"level-low-id","name":"Level Low ID","elevationMeters":3.048,"isBuildingStory":true}]}
                """;

            using (var pipe = Listen())
            {
                var pending = CallLevelsAsync(client, timeout.Token);
                await ReceiveLevelsCommandAsync(pipe, timeout.Token);
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(badJson + "\n"), timeout.Token);
                var result = await pending;
                Assert.Equal("Disconnected", result.GetProperty("state").GetString());
            }

            // Verificar recuperação no mesmo processo MCP
            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(CreateSampleLevelsSnapshot(session)));
            var recovered = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(recovered, "Success");
            AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
        }

        [Fact]
        public async Task ListLevelsNegativeElevationsPreservesSignAndOrder()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            var snapshot = CreateNegativeElevationsSnapshot(session);
            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(snapshot));

            var result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Success", snapshot);

            var levelsArray = result.GetProperty("levels");
            Assert.Equal(4, levelsArray.GetArrayLength());
            // Verificar ordem: -6.096, -3.048, 0.0, 1.524
            Assert.Equal(-6.096, levelsArray[0].GetProperty("elevationMeters").GetDouble());
            Assert.Equal(-3.048, levelsArray[1].GetProperty("elevationMeters").GetDouble());
            Assert.Equal(0.0, levelsArray[2].GetProperty("elevationMeters").GetDouble());
            Assert.Equal(1.524, levelsArray[3].GetProperty("elevationMeters").GetDouble());
        }

        [Fact]
        public async Task ListLevelsNullClassificationReturnsNullNotFalse()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            var snapshot = CreateNullClassificationSnapshot(session);
            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(snapshot));

            var result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Success", snapshot);

            var levelsArray = result.GetProperty("levels");
            Assert.Equal(3, levelsArray.GetArrayLength());
            // Primeiro: true, Segundo: false, Terceiro: null
            Assert.True(levelsArray[0].GetProperty("isBuildingStory").GetBoolean());
            Assert.False(levelsArray[1].GetProperty("isBuildingStory").GetBoolean());
            Assert.Equal(JsonValueKind.Null, levelsArray[2].GetProperty("isBuildingStory").ValueKind);
        }

        [Fact]
        public async Task ListLevelsHundredFeetConversionPrecision()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            var snapshot = CreateHundredFeetSnapshot(session);
            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(snapshot));

            var result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Success", snapshot);

            // 100 ft = 30.48 m exatamente (precisão double preservada)
            var levelsArray = result.GetProperty("levels");
            Assert.Equal(30.48, levelsArray[0].GetProperty("elevationMeters").GetDouble());
        }

        [Fact]
        public async Task ListLevelsConversionUsesProductionFunctionWithRawInput()
        {
            // Testa a função de produção RevitLevelsSnapshot.OrderLevels com entrada bruta
            // Simula conversão de pés para metros via UnitUtils (não testável aqui sem Revit)
            // Verifica que a ordenação funciona com dados não ordenados
            var session = CreateSession().ToSnapshot();
            var rawLevels = new List<RevitLevelInfo>
            {
                RevitLevelInfo.Create(3, "level-3", "Level 3", 8.5344, true),      // 28 ft
                RevitLevelInfo.Create(1, "level-1", "Level 1", 0.0, true),          // 0 ft
                RevitLevelInfo.Create(2, "level-2", "Level 2", 4.2672, true),       // 14 ft
            };
            // Não ordenar - deixar a função de produção ordenar
            var ordered = RevitLevelsSnapshot.OrderLevels(rawLevels);

            Assert.Equal(3, ordered.Count);
            Assert.Equal(0.0, ordered[0].ElevationMeters);
            Assert.Equal(1, ordered[0].ElementId);
            Assert.Equal(4.2672, ordered[1].ElevationMeters);
            Assert.Equal(2, ordered[1].ElementId);
            Assert.Equal(8.5344, ordered[2].ElevationMeters);
            Assert.Equal(3, ordered[2].ElementId);
        }

        [Fact]
        public async Task ListLevelsProjectSwitchingReturnsCorrectLevelsForEachDocument()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            var archSnapshot = CreateSampleLevelsSnapshot(session);
            var structLevels = new List<RevitLevelInfo>
            {
                RevitLevelInfo.Create(10, "struct-level-1", "Foundation", -2.438, false),
                RevitLevelInfo.Create(11, "struct-level-2", "Ground Floor", 0.0, true),
                RevitLevelInfo.Create(12, "struct-level-3", "Second Floor", 3.658, true)
            };
            // Não ordenar - a função de produção RevitLevelsSnapshot.OrderLevels fará isso
            var structSnapshot = RevitLevelsSnapshot.Success(session.SessionId, session.ProcessId, "Projeto Estrutural", structLevels);

            var currentSnapshot = archSnapshot;
            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(Volatile.Read(ref currentSnapshot)));

            // Primeiro projeto: arquitetura
            var result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Success", archSnapshot);
            Assert.Equal("Projeto de teste", result.GetProperty("documentTitle").GetString());
            Assert.Equal(5, result.GetProperty("totalLevels").GetInt32());

            // Trocar para projeto estrutural
            Volatile.Write(ref currentSnapshot, structSnapshot);
            result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Success", structSnapshot);
            Assert.Equal("Projeto Estrutural", result.GetProperty("documentTitle").GetString());
            Assert.Equal(3, result.GetProperty("totalLevels").GetInt32());

            // Voltar para arquitetura
            Volatile.Write(ref currentSnapshot, archSnapshot);
            result = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(result, "Success", archSnapshot);
            Assert.Equal("Projeto de teste", result.GetProperty("documentTitle").GetString());
            Assert.Equal(5, result.GetProperty("totalLevels").GetInt32());
        }

        [Theory]
        [InlineData("invalid-unit", "feet")]
        [InlineData("invalid-elevation-ref", "SeaLevel")]
        [InlineData("negative-total", "-1")]
        [InlineData("stories-exceed-total", "2")]
        [InlineData("levels-count-mismatch", "0")]
        [InlineData("empty-guid", "")]
        public async Task ListLevelsInvalidResponseReturnsDisconnectedAndRecovers(string scenario, string param)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await StartMcpAsync(timeout.Token);
            var session = CreateSession().ToSnapshot();

            string response = scenario switch
            {
                "invalid-unit" => $$"""{"protocolVersion":"{{ProtocolInfo.ProtocolVersion}}","state":"Success","sessionId":"{{session.SessionId}}","processId":{{session.ProcessId}},"documentTitle":"Projeto","unit":"{{param}}","elevationReference":"ProjectElevation","totalLevels":1,"buildingStoryLevels":1,"levels":[{"elementId":1,"uniqueId":"test","name":"Level 1","elevationMeters":0,"isBuildingStory":true}]}""",
                "invalid-elevation-ref" => $$"""{"protocolVersion":"{{ProtocolInfo.ProtocolVersion}}","state":"Success","sessionId":"{{session.SessionId}}","processId":{{session.ProcessId}},"documentTitle":"Projeto","unit":"meters","elevationReference":"{{param}}","totalLevels":1,"buildingStoryLevels":1,"levels":[{"elementId":1,"uniqueId":"test","name":"Level 1","elevationMeters":0,"isBuildingStory":true}]}""",
                "negative-total" => $$"""{"protocolVersion":"{{ProtocolInfo.ProtocolVersion}}","state":"Success","sessionId":"{{session.SessionId}}","processId":{{session.ProcessId}},"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":{{param}},"buildingStoryLevels":0,"levels":[]}""",
                "stories-exceed-total" => $$"""{"protocolVersion":"{{ProtocolInfo.ProtocolVersion}}","state":"Success","sessionId":"{{session.SessionId}}","processId":{{session.ProcessId}},"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":1,"buildingStoryLevels":{{param}},"levels":[]}""",
                "levels-count-mismatch" => $$"""{"protocolVersion":"{{ProtocolInfo.ProtocolVersion}}","state":"Success","sessionId":"{{session.SessionId}}","processId":{{session.ProcessId}},"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":1,"buildingStoryLevels":0,"levels":[]}""",
                "empty-guid" => $$"""{"protocolVersion":"{{ProtocolInfo.ProtocolVersion}}","state":"Success","sessionId":"{{Guid.Empty}}","processId":{{session.ProcessId}},"documentTitle":"Projeto","unit":"meters","elevationReference":"ProjectElevation","totalLevels":0,"buildingStoryLevels":0,"levels":[]}""",
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };

            using (var pipe = Listen())
            {
                var pending = CallLevelsAsync(client, timeout.Token);
                await ReceiveLevelsCommandAsync(pipe, timeout.Token);
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), timeout.Token);
                var result = await pending;
                Assert.Equal("Disconnected", result.GetProperty("state").GetString());
            }

            // Verificar recuperação no mesmo processo MCP
            using var bridge = new RevitHealthPipeServer(
                _pipeName, session,
                _ => Task.FromResult(RevitActiveDocumentSnapshot.NoActiveDocument),
                _ => Task.FromResult(CreateSampleLevelsSnapshot(session)));
            var recovered = await CallLevelsAsync(client, timeout.Token);
            AssertLevels(recovered, "Success");
            AssertReady(await CallHealthAsync(client, timeout.Token), session.SessionId, session.ProcessId);
        }

        private static async Task ReceiveLevelsCommandAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
        {
            await pipe.WaitForConnectionAsync(cancellationToken);
            var request = new byte[LevelsCommand.Length];
            await pipe.ReadExactlyAsync(request, cancellationToken);
            Assert.Equal(LevelsCommand, request);
        }

        private async Task<JsonElement> CallLevelsAsync(McpClient client, CancellationToken cancellationToken)
        {
            var result = await client.CallToolAsync(ListLevelsTool, cancellationToken: cancellationToken);
            Assert.NotEqual(true, result.IsError);
            Assert.True(result.StructuredContent.HasValue);
            var levels = result.StructuredContent.Value;
            output.WriteLine($"tools/call {ListLevelsTool}: {levels.GetRawText()}");
            return levels;
        }

        private static RevitLevelsSnapshot CreateSampleLevelsSnapshot(RevitSessionIdentity session)
        {
            var levels = new List<RevitLevelInfo>
            {
                RevitLevelInfo.Create(1, "level-1", "Level 1", 0.0, true),
                RevitLevelInfo.Create(2, "level-2", "Level 2", 4.2672, true),
                RevitLevelInfo.Create(3, "level-3", "Level 3", 8.5344, true),
                RevitLevelInfo.Create(4, "level-4", "Roof", 12.8016, false),
                RevitLevelInfo.Create(5, "level-5", "Subsolo", -3.048, false)
            };
            // Não ordenar - a função de produção RevitLevelsSnapshot.OrderLevels fará isso
            return RevitLevelsSnapshot.Success(session.SessionId, session.ProcessId, "Projeto de teste", levels);
        }

        private static RevitLevelsSnapshot CreateEmptyProjectSnapshot(RevitSessionIdentity session)
        {
            return RevitLevelsSnapshot.Success(session.SessionId, session.ProcessId, "Projeto vazio", new List<RevitLevelInfo>());
        }

        private static RevitLevelsSnapshot CreateTieInvertedElementIdSnapshot(RevitSessionIdentity session)
        {
            // Dois níveis com mesma elevação (10 ft = 3.048 m) mas elementId invertidos
            // O teste verifica se o desempate por elementId ascendente funciona
            var levels = new List<RevitLevelInfo>
            {
                RevitLevelInfo.Create(200, "level-high-id", "Level High ID", 3.048, true),   // elementId maior
                RevitLevelInfo.Create(100, "level-low-id", "Level Low ID", 3.048, true)     // elementId menor - deve vir primeiro
            };
            // Não ordenar aqui - deixar o snapshot ordenar (ou testar que a validação pega ordenação incorreta)
            return RevitLevelsSnapshot.Success(session.SessionId, session.ProcessId, "Projeto com empate", levels);
        }

        private static RevitLevelsSnapshot CreateNegativeElevationsSnapshot(RevitSessionIdentity session)
        {
            var levels = new List<RevitLevelInfo>
            {
                RevitLevelInfo.Create(1, "level-sub1", "Subsolo 2", -6.096, false),   // -20 ft
                RevitLevelInfo.Create(2, "level-sub2", "Subsolo 1", -3.048, false),   // -10 ft
                RevitLevelInfo.Create(3, "level-terreo", "Térreo", 0.0, true),
                RevitLevelInfo.Create(4, "level-mezz", "Mezanino", 1.524, false)      // 5 ft
            };
            // Não ordenar - a função de produção RevitLevelsSnapshot.OrderLevels fará isso
            return RevitLevelsSnapshot.Success(session.SessionId, session.ProcessId, "Projeto com elevações negativas", levels);
        }

        private static RevitLevelsSnapshot CreateNullClassificationSnapshot(RevitSessionIdentity session)
        {
            var levels = new List<RevitLevelInfo>
            {
                RevitLevelInfo.Create(1, "level-story", "Pavimento", 0.0, true),
                RevitLevelInfo.Create(2, "level-aux", "Auxiliar", 3.048, false),
                RevitLevelInfo.Create(3, "level-unknown", "Sem classificação", 6.096, null)  // classificação indisponível
            };
            // Não ordenar - a função de produção RevitLevelsSnapshot.OrderLevels fará isso
            return RevitLevelsSnapshot.Success(session.SessionId, session.ProcessId, "Projeto com classificação nula", levels);
        }

        private static RevitLevelsSnapshot CreateHundredFeetSnapshot(RevitSessionIdentity session)
        {
            // 100 ft = 30.48 m exatamente - usa factory de produção com dublê de conversão (simulação)
            // O add-in real usa UnitUtils.ConvertFromInternalUnits(..., UnitTypeId.Meters)
            // Aqui injetamos x => x * 0.3048 (1 ft = 0.3048 m)
            const double internalElevationFeet = 100.0;
            var mockConverter = new Func<double, double>(ft => ft * 0.3048);
            var levels = new List<RevitLevelInfo>
            {
                RevitLevelInfo.CreateFromInternalElevation(
                    1, "level-100ft", "Level 100ft", internalElevationFeet, mockConverter, true)
            };
            return RevitLevelsSnapshot.Success(session.SessionId, session.ProcessId, "Projeto 100ft", levels);
        }

        private static RevitLevelsSnapshot CreateInvalidUnitSnapshot(RevitSessionIdentity session)
        {
            // Criar snapshot com unidade inválida para testar validação
            var levels = new List<RevitLevelInfo>
            {
                RevitLevelInfo.Create(1, "level-1", "Level 1", 0.0, true)
            };
            var snapshot = RevitLevelsSnapshot.Success(session.SessionId, session.ProcessId, "Projeto", levels);
            // Usar reflexão para alterar a unidade (já que é readonly, criamos um novo com reflexão não é trivial)
            // Em vez disso, testamos via pipe com resposta inválida
            return snapshot;
        }

        private static void AssertLevels(JsonElement levels, string expectedState, RevitLevelsSnapshot? expectedSnapshot = null)
        {
            Assert.Equal(expectedState, levels.GetProperty("state").GetString());

            if (expectedSnapshot is not null)
            {
                if (expectedState == "Success")
                {
                    Assert.Equal(expectedSnapshot.SessionId, levels.GetProperty("sessionId").GetString());
                    Assert.Equal(expectedSnapshot.ProcessId, levels.GetProperty("processId").GetInt32());
                    Assert.Equal(expectedSnapshot.DocumentTitle, levels.GetProperty("documentTitle").GetString());
                    Assert.Equal(expectedSnapshot.Unit, levels.GetProperty("unit").GetString());
                    Assert.Equal(expectedSnapshot.ElevationReference, levels.GetProperty("elevationReference").GetString());
                    Assert.Equal(expectedSnapshot.TotalLevels, levels.GetProperty("totalLevels").GetInt32());
                    Assert.Equal(expectedSnapshot.BuildingStoryLevels, levels.GetProperty("buildingStoryLevels").GetInt32());

                    var levelsArray = levels.GetProperty("levels");
                    Assert.Equal(expectedSnapshot.Levels.Count, levelsArray.GetArrayLength());

                    for (int i = 0; i < expectedSnapshot.Levels.Count; i++)
                    {
                        var expected = expectedSnapshot.Levels[i];
                        var actual = levelsArray[i];
                        Assert.Equal(expected.ElementId, actual.GetProperty("elementId").GetInt64());
                        Assert.Equal(expected.UniqueId, actual.GetProperty("uniqueId").GetString());
                        Assert.Equal(expected.Name, actual.GetProperty("name").GetString());
                        Assert.Equal(expected.ElevationMeters, actual.GetProperty("elevationMeters").GetDouble());
                        var expectedStory = expected.IsBuildingStory;
                        var actualStory = actual.GetProperty("isBuildingStory");
                        if (expectedStory is null)
                        {
                            Assert.Equal(JsonValueKind.Null, actualStory.ValueKind);
                        }
                        else
                        {
                            Assert.Equal(expectedStory.Value, actualStory.GetBoolean());
                        }
                    }
                }
                else if (expectedState == "NoActiveDocument")
                {
                    Assert.Equal(expectedSnapshot.SessionId, levels.GetProperty("sessionId").GetString());
                    Assert.Equal(expectedSnapshot.ProcessId, levels.GetProperty("processId").GetInt32());
                    Assert.Equal(JsonValueKind.Null, levels.GetProperty("documentTitle").ValueKind);
                    Assert.Equal(0, levels.GetProperty("totalLevels").GetInt32());
                    Assert.Equal(0, levels.GetProperty("buildingStoryLevels").GetInt32());
                    Assert.Equal(0, levels.GetProperty("levels").GetArrayLength());
                }
                else if (expectedState == "FamilyDocument")
                {
                    Assert.Equal(expectedSnapshot.SessionId, levels.GetProperty("sessionId").GetString());
                    Assert.Equal(expectedSnapshot.ProcessId, levels.GetProperty("processId").GetInt32());
                    Assert.Equal(expectedSnapshot.DocumentTitle, levels.GetProperty("documentTitle").GetString());
                    Assert.Equal(0, levels.GetProperty("totalLevels").GetInt32());
                    Assert.Equal(0, levels.GetProperty("buildingStoryLevels").GetInt32());
                    Assert.Equal(0, levels.GetProperty("levels").GetArrayLength());
                }
            }

            if (expectedState == "Unavailable")
            {
                Assert.False(string.IsNullOrWhiteSpace(levels.GetProperty("message").GetString()));
            }
        }
    }
}