#nullable enable

using System;
using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

#if !UNITY_WEBGL
namespace Frame.Net
{
    public sealed class WebSocketTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        public const int DefaultMaxFrameSize = NetworkProtocol.MaxFrameSize;
        public const int DefaultMaxReceiveMessages = 256;
        public const long DefaultMaxReceiveBytes = 16L * 1024 * 1024;

        private readonly object _gate = new();
        private readonly PayloadQueue _incoming;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly int _maxFrameSize;
        private readonly TimeSpan _keepAliveInterval;
        private readonly string? _subProtocol;
        private ClientWebSocket? _socket;
        private CancellationTokenSource? _connectionCts;
        private int _state = (int)NetworkConnectionState.Disconnected;
        private int _disposed;

        public WebSocketTransport(
            int maxReceiveMessages = DefaultMaxReceiveMessages,
            long maxReceiveBytes = DefaultMaxReceiveBytes,
            int maxFrameSize = DefaultMaxFrameSize,
            TimeSpan keepAliveInterval = default,
            string? subProtocol = null)
        {
            if (maxFrameSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxFrameSize));
            if (keepAliveInterval < TimeSpan.Zero && keepAliveInterval != Timeout.InfiniteTimeSpan)
                throw new ArgumentOutOfRangeException(nameof(keepAliveInterval));
            _incoming = new PayloadQueue(maxReceiveMessages, maxReceiveBytes);
            _maxFrameSize = maxFrameSize;
            _keepAliveInterval = keepAliveInterval;
            _subProtocol = subProtocol;
            MaxReceiveMessages = maxReceiveMessages;
            MaxReceiveBytes = maxReceiveBytes;
        }

        public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);
        public Exception? LastError => _incoming.LastError;
        public int ReceiveQueueCount => _incoming.Count;
        public long ReceiveQueueBytes => _incoming.Bytes;
        public int MaxReceiveMessages { get; }
        public long MaxReceiveBytes { get; }
        public int MaxFrameSize => _maxFrameSize;

        public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
            ValidateEndpoint(endpoint);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ThrowIfDisposed();
                if (Interlocked.CompareExchange(ref _state, (int)NetworkConnectionState.Connecting, (int)NetworkConnectionState.Disconnected)
                    != (int)NetworkConnectionState.Disconnected)
                    throw new InvalidOperationException("WebSocket transport is already connected or connecting.");
            }

            ClientWebSocket? socket = null;
            CancellationTokenSource? connectionCts = null;
            try
            {
                lock (_gate)
                {
                    ThrowIfDisposed();
                    _incoming.Reset();
                    socket = new ClientWebSocket();
                    if (_keepAliveInterval != default)
                        socket.Options.KeepAliveInterval = _keepAliveInterval;
                    if (!string.IsNullOrWhiteSpace(_subProtocol))
                        socket.Options.AddSubProtocol(_subProtocol);
                    connectionCts = new CancellationTokenSource();
                    _socket = socket;
                    _connectionCts = connectionCts;
                }

                await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                CancellationToken connectionToken;
                lock (_gate)
                {
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || connectionCts.IsCancellationRequested)
                        throw new OperationCanceledException("The WebSocket connection was cancelled.");
                    connectionToken = connectionCts.Token;
                    Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
                }

                _ = ReadLoopAsync(socket, connectionCts, connectionToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposed != 0)
            {
                CloseAfterConnectFailure(connectionCts);
                throw;
            }
            catch (Exception exception)
            {
                Fail(exception, connectionCts);
                throw;
            }
        }

        public async Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            if (payload.Length > MaxFrameSize)
                throw new ArgumentOutOfRangeException(nameof(payload), $"WebSocket frames cannot exceed {MaxFrameSize} bytes.");

            ClientWebSocket socket;
            CancellationTokenSource connectionCts;
            CancellationToken connectionToken;
            lock (_gate)
            {
                ThrowIfDisposed();
                socket = _socket ?? throw new InvalidOperationException("WebSocket transport is not connected.");
                connectionCts = _connectionCts ?? throw new InvalidOperationException("WebSocket transport is not connected.");
                connectionToken = connectionCts.Token;
            }

            if (State != NetworkConnectionState.Connected)
                throw new InvalidOperationException("WebSocket transport is not connected.");

            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectionToken);
            await _sendLock.WaitAsync(linkedCancellation.Token).ConfigureAwait(false);
            var sendStarted = false;
            try
            {
                lock (_gate)
                {
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || State != NetworkConnectionState.Connected)
                        throw new IOException("WebSocket transport disconnected before the frame could be sent.");
                    socket = _socket ?? throw new IOException("WebSocket transport is disconnected.");
                    if (socket.State != WebSocketState.Open)
                        throw new IOException($"WebSocket is in state '{socket.State}'.");
                }

                sendStarted = true;
                await socket.SendAsync(payload, WebSocketMessageType.Binary, endOfMessage: true, linkedCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (connectionToken.IsCancellationRequested || _disposed != 0)
            {
                throw;
            }
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                if (sendStarted)
                    Fail(new IOException("WebSocket transmission was cancelled after it began.", exception), connectionCts);
                throw;
            }
            catch (Exception exception)
            {
                Fail(exception, connectionCts);
                throw;
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
            => _incoming.ReceiveAsync(cancellationToken);

        private async Task ReadLoopAsync(
            ClientWebSocket socket,
            CancellationTokenSource connectionCts,
            CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var generation = _incoming.Generation;
                    var payload = await ReadMessageAsync(socket, buffer, cancellationToken).ConfigureAwait(false);
                    await _incoming.WaitForCapacityAsync(payload.Length, cancellationToken, generation).ConfigureAwait(false);
                    _incoming.Enqueue(payload, generation);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                Fail(exception, connectionCts);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private async Task<byte[]> ReadMessageAsync(
            ClientWebSocket socket,
            byte[] buffer,
            CancellationToken cancellationToken)
        {
            MemoryStream? fragmentedMessage = null;
            try
            {
                var messageLength = 0;
                while (true)
                {
                    var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new EndOfStreamException("The remote endpoint closed the WebSocket connection.");
                    if (result.MessageType != WebSocketMessageType.Binary)
                        throw new InvalidDataException("WebSocket text messages are not supported by the binary network transport.");
                    if (result.Count > MaxFrameSize - messageLength)
                        throw new InvalidDataException($"A WebSocket frame cannot exceed {MaxFrameSize} bytes.");

                    messageLength += result.Count;
                    if (result.EndOfMessage)
                    {
                        if (fragmentedMessage == null)
                        {
                            var payload = new byte[result.Count];
                            Buffer.BlockCopy(buffer, 0, payload, 0, result.Count);
                            return payload;
                        }

                        fragmentedMessage.Write(buffer, 0, result.Count);
                        return fragmentedMessage.ToArray();
                    }

                    fragmentedMessage ??= new MemoryStream();
                    fragmentedMessage.Write(buffer, 0, result.Count);
                }
            }
            finally
            {
                fragmentedMessage?.Dispose();
            }
        }

        private static void ValidateEndpoint(Uri endpoint)
        {
            if (endpoint == null
                || (!string.Equals(endpoint.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(endpoint.Scheme, "wss", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("A ws:// or wss:// endpoint is required.", nameof(endpoint));
        }

        private void Fail(Exception exception, CancellationTokenSource? expectedConnection)
        {
            lock (_gate)
            {
                if (_disposed != 0
                    || (expectedConnection != null && !ReferenceEquals(_connectionCts, expectedConnection)))
                    return;
                _incoming.Close(exception);
                Volatile.Write(ref _state, (int)NetworkConnectionState.Disconnected);
                CloseConnectionLocked();
            }
        }

        private void CloseAfterConnectFailure(CancellationTokenSource? expectedConnection)
        {
            lock (_gate)
            {
                if (_disposed != 0
                    || (expectedConnection != null && !ReferenceEquals(_connectionCts, expectedConnection)))
                    return;
                _incoming.Close();
                Volatile.Write(ref _state, (int)NetworkConnectionState.Disconnected);
                CloseConnectionLocked();
            }
        }

        private void CloseConnectionLocked()
        {
            var connectionCts = Interlocked.Exchange(ref _connectionCts, null);
            var socket = Interlocked.Exchange(ref _socket, null);
            try { connectionCts?.Cancel(); } catch (ObjectDisposedException) { }
            try { socket?.Abort(); } catch (ObjectDisposedException) { }
            try { socket?.Dispose(); } catch (ObjectDisposedException) { }
            connectionCts?.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            lock (_gate)
            {
                Volatile.Write(ref _state, (int)NetworkConnectionState.Disconnected);
                _incoming.Close();
                CloseConnectionLocked();
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed != 0)
                throw new ObjectDisposedException(nameof(WebSocketTransport));
        }
    }
}

#else

namespace Frame.Net
{
    public sealed class WebSocketTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        public const int DefaultMaxFrameSize = NetworkProtocol.MaxFrameSize;
        public const int DefaultMaxReceiveMessages = 256;
        public const long DefaultMaxReceiveBytes = 16L * 1024 * 1024;

        public WebSocketTransport(
            int maxReceiveMessages = DefaultMaxReceiveMessages,
            long maxReceiveBytes = DefaultMaxReceiveBytes,
            int maxFrameSize = DefaultMaxFrameSize,
            TimeSpan keepAliveInterval = default,
            string? subProtocol = null)
        {
            if (maxFrameSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxFrameSize));
            MaxReceiveMessages = maxReceiveMessages;
            MaxReceiveBytes = maxReceiveBytes;
            MaxFrameSize = maxFrameSize;
        }

        public NetworkConnectionState State => NetworkConnectionState.Disconnected;
        public Exception? LastError => null;
        public int ReceiveQueueCount => 0;
        public long ReceiveQueueBytes => 0;
        public int MaxReceiveMessages { get; }
        public long MaxReceiveBytes { get; }
        public int MaxFrameSize { get; }

        public Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
            => Task.FromException(new PlatformNotSupportedException("WebSocket sockets are not supported on Unity WebGL."));

        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
            => Task.FromException(new PlatformNotSupportedException("WebSocket sockets are not supported on Unity WebGL."));

        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
            => Task.FromException<byte[]>(new PlatformNotSupportedException("WebSocket sockets are not supported on Unity WebGL."));

        public void Dispose() { }
    }
}

#endif
