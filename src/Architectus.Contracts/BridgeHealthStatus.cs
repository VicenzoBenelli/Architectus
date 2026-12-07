using System;

namespace Architectus.Contracts
{
    public enum BridgeHealthState
    {
        Disconnected = 0,
        Ready = 1,
        Faulted = 2
    }

    /// <summary>
    /// Estado operacional básico da ponte entre o servidor MCP e o host CAD/BIM.
    /// </summary>
    public sealed class BridgeHealthStatus
    {
        public BridgeHealthStatus(
            BridgeHealthState state,
            string protocolVersion,
            DateTimeOffset timestampUtc,
            string? hostDescription = null)
        {
            if (string.IsNullOrWhiteSpace(protocolVersion))
            {
                throw new ArgumentException("Protocol version cannot be null or whitespace.", nameof(protocolVersion));
            }

            State = state;
            ProtocolVersion = protocolVersion;
            TimestampUtc = timestampUtc;
            HostDescription = hostDescription;
        }

        public BridgeHealthState State { get; }

        public string ProtocolVersion { get; }

        public DateTimeOffset TimestampUtc { get; }

        public string? HostDescription { get; }
    }
}
