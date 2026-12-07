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
        private static readonly byte[] Ping = Encoding.UTF8.GetBytes(ProtocolInfo.HealthPing);

        private readonly CancellationTokenSource _stop = new();
        private readonly HashSet<NamedPipeServerStream> _streams = new();
        private readonly Task _completion;
        private bool _disposed;

        public RevitHealthPipeServer(string pipeName, RevitSessionIdentity session)
        {
            byte[] reply = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(session, JsonSerializerOptions.Web) + "\n");
            if (reply.Length > ProtocolInfo.MaxHealthResponseBytes)
            {
                throw new ArgumentException("O snapshot excede o limite da resposta de saúde.", nameof(session));
            }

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
                _stop.Dispose();
            }
            else
            {
                _ = _completion.ContinueWith(
                    _ => _stop.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private async Task ListenAsync(string pipeName, byte[] reply, CancellationToken stopping)
        {
            var request = new byte[Ping.Length];
            try
            {
                while (OpenListener(pipeName) is { } pipe)
                {
                    try
                    {
                        await pipe.WaitForConnectionAsync(stopping);
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                        deadline.CancelAfter(RequestTimeout);
                        await pipe.ReadExactlyAsync(request, deadline.Token);
                        if (request.AsSpan().SequenceEqual(Ping))
                        {
                            await pipe.WriteAsync(reply, deadline.Token);
                        }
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
