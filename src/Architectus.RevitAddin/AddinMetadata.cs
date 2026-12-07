using Architectus.Contracts;

namespace Architectus.RevitAddin
{
    /// <summary>
    /// Metadados estáticos do add-in para vinculação futura ao manifesto .addin e a IExternalApplication.
    /// </summary>
    public static class AddinMetadata
    {
        public const string AddinName = "Architectus Revit Bridge";
        public const string AddinId = "7F6E5D4C-3B2A-4190-8A7B-6C5D4E3F2A10";
        public const string VendorId = "ARCH";
        public const string VendorDescription = "Architectus MCP";
        public const string ProtocolVersion = ProtocolInfo.ProtocolVersion;
    }
}
