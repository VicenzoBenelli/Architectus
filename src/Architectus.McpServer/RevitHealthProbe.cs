using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;

namespace Architectus.McpServer
{
    internal static class RevitHealthProbe
    {
        private const int DefaultTimeoutMs = 750;
        private const string TimeoutEnvironmentVariable = "ARCHITECTUS_HEALTH_TIMEOUT_MS";
        private static readonly byte[] Ping = Encoding.UTF8.GetBytes(ProtocolInfo.HealthPing);

        public static async Task<RevitSessionIdentity?> QueryAsync(CancellationToken cancellationToken)
        {
            int timeoutMs = int.TryParse(Environment.GetEnvironmentVariable(TimeoutEnvironmentVariable), out int configured)
                && configured > 0 ? configured : DefaultTimeoutMs;
            var (_, session) = await RevitPipeClient.QueryAsync<RevitSessionIdentity>(
                Ping, ProtocolInfo.MaxHealthResponseBytes, timeoutMs, cancellationToken);
            return IsValidSession(session) ? session : null;
        }

        private static bool IsValidSession(RevitSessionIdentity? session)
        {
            return session is not null
                && ProtocolInfo.IsCompatibleVersion(session.ProtocolVersion)
                && Guid.TryParseExact(session.SessionId, "D", out Guid sessionId)
                && sessionId != Guid.Empty
                && session.ProcessId > 0
                && session.StartedAtUtc != default
                && session.StartedAtUtc.Offset == TimeSpan.Zero;
        }
    }
}
