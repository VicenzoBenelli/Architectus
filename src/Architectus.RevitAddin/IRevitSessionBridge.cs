using System.Threading;
using System.Threading.Tasks;
using Architectus.Contracts;

namespace Architectus.RevitAddin
{
    /// <summary>
    /// Contrato desacoplado de sessão no add-in, a ser adaptado sobre IExternalApplication/ExternalEvent
    /// após a definição da versão-alvo do Autodesk Revit.
    /// </summary>
    public interface IRevitSessionBridge
    {
        BridgeHealthStatus GetHealthStatus();

        Task<BridgeResponse> DispatchAsync(BridgeRequest request, CancellationToken cancellationToken);
    }
}
