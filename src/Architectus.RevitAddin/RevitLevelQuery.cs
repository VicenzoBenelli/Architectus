using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Architectus.RevitAddin
{
    internal sealed class RevitLevelQuery : IExternalEventHandler, IRevitLevelQuery
    {
        private const int DefaultUiTimeoutMs = 1000;
        private const string UiTimeoutVariable = "ARCHITECTUS_ACTIVE_DOCUMENT_UI_TIMEOUT_MS";

        private readonly ExternalEvent _event;
        private readonly TimeSpan _timeout;
        private readonly string _sessionId;
        private readonly int _processId;
        private readonly HashSet<TaskCompletionSource<RevitLevelsSnapshot>> _waiters = new();
        private bool _disposed;

        public RevitLevelQuery(string sessionId, int processId)
        {
            _sessionId = sessionId;
            _processId = processId;
            int timeoutMs = int.TryParse(Environment.GetEnvironmentVariable(UiTimeoutVariable), out int configured)
                && configured > 0 ? configured : DefaultUiTimeoutMs;
            _timeout = TimeSpan.FromMilliseconds(timeoutMs);
            _event = ExternalEvent.Create(this);
        }

        public async Task<RevitLevelsSnapshot> QueryAsync(CancellationToken cancellationToken)
        {
            var waiter = new TaskCompletionSource<RevitLevelsSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                lock (_waiters)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_disposed)
                    {
                        return RevitLevelsSnapshot.Unavailable;
                    }

                    _waiters.Add(waiter);
                    if (_waiters.Count == 1 && !TrySignalEvent())
                    {
                        _waiters.Remove(waiter);
                        return RevitLevelsSnapshot.Unavailable;
                    }
                }

                return await waiter.Task.WaitAsync(_timeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return RevitLevelsSnapshot.Unavailable;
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

                RevitLevelsSnapshot snapshot;
                try
                {
                    var document = app.ActiveUIDocument?.Document;
                    if (document is null)
                    {
                        snapshot = RevitLevelsSnapshot.NoActiveDocument(_sessionId, _processId);
                    }
                    else if (document.IsFamilyDocument)
                    {
                        snapshot = RevitLevelsSnapshot.FamilyDocument(_sessionId, _processId, document.Title);
                    }
                    else
                    {
                        snapshot = CollectLevels(document);
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    snapshot = RevitLevelsSnapshot.Unavailable;
                }

                foreach (var waiter in _waiters)
                {
                    waiter.TrySetResult(snapshot);
                }

                _waiters.Clear();
            }
        }

        private RevitLevelsSnapshot CollectLevels(Document document)
        {
            using var collector = new FilteredElementCollector(document)
                .OfClass(typeof(Level));

            var levels = new List<RevitLevelInfo>();
            bool anyEssentialFailure = false;

            foreach (Level level in collector.Cast<Level>())
            {
                try
                {
                    long elementId = level.Id.Value;
                    string uniqueId = level.UniqueId;
                    string name = level.Name ?? string.Empty;

                    double elevationMeters = UnitUtils.ConvertFromInternalUnits(
                        level.ProjectElevation, UnitTypeId.Meters);

                    bool? isBuildingStory = TryReadBuildingStoryClassification(level);

                    levels.Add(RevitLevelInfo.CreateFromInternalElevation(
                        elementId, uniqueId, name, level.ProjectElevation,
                        elev => UnitUtils.ConvertFromInternalUnits(elev, UnitTypeId.Meters),
                        isBuildingStory));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // Falha ao ler nível individual (dados essenciais): marcar para falhar a consulta inteira
                    // para evitar perda silenciosa de dados
                    anyEssentialFailure = true;
                }
                catch (ArgumentException)
                {
                    // RevitLevelInfo factory validation failed (dados essenciais inválidos)
                    anyEssentialFailure = true;
                }
            }

            if (anyEssentialFailure)
            {
                // Se qualquer nível falhou em dados essenciais, retornar Unavailable para não perder dados
                return RevitLevelsSnapshot.Unavailable;
            }

            // Success factory já ordena via OrderLevels internamente
            return RevitLevelsSnapshot.Success(_sessionId, _processId, document.Title, levels);
        }

        /// <summary>
        /// Lê a classificação de pavimento (LEVEL_IS_BUILDING_STORY) de forma isolada.
        /// Retorna null se parâmetro não existir, storage type diferente, HasValue=false,
        /// valor inválido, ou se lançar Autodesk.Revit.Exceptions.ApplicationException.
        /// </summary>
        private static bool? TryReadBuildingStoryClassification(Level level)
        {
            try
            {
                var param = level.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY);
                if (param is not null && param.StorageType == StorageType.Integer && param.HasValue)
                {
                    int value = param.AsInteger();
                    // Classificação: 1 = pavimento, 0 = não pavimento, outro/ausente = null
                    return value == 1 ? true : (value == 0 ? false : (bool?)null);
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // Falha na leitura da classificação: tratar como indisponível (null),
                // NÃO como falha essencial da consulta
            }
            return null;
        }

        public string GetName() => "Architectus level query";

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