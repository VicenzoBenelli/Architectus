using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Architectus.Contracts;
using Autodesk.Revit.UI;

namespace Architectus.RevitAddin
{
    public sealed class RevitBridgeApplication : IExternalApplication
    {
        private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
        private RevitBridgeSession? _bridge;

        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                var timestamp = DateTimeOffset.Now;
                var host = application.ControlledApplication;
                using var process = Process.GetCurrentProcess();
                var processVersion = ReadProcessVersion();
                var session = new RevitSessionIdentity(
                    Guid.NewGuid().ToString("D"),
                    process.Id,
                    process.ProcessName,
                    timestamp.ToUniversalTime(),
                    AddinMetadata.ProtocolVersion,
                    AddinMetadata.AddinName,
                    AddinMetadata.AddinId,
                    host.VersionName,
                    host.VersionNumber,
                    host.SubVersionNumber,
                    host.VersionBuild,
                    host.Language.ToString(),
                    processVersion?.FileVersion,
                    processVersion?.ProductVersion);

                WriteStartupEvidence(session, timestamp);
                if (string.Equals(session.ProcessName, "Revit", StringComparison.OrdinalIgnoreCase))
                {
                    _bridge = new RevitBridgeSession(
                        ProtocolInfo.ResolveHealthPipeName(),
                        session,
                        static () => new RevitActiveDocumentQuery(),
                        static (sid, pid) => new RevitLevelQuery(sid, pid));
                }
            }
            catch (Exception exception)
            {
                Trace.TraceError("Architectus Revit Bridge: falha ao iniciar a ponte. {0}", exception);
            }

            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            try
            {
                _bridge?.Dispose();
            }
            finally
            {
                _bridge = null;
            }

            return Result.Succeeded;
        }

        private static void WriteStartupEvidence(RevitSessionIdentity session, DateTimeOffset timestamp)
        {
            try
            {
                var assembly = typeof(RevitBridgeApplication).Assembly;
                var evidence = new
                {
                    addinName = session.AddinName,
                    addinId = session.AddinId,
                    vendorId = AddinMetadata.VendorId,
                    component = ProtocolInfo.RevitAddinComponent,
                    protocolVersion = session.ProtocolVersion,
                    assemblyPath = assembly.Location,
                    targetFramework = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                        .Single(attribute => attribute.Key == "TargetFramework").Value,
                    lifecycleEvent = "OnStartup",
                    sessionId = session.SessionId,
                    revitHost = new
                    {
                        versionName = session.VersionName,
                        versionNumber = session.VersionNumber,
                        subVersionNumber = session.SubVersionNumber,
                        versionBuild = session.VersionBuild,
                        language = session.Language,
                        processId = session.ProcessId,
                        fileVersion = session.FileVersion,
                        productVersion = session.ProductVersion
                    },
                    timestampLocal = timestamp.ToString("O"),
                    timestampUtc = session.StartedAtUtc.ToString("O")
                };

                var evidenceDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Architectus",
                    "RevitAddin");
                var historyPath = Path.Combine(evidenceDirectory, "onstartup-history.jsonl");
                var configuredPath = Environment.GetEnvironmentVariable("ARCHITECTUS_REVIT_STARTUP_EVIDENCE_PATH");
                var latestPath = string.IsNullOrWhiteSpace(configuredPath)
                    ? Path.Combine(evidenceDirectory, "onstartup-latest.json")
                    : Path.GetFullPath(configuredPath);

                Directory.CreateDirectory(evidenceDirectory);
                File.AppendAllText(historyPath, JsonSerializer.Serialize(evidence) + Environment.NewLine);
                if (string.Equals(latestPath, historyPath, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("O caminho da evidência mais recente coincide com o histórico.");
                }

                WriteLatestEvidence(latestPath, JsonSerializer.Serialize(evidence, IndentedJson));
            }
            catch (Exception exception)
            {
                Trace.TraceError("Architectus Revit Bridge: falha ao registrar OnStartup. {0}", exception);
            }
        }

        private static FileVersionInfo? ReadProcessVersion()
        {
            try
            {
                var path = Environment.ProcessPath;
                return path is null ? null : FileVersionInfo.GetVersionInfo(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static void WriteLatestEvidence(string path, string json)
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(directory, Path.GetRandomFileName());
            try
            {
                File.WriteAllText(temporaryPath, json);
                File.Move(temporaryPath, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
