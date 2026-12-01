#nullable enable

using System;

namespace Frame.Net
{
    public interface INetworkMessageCodec
    {
        int MaxFrameSize { get; }
        byte[] Encode(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body);
        NetworkProtocolMessage Decode(ReadOnlySpan<byte> frame);
        byte[] EncodeHeartbeat();
    }

    public sealed class BuiltInNetworkMessageCodec : INetworkMessageCodec
    {
        private readonly int _protocolVersion;
        private readonly int _heartbeatMessageId;

        public BuiltInNetworkMessageCodec(int protocolVersion = 1, int heartbeatMessageId = 0)
        {
            _ = new NetworkMessageHeader(protocolVersion, heartbeatMessageId, NetworkMessageFlags.Heartbeat);
            _protocolVersion = protocolVersion;
            _heartbeatMessageId = heartbeatMessageId;
        }

        public int MaxFrameSize => NetworkProtocol.MaxFrameSize;

        public byte[] Encode(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body)
            => header.IsEmpty
                ? NetworkProtocol.Encode(_protocolVersion, 0, NetworkMessageKind.Normal, body)
                : NetworkProtocol.Encode(header, body);

        public NetworkProtocolMessage Decode(ReadOnlySpan<byte> frame)
            => NetworkProtocol.Decode(frame, MaxFrameSize);

        public byte[] EncodeHeartbeat()
            => NetworkProtocol.EncodeHeartbeat(_protocolVersion, _heartbeatMessageId);
    }
}
