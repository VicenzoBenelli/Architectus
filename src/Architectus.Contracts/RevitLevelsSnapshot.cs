using System;
using System.Collections.Generic;

namespace Architectus.Contracts
{
    /// <summary>
    /// Resposta do add-in à consulta de níveis do documento ativo pelo pipe.
    /// </summary>
    public sealed class RevitLevelsSnapshot
    {
        public const string DisconnectedState = "Disconnected";
        public const string UnavailableState = "Unavailable";
        public const string NoActiveDocumentState = "NoActiveDocument";
        public const string FamilyDocumentState = "FamilyDocument";
        public const string SuccessState = "Success";

        public RevitLevelsSnapshot(
            string protocolVersion,
            string state,
            string? sessionId,
            int? processId,
            string? documentTitle,
            string unit,
            string elevationReference,
            int totalLevels,
            int buildingStoryLevels,
            IReadOnlyList<RevitLevelInfo> levels)
        {
            if (string.IsNullOrWhiteSpace(protocolVersion))
            {
                throw new ArgumentException("Protocol version cannot be null or whitespace.", nameof(protocolVersion));
            }

            if (string.IsNullOrWhiteSpace(state))
            {
                throw new ArgumentException("State cannot be null or whitespace.", nameof(state));
            }

            if (string.IsNullOrWhiteSpace(unit))
            {
                throw new ArgumentException("Unit cannot be null or whitespace.", nameof(unit));
            }

            if (string.IsNullOrWhiteSpace(elevationReference))
            {
                throw new ArgumentException("Elevation reference cannot be null or whitespace.", nameof(elevationReference));
            }

            if (totalLevels < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(totalLevels), "Total levels cannot be negative.");
            }

            if (buildingStoryLevels < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(buildingStoryLevels), "Building story levels cannot be negative.");
            }

            if (buildingStoryLevels > totalLevels)
            {
                throw new ArgumentException("Building story levels cannot exceed total levels.", nameof(buildingStoryLevels));
            }

            if (levels is null)
            {
                throw new ArgumentNullException(nameof(levels));
            }

            if (levels.Count != totalLevels)
            {
                throw new ArgumentException("Levels count must match totalLevels.", nameof(levels));
            }

            ProtocolVersion = protocolVersion;
            State = state;
            SessionId = sessionId;
            ProcessId = processId;
            DocumentTitle = documentTitle;
            Unit = unit;
            ElevationReference = elevationReference;
            TotalLevels = totalLevels;
            BuildingStoryLevels = buildingStoryLevels;
            Levels = levels;
        }

        public string ProtocolVersion { get; }
        public string State { get; }
        public string? SessionId { get; }
        public int? ProcessId { get; }
        public string? DocumentTitle { get; }
        public string Unit { get; }
        public string ElevationReference { get; }
        public int TotalLevels { get; }
        public int BuildingStoryLevels { get; }
        public IReadOnlyList<RevitLevelInfo> Levels { get; }

        public static RevitLevelsSnapshot Disconnected { get; } =
            new(ProtocolInfo.ProtocolVersion, DisconnectedState, null, null, null, "meters", "ProjectElevation", 0, 0, Array.Empty<RevitLevelInfo>());

        public static RevitLevelsSnapshot Unavailable { get; } =
            new(ProtocolInfo.ProtocolVersion, UnavailableState, null, null, null, "meters", "ProjectElevation", 0, 0, Array.Empty<RevitLevelInfo>());

        public static RevitLevelsSnapshot NoActiveDocument(string sessionId, int processId) =>
            new(ProtocolInfo.ProtocolVersion, NoActiveDocumentState, sessionId, processId, null, "meters", "ProjectElevation", 0, 0, Array.Empty<RevitLevelInfo>());

        public static RevitLevelsSnapshot FamilyDocument(string sessionId, int processId, string documentTitle) =>
            new(ProtocolInfo.ProtocolVersion, FamilyDocumentState, sessionId, processId, documentTitle, "meters", "ProjectElevation", 0, 0, Array.Empty<RevitLevelInfo>());

        public static RevitLevelsSnapshot Success(
            string sessionId,
            int processId,
            string documentTitle,
            IReadOnlyList<RevitLevelInfo> levels)
        {
            var orderedLevels = OrderLevels(levels);
            int total = orderedLevels.Count;
            int stories = 0;
            foreach (var level in orderedLevels)
            {
                if (level.IsBuildingStory == true)
                {
                    stories++;
                }
            }

            return new(ProtocolInfo.ProtocolVersion, SuccessState, sessionId, processId, documentTitle, "meters", "ProjectElevation", total, stories, orderedLevels);
        }

        /// <summary>
        /// Ordena níveis por elevação crescente (metros), desempate determinístico por ElementId.
        /// Função de produção compartilhada e testável.
        /// </summary>
        public static IReadOnlyList<RevitLevelInfo> OrderLevels(IReadOnlyList<RevitLevelInfo> levels)
        {
            var list = new List<RevitLevelInfo>(levels);
            list.Sort((a, b) =>
            {
                int elevationCompare = a.ElevationMeters.CompareTo(b.ElevationMeters);
                if (elevationCompare != 0)
                {
                    return elevationCompare;
                }
                return a.ElementId.CompareTo(b.ElementId);
            });
            return list;
        }
    }
}