#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Net
{
    public interface INetworkTransportFactory
    {
        INetworkTransport Create();
    }

    public interface IEndpointNetworkTransportFactory : INetworkTransportFactory
    {
        INetworkTransport Create(Uri endpoint);
    }

    public sealed class SingleTransportFactory : INetworkTransportFactory
    {
        private readonly INetworkTransport _transport;

        public SingleTransportFactory(INetworkTransport transport)
            => _transport = transport ?? throw new ArgumentNullException(nameof(transport));

        public INetworkTransport Create() => _transport;
    }

    public sealed class TcpTransportFactory : INetworkTransportFactory
    {
        private readonly int _maxReceiveMessages;
        private readonly long _maxReceiveBytes;

        public TcpTransportFactory(
            int maxReceiveMessages = TcpTransport.DefaultMaxReceiveMessages,
            long maxReceiveBytes = TcpTransport.DefaultMaxReceiveBytes)
        {
            if (maxReceiveMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveMessages));
            if (maxReceiveBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveBytes));
            _maxReceiveMessages = maxReceiveMessages;
            _maxReceiveBytes = maxReceiveBytes;
        }

        public INetworkTransport Create() => new TcpTransport(_maxReceiveMessages, _maxReceiveBytes);
    }

    public sealed class UdpTransportFactory : INetworkTransportFactory
    {
        private readonly int _maxReceiveMessages;
        private readonly long _maxReceiveBytes;
        private readonly int _maxDatagramSize;

        public UdpTransportFactory(
            int maxReceiveMessages = UdpTransport.DefaultMaxReceiveMessages,
            long maxReceiveBytes = UdpTransport.DefaultMaxReceiveBytes,
            int maxDatagramSize = UdpTransport.DefaultMaxDatagramSize)
        {
            if (maxReceiveMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveMessages));
            if (maxReceiveBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveBytes));
            if (maxDatagramSize <= 0 || maxDatagramSize > UdpTransport.DefaultMaxDatagramSize)
                throw new ArgumentOutOfRangeException(nameof(maxDatagramSize));
            _maxReceiveMessages = maxReceiveMessages;
            _maxReceiveBytes = maxReceiveBytes;
            _maxDatagramSize = maxDatagramSize;
        }

        public INetworkTransport Create() => new UdpTransport(_maxReceiveMessages, _maxReceiveBytes, _maxDatagramSize);
    }

    public sealed class WebSocketTransportFactory : INetworkTransportFactory
    {
        private readonly int _maxReceiveMessages;
        private readonly long _maxReceiveBytes;
        private readonly int _maxFrameSize;
        private readonly TimeSpan _keepAliveInterval;
        private readonly string? _subProtocol;

        public WebSocketTransportFactory(
            int maxReceiveMessages = WebSocketTransport.DefaultMaxReceiveMessages,
            long maxReceiveBytes = WebSocketTransport.DefaultMaxReceiveBytes,
            int maxFrameSize = WebSocketTransport.DefaultMaxFrameSize,
            TimeSpan keepAliveInterval = default,
            string? subProtocol = null)
        {
            if (maxReceiveMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveMessages));
            if (maxReceiveBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveBytes));
            if (maxFrameSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxFrameSize));
            if (keepAliveInterval < TimeSpan.Zero && keepAliveInterval != Timeout.InfiniteTimeSpan)
                throw new ArgumentOutOfRangeException(nameof(keepAliveInterval));
            _maxReceiveMessages = maxReceiveMessages;
            _maxReceiveBytes = maxReceiveBytes;
            _maxFrameSize = maxFrameSize;
            _keepAliveInterval = keepAliveInterval;
            _subProtocol = subProtocol;
        }

        public INetworkTransport Create() => new WebSocketTransport(
            _maxReceiveMessages, _maxReceiveBytes, _maxFrameSize, _keepAliveInterval, _subProtocol);
    }

    public sealed class CompositeTransportFactory : IEndpointNetworkTransportFactory
    {
        private readonly INetworkTransportFactory _tcpFactory;
        private readonly INetworkTransportFactory _udpFactory;
        private readonly INetworkTransportFactory _webSocketFactory;
        private readonly INetworkTransportFactory _loopbackFactory;

        public CompositeTransportFactory(
            INetworkTransportFactory? tcpFactory = null,
            INetworkTransportFactory? udpFactory = null,
            INetworkTransportFactory? webSocketFactory = null,
            INetworkTransportFactory? loopbackFactory = null)
        {
            _tcpFactory = tcpFactory ?? new TcpTransportFactory();
            _udpFactory = udpFactory ?? new UdpTransportFactory();
            _webSocketFactory = webSocketFactory ?? new WebSocketTransportFactory();
            _loopbackFactory = loopbackFactory ?? new LoopbackTransportFactory();
        }

        public INetworkTransport Create()
            => throw new InvalidOperationException("An endpoint is required to select a network transport.");

        public INetworkTransport Create(Uri endpoint)
        {
            if (endpoint == null)
                throw new ArgumentNullException(nameof(endpoint));
            if (string.Equals(endpoint.Scheme, "tcp", StringComparison.OrdinalIgnoreCase))
                return _tcpFactory.Create();
            if (string.Equals(endpoint.Scheme, "udp", StringComparison.OrdinalIgnoreCase))
                return _udpFactory.Create();
            if (string.Equals(endpoint.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                || string.Equals(endpoint.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
                return _webSocketFactory.Create();
            if (string.Equals(endpoint.Scheme, "loopback", StringComparison.OrdinalIgnoreCase))
                return _loopbackFactory.Create();
            throw new ArgumentException($"Unsupported network endpoint scheme '{endpoint.Scheme}'.", nameof(endpoint));
        }
    }

    public sealed class LoopbackTransportFactory : INetworkTransportFactory
    {
        public INetworkTransport Create() => new LoopbackTransport();
    }

    public sealed class NetworkSessionOptions
    {
        public const int DefaultProtocolVersion = 1;

        public int ProtocolVersion { get; set; } = DefaultProtocolVersion;
        public INetworkMessageCodec? MessageCodec { get; set; }
        public bool AutoReconnect { get; set; } = true;
        public int MaxReconnectAttempts { get; set; } = 3;
        public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);
        public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);
        public TimeSpan ReceiveTimeout { get; set; } = TimeSpan.FromSeconds(30);
        public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);
        public int HeartbeatMessageId { get; set; }

        internal NetworkSessionOptions CopyAndValidate()
        {
            if (ProtocolVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(ProtocolVersion));
            if (MaxReconnectAttempts < 0)
                throw new ArgumentOutOfRangeException(nameof(MaxReconnectAttempts));
            if (ReconnectDelay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ReconnectDelay));
            if (!IsPositiveOrInfinite(ConnectTimeout))
                throw new ArgumentOutOfRangeException(nameof(ConnectTimeout));
            if (!IsPositiveOrInfinite(ReceiveTimeout))
                throw new ArgumentOutOfRangeException(nameof(ReceiveTimeout));
            if (!IsPositiveOrInfinite(HeartbeatInterval))
                throw new ArgumentOutOfRangeException(nameof(HeartbeatInterval));

            return new NetworkSessionOptions
            {
                ProtocolVersion = ProtocolVersion,
                MessageCodec = MessageCodec,
                AutoReconnect = AutoReconnect,
                MaxReconnectAttempts = MaxReconnectAttempts,
                ReconnectDelay = ReconnectDelay,
                ConnectTimeout = ConnectTimeout,
                ReceiveTimeout = ReceiveTimeout,
                HeartbeatInterval = HeartbeatInterval,
                HeartbeatMessageId = HeartbeatMessageId
            };
        }

        private static bool IsPositiveOrInfinite(TimeSpan value)
            => value == Timeout.InfiniteTimeSpan || value > TimeSpan.Zero;
    }
}
