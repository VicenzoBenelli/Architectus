using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;

namespace Architectus.RevitAddin
{
    internal interface IRevitActiveDocumentQuery : IDisposable
    {
        Task<RevitActiveDocumentSnapshot> QueryAsync(CancellationToken cancellationToken);
    }

    internal sealed class RevitBridgeSession : IDisposable
    {
        private readonly RevitHealthPipeServer _pipe;
        private readonly IRevitActiveDocumentQuery? _documentQuery;
        private readonly IRevitLevelQuery? _levelQuery;

        public RevitBridgeSession(
            string pipeName,
            RevitSessionIdentity session,
            Func<IRevitActiveDocumentQuery> createDocumentQuery,
            Func<string, int, IRevitLevelQuery> createLevelQuery)
        {
            try
            {
                _documentQuery = createDocumentQuery();
            }
            catch (Exception exception)
            {
                Trace.TraceError(
                    "Architectus Revit Bridge: falha ao criar ExternalEvent na sessão {0}; consulta de documento indisponível. {1}",
                    session.SessionId, exception);
            }

            try
            {
                _levelQuery = createLevelQuery(session.SessionId, session.ProcessId);
            }
            catch (Exception exception)
            {
                Trace.TraceError(
                    "Architectus Revit Bridge: falha ao criar ExternalEvent de níveis na sessão {0}; consulta de níveis indisponível. {1}",
                    session.SessionId, exception);
            }

            try
            {
                _pipe = new RevitHealthPipeServer(
                    pipeName,
                    session,
                    _documentQuery is null ? null : _documentQuery.QueryAsync,
                    _levelQuery is null ? null : _levelQuery.QueryAsync);
            }
            catch
            {
                _documentQuery?.Dispose();
                _levelQuery?.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try
            {
                _pipe.Dispose();
            }
            finally
            {
                _documentQuery?.Dispose();
                _levelQuery?.Dispose();
            }
        }
    }
}
