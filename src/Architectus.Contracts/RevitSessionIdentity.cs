using System;

namespace Architectus.Contracts
{
    /// <summary>
    /// Identidade imutável capturada pelo add-in na inicialização da sessão.
    /// </summary>
    public sealed class RevitSessionIdentity
    {
        public RevitSessionIdentity(
            string sessionId,
            int processId,
            string processName,
            DateTimeOffset startedAtUtc,
            string protocolVersion,
            string addinName,
            string addinId,
            string versionName,
            string versionNumber,
            string subVersionNumber,
            string versionBuild,
            string language,
            string? fileVersion,
            string? productVersion)
        {
            SessionId = sessionId;
            ProcessId = processId;
            ProcessName = processName;
            StartedAtUtc = startedAtUtc;
            ProtocolVersion = protocolVersion;
            AddinName = addinName;
            AddinId = addinId;
            VersionName = versionName;
            VersionNumber = versionNumber;
            SubVersionNumber = subVersionNumber;
            VersionBuild = versionBuild;
            Language = language;
            FileVersion = fileVersion;
            ProductVersion = productVersion;
        }

        public string SessionId { get; }
        public int ProcessId { get; }
        public string ProcessName { get; }
        public DateTimeOffset StartedAtUtc { get; }
        public string ProtocolVersion { get; }
        public string AddinName { get; }
        public string AddinId { get; }
        public string VersionName { get; }
        public string VersionNumber { get; }
        public string SubVersionNumber { get; }
        public string VersionBuild { get; }
        public string Language { get; }
        public string? FileVersion { get; }
        public string? ProductVersion { get; }
    }
}
