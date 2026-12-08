using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;

namespace Architectus.RevitAddin
{
    internal sealed class RevitHealthPipeServer : IDisposable
    {
        private const int ListenerCount = 4;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(1);
        private static readonly byte[] HealthCommand = Encoding.UTF8.GetBytes(ProtocolInfo.HealthPing);
        private static readonly byte[] DocumentCommand = Encoding.UTF8.GetBytes(ProtocolInfo.ActiveDocumentCommand);
        private static readonly byte[] DocumentUnavailable = Encode(RevitActiveDocumentSnapshot.Unavailable);

        private readonly CancellationTokenSource _stop = new();
        private readonly HashSet<NamedPipeServerStream> _streams = new();
        private readonly Func<CancellationToken, Task<RevitActiveDocumentSnapshot>>? _queryDocument;
        private readonly SemaphoreSlim _documentSlots = new(ListenerCount - 1);
        private readonly Task _completion;
        private bool _disposed;

        public RevitHealthPipeServer(
            string pipeName, RevitSessionIdentity session,
            Func<CancellationToken, Task<RevitActiveDocumentSnapshot>>? queryDocument = null)
        {
            byte[] reply = Encode(session);
            if (reply.Length > ProtocolInfo.MaxHealthResponseBytes)
            {
                throw new ArgumentException("O snapshot excede o limite da resposta de saúde.", nameof(session));
            }

            _queryDocument = queryDocument;
            var token = _stop.Token;
            var listeners = new Task[ListenerCount];
            for (int i = 0; i < listeners.Length; i++)
            {
                listeners[i] = Task.Run(() => ListenAsync(pipeName, reply, token));
            }

            _completion = Task.WhenAll(listeners);
        }

        public void Dispose()
        {
            lock (_streams)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            _stop.Cancel();
            lock (_streams)
            {
                foreach (var stream in _streams)
                {
                    stream.Dispose();
                }
            }

            if (_completion.Wait(ShutdownTimeout))
            {
                DisposeListenerResources();
            }
            else
            {
                _ = _completion.ContinueWith(
                    _ => DisposeListenerResources(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private async Task ListenAsync(string pipeName, byte[] reply, CancellationToken stopping)
        {
            var request = new byte[DocumentCommand.Length];
            try
            {
                while (OpenListener(pipeName) is { } pipe)
                {
                    try
                    {
                        await pipe.WaitForConnectionAsync(stopping);
                        await ReplyAsync(pipe, request, reply, stopping);
                    }
                    catch (Exception exception) when (exception is IOException or OperationCanceledException)
                    {
                        // Um cliente pode desconectar ou deixar uma consulta incompleta.
                    }
                    finally
                    {
                        lock (_streams)
                        {
                            pipe.Dispose();
                            _streams.Remove(pipe);
                        }
                    }
                }
            }
            catch (ObjectDisposedException) when (stopping.IsCancellationRequested)
            {
                // O encerramento fecha também os handles com I/O pendente.
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                Trace.TraceError("Architectus Revit Bridge: falha ao criar o pipe de saúde. {0}", exception);
            }
        }

        private void DisposeListenerResources()
        {
            _documentSlots.Dispose();
            _stop.Dispose();
        }

        private async Task ReplyAsync(NamedPipeServerStream pipe, byte[] request, byte[] health, CancellationToken stopping)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(RequestTimeout);
            await pipe.ReadExactlyAsync(request.AsMemory(0, HealthCommand.Length), deadline.Token);
            if (request.AsSpan(0, HealthCommand.Length).SequenceEqual(HealthCommand))
            {
                await pipe.WriteAsync(health, deadline.Token);
                return;
            }

            if (!request.AsSpan(0, HealthCommand.Length).SequenceEqual(DocumentCommand.AsSpan(0, HealthCommand.Length)))
            {
                return;
            }

            await pipe.ReadExactlyAsync(request.AsMemory(HealthCommand.Length), deadline.Token);
            if (request.AsSpan().SequenceEqual(DocumentCommand))
            {
                var reply = await GetDocumentReplyAsync(stopping);
                // A espera da UI tem seu próprio prazo. Reserve um novo prazo para escrever a resposta.
                using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                writeDeadline.CancelAfter(RequestTimeout);
                await pipe.WriteAsync(reply, writeDeadline.Token);
            }
        }

        private async Task<byte[]> GetDocumentReplyAsync(CancellationToken stopping)
        {
            // Preserve um listener para a saúde mesmo com várias consultas aguardando a UI.
            if (_queryDocument is null || !_documentSlots.Wait(0, stopping))
            {
                return DocumentUnavailable;
            }

            try
            {
                var reply = Encode(await _queryDocument(stopping));
                return reply.Length <= ProtocolInfo.MaxActiveDocumentResponseBytes ? reply : DocumentUnavailable;
            }
            finally
            {
                _documentSlots.Release();
            }
        }

        private static byte[] Encode<T>(T payload) =>
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web) + "\n");

        private NamedPipeServerStream? OpenListener(string pipeName)
        {
            lock (_streams)
            {
                if (_disposed)
                {
                    return null;
                }

                // Mantém outros ouvintes disponíveis enquanto há uma consulta em andamento.
                var pipe = new NamedPipeServerStream(
                    pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                _streams.Add(pipe);
                return pipe;
            }
        }
    }
}
