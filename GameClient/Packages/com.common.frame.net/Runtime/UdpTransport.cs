#nullable enable

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Net
{
    public sealed class UdpTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        public const int DefaultMaxDatagramSize = 65507;
        public const int DefaultMaxReceiveMessages = 256;
        public const long DefaultMaxReceiveBytes = 16L * 1024 * 1024;

        private readonly object _gate = new();
        private readonly PayloadQueue _incoming;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly int _maxDatagramSize;
        private UdpClient? _client;
        private CancellationTokenSource? _connectionCts;
        private int _state = (int)NetworkConnectionState.Disconnected;
        private int _disposed;
        private long _droppedReceiveMessages;

        public UdpTransport(
            int maxReceiveMessages = DefaultMaxReceiveMessages,
            long maxReceiveBytes = DefaultMaxReceiveBytes,
            int maxDatagramSize = DefaultMaxDatagramSize)
        {
            if (maxDatagramSize <= 0 || maxDatagramSize > DefaultMaxDatagramSize)
                throw new ArgumentOutOfRangeException(nameof(maxDatagramSize));
            _incoming = new PayloadQueue(maxReceiveMessages, maxReceiveBytes);
            _maxDatagramSize = maxDatagramSize;
            MaxReceiveMessages = maxReceiveMessages;
            MaxReceiveBytes = maxReceiveBytes;
        }

        public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);
        public Exception? LastError => _incoming.LastError;
        public int ReceiveQueueCount => _incoming.Count;
        public long ReceiveQueueBytes => _incoming.Bytes;
        public int MaxReceiveMessages { get; }
        public long MaxReceiveBytes { get; }
        public int MaxFrameSize => _maxDatagramSize;
        public long DroppedReceiveMessages => Interlocked.Read(ref _droppedReceiveMessages);

        public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
#if UNITY_WEBGL
            throw new PlatformNotSupportedException("UDP sockets are not supported on Unity WebGL.");
#endif
            ValidateEndpoint(endpoint);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ThrowIfDisposed();
                if (Interlocked.CompareExchange(ref _state, (int)NetworkConnectionState.Connecting, (int)NetworkConnectionState.Disconnected)
                    != (int)NetworkConnectionState.Disconnected)
                    throw new InvalidOperationException("UDP transport is already connected or connecting.");
            }

            UdpClient? client = null;
            CancellationTokenSource? connectionCts = null;
            try
            {
                lock (_gate)
                {
                    ThrowIfDisposed();
                    _incoming.Reset();
                    Interlocked.Exchange(ref _droppedReceiveMessages, 0);
                    client = new UdpClient();
                    connectionCts = new CancellationTokenSource();
                    _client = client;
                    _connectionCts = connectionCts;
                }

                var connectTask = Task.Run(() => client.Connect(endpoint.Host, endpoint.Port), cancellationToken);
                await AsyncUtility.WithCancellation(connectTask, cancellationToken).ConfigureAwait(false);
                CancellationToken connectionToken;
                lock (_gate)
                {
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || connectionCts.IsCancellationRequested)
                        throw new OperationCanceledException("The UDP connection was cancelled.");
                    connectionToken = connectionCts.Token;
                    Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
                }

                _ = ReadLoopAsync(client, connectionCts, connectionToken);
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
                throw new ArgumentOutOfRangeException(nameof(payload), $"UDP datagrams cannot exceed {MaxFrameSize} bytes.");

            UdpClient client;
            CancellationTokenSource connectionCts;
            CancellationToken connectionToken;
            lock (_gate)
            {
                ThrowIfDisposed();
                client = _client ?? throw new InvalidOperationException("UDP transport is not connected.");
                connectionCts = _connectionCts ?? throw new InvalidOperationException("UDP transport is not connected.");
                connectionToken = connectionCts.Token;
            }

            if (State != NetworkConnectionState.Connected)
                throw new InvalidOperationException("UDP transport is not connected.");

            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectionToken);
            await _sendLock.WaitAsync(linkedCancellation.Token).ConfigureAwait(false);
            try
            {
                lock (_gate)
                {
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || State != NetworkConnectionState.Connected)
                        throw new IOException("UDP transport disconnected before the datagram could be sent.");
                    client = _client ?? throw new IOException("UDP transport is disconnected.");
                }

                Task<int> sendTask;
                if (MemoryMarshal.TryGetArray(payload, out var segment) && segment.Array != null)
                    sendTask = client.Client.SendAsync(
                        new ArraySegment<byte>(segment.Array, segment.Offset, segment.Count), SocketFlags.None);
                else
                {
                    var bytes = payload.ToArray();
                    sendTask = client.Client.SendAsync(new ArraySegment<byte>(bytes), SocketFlags.None);
                }
                var sent = await AsyncUtility.WithCancellation(sendTask, linkedCancellation.Token).ConfigureAwait(false);
                if (sent != payload.Length)
                    throw new IOException($"UDP sent {sent} of {payload.Length} bytes.");
            }
            catch (OperationCanceledException) when (connectionToken.IsCancellationRequested || _disposed != 0)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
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
            UdpClient client,
            CancellationTokenSource connectionCts,
            CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var generation = _incoming.Generation;
                    var result = await AsyncUtility.WithCancellation(client.ReceiveAsync(), cancellationToken).ConfigureAwait(false);
                    if (result.Buffer.Length > MaxFrameSize)
                    {
                        Interlocked.Increment(ref _droppedReceiveMessages);
                        continue;
                    }

                    if (!_incoming.TryEnqueue(result.Buffer, generation))
                        Interlocked.Increment(ref _droppedReceiveMessages);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                Fail(exception, connectionCts);
            }
        }

        private static void ValidateEndpoint(Uri endpoint)
        {
            if (endpoint == null || !string.Equals(endpoint.Scheme, "udp", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A udp://host:port endpoint is required.", nameof(endpoint));
            if (endpoint.Port <= 0)
                throw new ArgumentException("A UDP port is required.", nameof(endpoint));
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
            var client = Interlocked.Exchange(ref _client, null);
            try { connectionCts?.Cancel(); } catch (ObjectDisposedException) { }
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
                throw new ObjectDisposedException(nameof(UdpTransport));
        }
    }
}
