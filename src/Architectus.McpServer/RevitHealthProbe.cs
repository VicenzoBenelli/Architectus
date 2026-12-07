using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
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
        private static readonly JsonSerializerOptions SessionJson = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true
        };

        public static async Task<RevitSessionIdentity?> QueryAsync(CancellationToken cancellationToken)
        {
            int timeoutMs = int.TryParse(Environment.GetEnvironmentVariable(TimeoutEnvironmentVariable), out int configured)
                && configured > 0 ? configured : DefaultTimeoutMs;
            long started = Stopwatch.GetTimestamp();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeoutMs);

            try
            {
                using var pipe = new NamedPipeClientStream(
                    ".", ProtocolInfo.ResolveHealthPipeName(), PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
                await pipe.ConnectAsync(deadline.Token);
                await pipe.WriteAsync(Ping, deadline.Token);
                var session = await ReadSessionAsync(pipe, deadline.Token);

                return IsValidSession(session)
                    && !deadline.IsCancellationRequested
                    && Stopwatch.GetElapsedTime(started).TotalMilliseconds < timeoutMs
                    ? session
                    : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or TimeoutException or OperationCanceledException or JsonException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        private static async Task<RevitSessionIdentity?> ReadSessionAsync(Stream pipe, CancellationToken cancellationToken)
        {
            var response = new byte[ProtocolInfo.MaxHealthResponseBytes];
            int length = 0;
            while (length < response.Length)
            {
                int read = await pipe.ReadAsync(response.AsMemory(length), cancellationToken);
                if (read == 0)
                {
                    return null;
                }

                int newline = Array.IndexOf(response, (byte)'\n', length, read);
                if (newline >= 0)
                {
                    return JsonSerializer.Deserialize<RevitSessionIdentity>(response.AsSpan(0, newline), SessionJson);
                }

                length += read;
            }

            return null;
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
