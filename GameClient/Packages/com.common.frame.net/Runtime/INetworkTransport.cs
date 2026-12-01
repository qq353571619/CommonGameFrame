#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Net
{
    public enum NetworkConnectionState
    {
        Disconnected,
        Connecting,
        Connected
    }

    public interface INetworkTransport : IDisposable
    {
        NetworkConnectionState State { get; }
        Exception? LastError { get; }
        Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default);
        Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default);
        Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>Optional receive-queue diagnostics for transports that buffer inbound frames.</summary>
    public interface INetworkReceiveQueueTransport
    {
        int ReceiveQueueCount { get; }
        long ReceiveQueueBytes { get; }
        int MaxReceiveMessages { get; }
        long MaxReceiveBytes { get; }
    }

    public readonly struct NetworkStateChanged
    {
        public NetworkStateChanged(NetworkConnectionState state) => State = state;
        public NetworkConnectionState State { get; }
    }

    public readonly struct NetworkMessageReceived
    {
        public NetworkMessageReceived(byte[] payload)
            : this(Array.Empty<byte>(), payload, 0, 0, NetworkMessageKind.Normal, NetworkMessageFlags.None, 0, 0) { }

        public NetworkMessageReceived(byte[] payload, int protocolVersion, int messageId, NetworkMessageKind kind)
            : this(
                Array.Empty<byte>(),
                payload,
                protocolVersion,
                messageId,
                kind,
                kind == NetworkMessageKind.Heartbeat ? NetworkMessageFlags.Heartbeat : NetworkMessageFlags.None,
                0,
                0) { }

        public NetworkMessageReceived(NetworkProtocolMessage message)
            : this(
                message.HeaderBytes,
                message.Payload,
                message.ProtocolVersion,
                message.MessageId,
                message.Kind,
                message.Flags,
                message.Sequence,
                message.CorrelationId) { }

        public NetworkMessageReceived(
            byte[] header,
            byte[] payload,
            int protocolVersion,
            int messageId,
            NetworkMessageKind kind,
            NetworkMessageFlags flags,
            uint sequence,
            long correlationId)
        {
            Header = header ?? throw new ArgumentNullException(nameof(header));
            Payload = payload ?? throw new ArgumentNullException(nameof(payload));
            ProtocolVersion = protocolVersion;
            MessageId = messageId;
            Kind = kind;
            Flags = flags;
            Sequence = sequence;
            CorrelationId = correlationId;
        }

        public byte[] Header { get; }
        public byte[] Payload { get; }
        public byte[] Body => Payload;
        public int ProtocolVersion { get; }
        public int MessageId { get; }
        public NetworkMessageKind Kind { get; }
        public NetworkMessageFlags Flags { get; }
        public uint Sequence { get; }
        public long CorrelationId { get; }
    }

    public readonly struct NetworkError
    {
        public NetworkError(string message, Exception? exception = null)
        {
            Message = message;
            Exception = exception;
        }
        public string Message { get; }
        public Exception? Exception { get; }
    }
}
