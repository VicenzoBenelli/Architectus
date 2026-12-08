using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;

namespace Architectus.McpServer
{
    internal static class RevitPipeClient
    {
        private static readonly JsonSerializerOptions ResponseJson = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false
        };

        public static async Task<(bool Connected, T? Response)> QueryAsync<T>(
            byte[] command, int maxResponseBytes, int timeoutMs, CancellationToken cancellationToken)
            where T : class
        {
            long started = Stopwatch.GetTimestamp();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeoutMs);
            bool connected = false;

            try
            {
                using var pipe = new NamedPipeClientStream(
                    ".", ProtocolInfo.ResolveHealthPipeName(), PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
                await pipe.ConnectAsync(deadline.Token);
                connected = true;
                await pipe.WriteAsync(command, deadline.Token);
                var response = await ReadResponseAsync<T>(pipe, maxResponseBytes, deadline.Token);
                return !deadline.IsCancellationRequested && Stopwatch.GetElapsedTime(started).TotalMilliseconds < timeoutMs
                    ? (true, response)
                    : (true, null);
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException)
            {
                // Após conectar, expiração ou encerramento antes do frame significam consulta indisponível.
                return (connected, null);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or JsonException
                or ArgumentException or NotSupportedException)
            {
                return (false, null);
            }
        }

        private static async Task<T?> ReadResponseAsync<T>(Stream pipe, int maxResponseBytes, CancellationToken cancellationToken)
            where T : class
        {
            var response = new byte[maxResponseBytes];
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
                    return JsonSerializer.Deserialize<T>(response.AsSpan(0, newline), ResponseJson)
                        ?? throw new JsonException("O pipe retornou uma resposta nula.");
                }

                length += read;
            }

            throw new JsonException("A resposta do pipe excedeu o limite de protocolo.");
        }
    }
}
