using System;

namespace Architectus.Contracts
{
    /// <summary>
    /// Identificadores e versão do protocolo interno entre o servidor MCP e o add-in.
    /// </summary>
    public static class ProtocolInfo
    {
        public const string SolutionName = "Architectus";
        public const string ProtocolVersion = "0.1.0";
        public const string McpServerComponent = "Architectus.McpServer";
        public const string RevitAddinComponent = "Architectus.RevitAddin";
        public const string DefaultHealthPipeName = "Architectus.Revit.Health";
        public const string HealthPipeNameEnvironmentVariable = "ARCHITECTUS_HEALTH_PIPE_NAME";

        // Um comando por conexão e uma resposta JSON UTF-8, ambos terminados por LF.
        // Os limites das respostas incluem o delimitador.
        public const string HealthPing = "architectus_health\n";
        public const int MaxHealthResponseBytes = 4096;
        public const string ActiveDocumentTool = "architectus_active_document";
        public const string ActiveDocumentCommand = ActiveDocumentTool + "\n";
        public const int MaxActiveDocumentResponseBytes = 4096;
        public const string ListLevelsTool = "architectus_list_levels";
        public const string ListLevelsCommand = ListLevelsTool + "\n";
        public const int MaxListLevelsResponseBytes = 8192;
        public const int DefaultListLevelsTimeoutMs = 1800;
        public const string ListLevelsTimeoutVariable = "ARCHITECTUS_LIST_LEVELS_TIMEOUT_MS";

        public static string ResolveHealthPipeName()
        {
            var configuredName = Environment.GetEnvironmentVariable(HealthPipeNameEnvironmentVariable)?.Trim();
            if (string.IsNullOrEmpty(configuredName))
            {
                return DefaultHealthPipeName;
            }

            if (configuredName!.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
            {
                throw new ArgumentException("O nome do pipe deve ser local.", HealthPipeNameEnvironmentVariable);
            }

            return configuredName;
        }

        public static bool IsCompatibleVersion(string? version)
        {
            return string.Equals(version, ProtocolVersion, StringComparison.Ordinal);
        }
    }
}
