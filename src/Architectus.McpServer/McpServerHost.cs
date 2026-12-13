using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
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

        private const int DefaultListLevelsTimeoutMs = 1800;
        private const string ListLevelsTimeoutVariable = "ARCHITECTUS_LIST_LEVELS_TIMEOUT_MS";
        private static readonly byte[] ListLevelsCommand = Encoding.UTF8.GetBytes(ProtocolInfo.ListLevelsCommand);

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

        [McpServerTool(Name = ProtocolInfo.ListLevelsTool, ReadOnly = true, UseStructuredContent = true)]
        [Description("Reports the levels (floors) of the active Revit document with elevations in meters and building story classification.")]
        internal async Task<LevelsResult> GetLevelsAsync(CancellationToken cancellationToken = default)
        {
            int timeoutMs = int.TryParse(Environment.GetEnvironmentVariable(ListLevelsTimeoutVariable), out int configured)
                && configured > 0 ? configured : DefaultListLevelsTimeoutMs;
            var (connected, snapshot) = await RevitPipeClient.QueryAsync<RevitLevelsSnapshot>(
                ListLevelsCommand, ProtocolInfo.MaxListLevelsResponseBytes, timeoutMs, cancellationToken);

            if (snapshot is null)
            {
                return connected ? LevelsResult.Unavailable : LevelsResult.Disconnected;
            }

            if (!ProtocolInfo.IsCompatibleVersion(snapshot.ProtocolVersion))
            {
                return LevelsResult.Disconnected;
            }

            // Validar resposta antes da projeção
            if (!ValidateLevelsSnapshot(snapshot, out var validationError))
            {
                return LevelsResult.Disconnected;
            }

            return snapshot switch
            {
                { State: RevitLevelsSnapshot.SuccessState, SessionId: not null, ProcessId: not null, DocumentTitle: not null, Levels: not null } =>
                    new(snapshot.State,
                        snapshot.SessionId!,
                        snapshot.ProcessId!.Value,
                        snapshot.DocumentTitle!,
                        snapshot.Unit,
                        snapshot.ElevationReference,
                        snapshot.TotalLevels,
                        snapshot.BuildingStoryLevels,
                        snapshot.Levels.Select(l => new LevelItem(l.ElementId, l.UniqueId, l.Name, l.ElevationMeters, l.IsBuildingStory)).ToList(),
                        null),
                { State: RevitLevelsSnapshot.NoActiveDocumentState, SessionId: not null, ProcessId: not null } =>
                    new(snapshot.State,
                        snapshot.SessionId!,
                        snapshot.ProcessId!.Value,
                        null,
                        snapshot.Unit,
                        snapshot.ElevationReference,
                        0,
                        0,
                        Array.Empty<LevelItem>(),
                        null),
                { State: RevitLevelsSnapshot.FamilyDocumentState, SessionId: not null, ProcessId: not null, DocumentTitle: not null } =>
                    new(snapshot.State,
                        snapshot.SessionId!,
                        snapshot.ProcessId!.Value,
                        snapshot.DocumentTitle!,
                        snapshot.Unit,
                        snapshot.ElevationReference,
                        0,
                        0,
                        Array.Empty<LevelItem>(),
                        null),
                { State: RevitLevelsSnapshot.UnavailableState } =>
                    LevelsResult.Unavailable,
                _ => LevelsResult.Disconnected
            };
        }

        private static bool ValidateLevelsSnapshot(RevitLevelsSnapshot snapshot, out string? error)
        {
            error = null;

            // Validar unidade
            if (!string.Equals(snapshot.Unit, "meters", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Invalid unit: {snapshot.Unit}";
                return false;
            }

            // Validar referência de elevação
            if (!string.Equals(snapshot.ElevationReference, "ProjectElevation", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Invalid elevation reference: {snapshot.ElevationReference}";
                return false;
            }

            // Validar contagens
            if (snapshot.TotalLevels < 0)
            {
                error = "TotalLevels cannot be negative";
                return false;
            }

            if (snapshot.BuildingStoryLevels < 0)
            {
                error = "BuildingStoryLevels cannot be negative";
                return false;
            }

            if (snapshot.BuildingStoryLevels > snapshot.TotalLevels)
            {
                error = "BuildingStoryLevels cannot exceed TotalLevels";
                return false;
            }

            if (snapshot.Levels.Count != snapshot.TotalLevels)
            {
                error = $"Levels count ({snapshot.Levels.Count}) does not match TotalLevels ({snapshot.TotalLevels})";
                return false;
            }

            // Para estados conectados, exigir sessionId válido (GUID não vazio e não Guid.Empty) e processId positivo
            var isConnectedState = snapshot.State == RevitLevelsSnapshot.SuccessState
                || snapshot.State == RevitLevelsSnapshot.NoActiveDocumentState
                || snapshot.State == RevitLevelsSnapshot.FamilyDocumentState;

            if (isConnectedState)
            {
                if (string.IsNullOrWhiteSpace(snapshot.SessionId) || !Guid.TryParse(snapshot.SessionId, out var parsedGuid) || parsedGuid == Guid.Empty)
                {
                    error = "Connected state requires valid SessionId (non-empty GUID)";
                    return false;
                }
                if (snapshot.ProcessId is not int pid || pid <= 0)
                {
                    error = "Connected state requires positive ProcessId";
                    return false;
                }
            }

            // Validar cada nível
            double previousElevation = double.MinValue;
            long previousElementId = long.MinValue;
            int actualBuildingStoryCount = 0;

            for (int i = 0; i < snapshot.Levels.Count; i++)
            {
                var level = snapshot.Levels[i];

                if (level is null)
                {
                    error = $"Level {i}: null item";
                    return false;
                }

                if (level.ElementId <= 0)
                {
                    error = $"Level {i}: invalid ElementId";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(level.UniqueId))
                {
                    error = $"Level {i}: empty UniqueId";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(level.Name))
                {
                    error = $"Level {i}: empty Name";
                    return false;
                }

                if (double.IsNaN(level.ElevationMeters) || double.IsInfinity(level.ElevationMeters))
                {
                    error = $"Level {i}: invalid ElevationMeters";
                    return false;
                }

                // Validar ordenação: elevação crescente, desempate por elementId
                if (level.ElevationMeters < previousElevation ||
                    (level.ElevationMeters == previousElevation && level.ElementId <= previousElementId))
                {
                    error = $"Level {i}: ordering violation (elevation={level.ElevationMeters}, elementId={level.ElementId})";
                    return false;
                }

                previousElevation = level.ElevationMeters;
                previousElementId = level.ElementId;

                if (level.IsBuildingStory == true)
                {
                    actualBuildingStoryCount++;
                }
            }

            // Verificar contagem EXATA de isBuildingStory true
            if (snapshot.BuildingStoryLevels != actualBuildingStoryCount)
            {
                error = $"BuildingStoryLevels ({snapshot.BuildingStoryLevels}) does not match actual count of isBuildingStory==true ({actualBuildingStoryCount})";
                return false;
            }

            // Verificar título e lista coerentes por estado
            if (snapshot.State == RevitLevelsSnapshot.NoActiveDocumentState)
            {
                if (snapshot.DocumentTitle is not null)
                {
                    error = "NoActiveDocument state must have null DocumentTitle";
                    return false;
                }
                if (snapshot.TotalLevels != 0 || snapshot.Levels.Count != 0)
                {
                    error = "NoActiveDocument state must have empty levels";
                    return false;
                }
            }
            else if (snapshot.State == RevitLevelsSnapshot.FamilyDocumentState)
            {
                if (string.IsNullOrWhiteSpace(snapshot.DocumentTitle))
                {
                    error = "FamilyDocument state must have non-empty DocumentTitle";
                    return false;
                }
                if (snapshot.TotalLevels != 0 || snapshot.Levels.Count != 0)
                {
                    error = "FamilyDocument state must have empty levels";
                    return false;
                }
            }
            else if (snapshot.State == RevitLevelsSnapshot.SuccessState)
            {
                if (string.IsNullOrWhiteSpace(snapshot.DocumentTitle))
                {
                    error = "Success state must have non-empty DocumentTitle";
                    return false;
                }
                if (snapshot.TotalLevels < 0)
                {
                    error = "Success state must have non-negative TotalLevels";
                    return false;
                }
            }

            return true;
        }

        internal sealed record ActiveDocumentResult(string State, string? Title, bool? IsFamily, string? Message)
        {
            public static ActiveDocumentResult Disconnected { get; } = new("Disconnected", null, null, null);

            public static ActiveDocumentResult Unavailable { get; } = new(
                RevitActiveDocumentSnapshot.UnavailableState, null, null,
                "The active document could not be queried at this time.");
        }

        internal sealed record LevelsResult(
            string State,
            string? SessionId,
            int? ProcessId,
            string? DocumentTitle,
            string Unit,
            string ElevationReference,
            int TotalLevels,
            int BuildingStoryLevels,
            IReadOnlyList<LevelItem> Levels,
            string? Message)
        {
            public static LevelsResult Disconnected { get; } = new("Disconnected", null, null, null, "meters", "ProjectElevation", 0, 0, Array.Empty<LevelItem>(), null);

            public static LevelsResult Unavailable { get; } = new(
                RevitLevelsSnapshot.UnavailableState, null, null, null, "meters", "ProjectElevation", 0, 0, Array.Empty<LevelItem>(),
                "The levels could not be queried at this time.");
        }

        internal sealed record LevelItem(
            long ElementId,
            string UniqueId,
            string Name,
            double ElevationMeters,
            bool? IsBuildingStory);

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
