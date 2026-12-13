using System;
using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;

namespace Architectus.RevitAddin
{
    internal interface IRevitLevelQuery : IDisposable
    {
        Task<RevitLevelsSnapshot> QueryAsync(CancellationToken cancellationToken);
    }
}