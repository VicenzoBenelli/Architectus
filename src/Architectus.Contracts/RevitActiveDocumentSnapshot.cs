namespace Architectus.Contracts
{
    /// <summary>
    /// Resposta do add-in à consulta do documento ativo pelo pipe.
    /// </summary>
    public sealed class RevitActiveDocumentSnapshot
    {
        public const string ActiveState = "ActiveDocument";
        public const string NoActiveState = "NoActiveDocument";
        public const string UnavailableState = "Unavailable";

        public RevitActiveDocumentSnapshot(string protocolVersion, string state, string? title, bool? isFamily)
        {
            ProtocolVersion = protocolVersion;
            State = state;
            Title = title;
            IsFamily = isFamily;
        }

        public string ProtocolVersion { get; }
        public string State { get; }
        public string? Title { get; }
        public bool? IsFamily { get; }

        public static RevitActiveDocumentSnapshot Active(string title, bool isFamily) =>
            new(ProtocolInfo.ProtocolVersion, ActiveState, title, isFamily);

        public static RevitActiveDocumentSnapshot NoActiveDocument { get; } =
            new(ProtocolInfo.ProtocolVersion, NoActiveState, null, null);

        public static RevitActiveDocumentSnapshot Unavailable { get; } =
            new(ProtocolInfo.ProtocolVersion, UnavailableState, null, null);
    }
}
