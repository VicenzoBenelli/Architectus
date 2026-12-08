using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;
using Autodesk.Revit.UI;

namespace Architectus.RevitAddin
{
    internal sealed class RevitActiveDocumentQuery : IExternalEventHandler, IRevitActiveDocumentQuery
    {
        private const int DefaultUiTimeoutMs = 1000;
        private const string UiTimeoutVariable = "ARCHITECTUS_ACTIVE_DOCUMENT_UI_TIMEOUT_MS";

        private readonly ExternalEvent _event;
        private readonly TimeSpan _timeout;
        private readonly HashSet<TaskCompletionSource<RevitActiveDocumentSnapshot>> _waiters = new();
        private bool _disposed;

        public RevitActiveDocumentQuery()
        {
            int timeoutMs = int.TryParse(Environment.GetEnvironmentVariable(UiTimeoutVariable), out int configured)
                && configured > 0 ? configured : DefaultUiTimeoutMs;
            _timeout = TimeSpan.FromMilliseconds(timeoutMs);
            _event = ExternalEvent.Create(this);
        }

        public async Task<RevitActiveDocumentSnapshot> QueryAsync(CancellationToken cancellationToken)
        {
            var waiter = new TaskCompletionSource<RevitActiveDocumentSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                lock (_waiters)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed)
                    {
                        return RevitActiveDocumentSnapshot.Unavailable;
                    }

                    _waiters.Add(waiter);
                    if (_waiters.Count == 1 && !TrySignalEvent())
                    {
                        _waiters.Remove(waiter);
                        return RevitActiveDocumentSnapshot.Unavailable;
                    }
                }

                return await waiter.Task.WaitAsync(_timeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return RevitActiveDocumentSnapshot.Unavailable;
            }
            finally
            {
                lock (_waiters)
                {
                    _waiters.Remove(waiter);
                }
            }
        }

        private bool TrySignalEvent()
        {
            try
            {
                return _event.Raise() is ExternalEventRequest.Accepted or ExternalEventRequest.Pending;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return false;
            }
        }

        public void Execute(UIApplication app)
        {
            lock (_waiters)
            {
                if (_waiters.Count == 0)
                {
                    return;
                }

                RevitActiveDocumentSnapshot snapshot;
                try
                {
                    var document = app.ActiveUIDocument?.Document;
                    snapshot = document is null ? RevitActiveDocumentSnapshot.NoActiveDocument
                        : RevitActiveDocumentSnapshot.Active(document.Title, document.IsFamilyDocument);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    snapshot = RevitActiveDocumentSnapshot.Unavailable;
                }

                foreach (var waiter in _waiters)
                {
                    waiter.TrySetResult(snapshot);
                }

                _waiters.Clear();
            }
        }

        public string GetName() => "Architectus active document";

        public void Dispose()
        {
            lock (_waiters)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                foreach (var waiter in _waiters)
                {
                    waiter.TrySetCanceled();
                }

                _waiters.Clear();
            }

            _event.Dispose();
        }
    }
}
