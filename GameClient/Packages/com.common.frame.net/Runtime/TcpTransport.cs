#nullable enable

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Net
{
    public sealed class TcpTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        public const int MaxFrameSize = NetworkProtocol.MaxFrameSize;
        public const int DefaultMaxReceiveMessages = 256;
        public const long DefaultMaxReceiveBytes = 16L * 1024 * 1024;

        private readonly object _gate = new();
        private readonly PayloadQueue _incoming;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private TcpClient? _client;
        private NetworkStream? _stream;
        private CancellationTokenSource? _connectionCts;
        private int _state = (int)NetworkConnectionState.Disconnected;
        private int _disposed;

        public TcpTransport(int maxReceiveMessages = DefaultMaxReceiveMessages, long maxReceiveBytes = DefaultMaxReceiveBytes)
        {
            _incoming = new PayloadQueue(maxReceiveMessages, maxReceiveBytes);
            MaxReceiveMessages = maxReceiveMessages;
            MaxReceiveBytes = maxReceiveBytes;
        }

        public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);
        public Exception? LastError => _incoming.LastError;
        public int ReceiveQueueCount => _incoming.Count;
        public long ReceiveQueueBytes => _incoming.Bytes;
        public int MaxReceiveMessages { get; }
        public long MaxReceiveBytes { get; }

        public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
#if UNITY_WEBGL
            throw new PlatformNotSupportedException("TCP sockets are not supported on Unity WebGL.");
#endif
            if (endpoint == null || !string.Equals(endpoint.Scheme, "tcp", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A tcp://host:port endpoint is required.", nameof(endpoint));
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ThrowIfDisposed();
                if (Interlocked.CompareExchange(ref _state, (int)NetworkConnectionState.Connecting, (int)NetworkConnectionState.Disconnected)
                    != (int)NetworkConnectionState.Disconnected)
                    throw new InvalidOperationException("TCP transport is already connected or connecting.");
            }

            TcpClient? client = null;
            CancellationTokenSource? connectionCts = null;
            try
            {
                lock (_gate)
                {
                    ThrowIfDisposed();
                    _incoming.Reset();
                    client = new TcpClient();
                    connectionCts = new CancellationTokenSource();
                    _client = client;
                    _connectionCts = connectionCts;
                }

                await AsyncUtility.WithCancellation(client.ConnectAsync(endpoint.Host, endpoint.Port), cancellationToken).ConfigureAwait(false);
                NetworkStream stream;
                CancellationToken connectionToken;
                lock (_gate)
                {
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || connectionCts.IsCancellationRequested)
                        throw new OperationCanceledException("The TCP connection was cancelled.");
                    client.NoDelay = true;
                    stream = client.GetStream();
                    connectionToken = connectionCts.Token;
                    _stream = stream;
                    Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
                }

                _ = ReadLoopAsync(stream, connectionCts, connectionToken);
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
                throw new ArgumentOutOfRangeException(nameof(payload), $"Frames cannot exceed {MaxFrameSize} bytes.");

            NetworkStream stream;
            CancellationTokenSource connectionCts;
            CancellationToken connectionToken;
            lock (_gate)
            {
                ThrowIfDisposed();
                stream = _stream ?? throw new InvalidOperationException("TCP transport is not connected.");
                connectionCts = _connectionCts ?? throw new InvalidOperationException("TCP transport is not connected.");
                connectionToken = connectionCts.Token;
            }

            if (State != NetworkConnectionState.Connected)
                throw new InvalidOperationException("TCP transport is not connected.");

            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectionToken);
            await _sendLock.WaitAsync(linkedCancellation.Token).ConfigureAwait(false);
            var writeStarted = false;
            try
            {
                lock (_gate)
                {
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || State != NetworkConnectionState.Connected)
                        throw new IOException("TCP transport disconnected before the frame could be sent.");
                    stream = _stream ?? throw new IOException("TCP transport is disconnected.");
                }

                writeStarted = true;
                var frameLength = sizeof(int) + payload.Length;
                var frame = ArrayPool<byte>.Shared.Rent(frameLength);
                try
                {
                    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, sizeof(int)), payload.Length);
                    payload.CopyTo(frame.AsMemory(sizeof(int)));
                    await stream.WriteAsync(frame.AsMemory(0, frameLength), linkedCancellation.Token).ConfigureAwait(false);
                    await stream.FlushAsync(linkedCancellation.Token).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(frame);
                }
            }
            catch (OperationCanceledException) when (connectionToken.IsCancellationRequested || _disposed != 0)
            {
                throw;
            }
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                if (writeStarted)
                    Fail(new IOException("TCP frame transmission was cancelled after it began.", exception), connectionCts);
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
            NetworkStream stream,
            CancellationTokenSource connectionCts,
            CancellationToken cancellationToken)
        {
            try
            {
                var header = new byte[sizeof(int)];
                while (!cancellationToken.IsCancellationRequested)
                {
                    var generation = _incoming.Generation;
                    if (!await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false))
                        throw new EndOfStreamException("The remote endpoint closed the connection.");
                    var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                    if (length < 0 || length > MaxFrameSize)
                        throw new InvalidDataException($"Invalid TCP frame length: {length}.");

                    await _incoming.WaitForCapacityAsync(length, cancellationToken, generation).ConfigureAwait(false);
                    var payload = new byte[length];
                    if (!await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false))
                        throw new EndOfStreamException("The remote endpoint closed during a frame.");
                    _incoming.Enqueue(payload, generation);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                Fail(exception, connectionCts);
            }
        }

        private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    return false;
                offset += read;
            }
            return true;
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
            var stream = Interlocked.Exchange(ref _stream, null);
            var client = Interlocked.Exchange(ref _client, null);
            try { connectionCts?.Cancel(); } catch (ObjectDisposedException) { }
            try { stream?.Dispose(); } catch (ObjectDisposedException) { }
            try { client?.Dispose(); } catch (ObjectDisposedException) { }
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
                throw new ObjectDisposedException(nameof(TcpTransport));
        }
    }
}
