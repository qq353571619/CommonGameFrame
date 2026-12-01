#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Net
{
    public sealed class LoopbackTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        public const int MaxFrameSize = NetworkProtocol.MaxFrameSize;
        public const int DefaultMaxReceiveMessages = TcpTransport.DefaultMaxReceiveMessages;
        public const long DefaultMaxReceiveBytes = TcpTransport.DefaultMaxReceiveBytes;
        public const int DefaultMaxSentPayloads = 256;
        public const long DefaultMaxSentBytes = 16L * 1024 * 1024;

        private readonly object _gate = new();
        private readonly PayloadQueue _incoming;
        private readonly List<byte[]> _sentPayloads = new();
        private readonly int _maxSentPayloads;
        private readonly long _maxSentBytes;
        private long _sentPayloadBytes;
        private int _state = (int)NetworkConnectionState.Disconnected;
        private int _disposed;

        public LoopbackTransport(
            int maxReceiveMessages = DefaultMaxReceiveMessages,
            long maxReceiveBytes = DefaultMaxReceiveBytes,
            int maxSentPayloads = DefaultMaxSentPayloads,
            long maxSentBytes = DefaultMaxSentBytes)
        {
            _incoming = new PayloadQueue(maxReceiveMessages, maxReceiveBytes);
            if (maxSentPayloads <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxSentPayloads));
            if (maxSentBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxSentBytes));
            MaxReceiveMessages = maxReceiveMessages;
            MaxReceiveBytes = maxReceiveBytes;
            _maxSentPayloads = maxSentPayloads;
            _maxSentBytes = maxSentBytes;
        }

        public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);
        public Exception? LastError => _incoming.LastError;
        public int ReceiveQueueCount => _incoming.Count;
        public long ReceiveQueueBytes => _incoming.Bytes;
        public int MaxReceiveMessages { get; }
        public long MaxReceiveBytes { get; }

        /// <summary>Returns a bounded snapshot so concurrent sends cannot mutate an exposed collection.</summary>
        public IReadOnlyCollection<byte[]> SentPayloads
        {
            get { lock (_gate) return _sentPayloads.ToArray(); }
        }

        public Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (endpoint == null)
                throw new ArgumentNullException(nameof(endpoint));
            lock (_gate)
            {
                ThrowIfDisposed();
                if (_state != (int)NetworkConnectionState.Disconnected)
                    throw new InvalidOperationException("Loopback transport is already connected or connecting.");
                _incoming.Reset();
                ClearSentPayloadsLocked();
                Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
            }
            return Task.CompletedTask;
        }

        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (payload.Length > MaxFrameSize)
                throw new ArgumentOutOfRangeException(nameof(payload), $"Frames cannot exceed {MaxFrameSize} bytes.");
            lock (_gate)
            {
                ThrowIfDisposed();
                if (_state != (int)NetworkConnectionState.Connected)
                    throw new InvalidOperationException("Loopback transport is not connected.");
                RecordSentPayloadLocked(payload.ToArray());
            }
            return Task.CompletedTask;
        }

        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
            => _incoming.ReceiveAsync(cancellationToken);

        public void EnqueueIncoming(byte[] payload)
        {
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));
            if (payload.Length > MaxFrameSize)
                throw new ArgumentOutOfRangeException(nameof(payload), $"Frames cannot exceed {MaxFrameSize} bytes.");
            lock (_gate)
            {
                ThrowIfDisposed();
                if (_state != (int)NetworkConnectionState.Connected)
                    throw new InvalidOperationException("Loopback transport is not connected.");
                _incoming.Enqueue((byte[])payload.Clone());
            }
        }

        public void Disconnect()
        {
            lock (_gate)
            {
                Volatile.Write(ref _state, (int)NetworkConnectionState.Disconnected);
                _incoming.Close();
                ClearSentPayloadsLocked();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                Volatile.Write(ref _state, (int)NetworkConnectionState.Disconnected);
                _incoming.Close();
                ClearSentPayloadsLocked();
            }
        }

        private void RecordSentPayloadLocked(byte[] payload)
        {
            while (_sentPayloads.Count > 0
                && (_sentPayloads.Count >= _maxSentPayloads || payload.Length > _maxSentBytes - _sentPayloadBytes))
            {
                _sentPayloadBytes -= _sentPayloads[0].Length;
                _sentPayloads.RemoveAt(0);
            }
            if (payload.Length > _maxSentBytes)
                return;
            _sentPayloads.Add(payload);
            _sentPayloadBytes += payload.Length;
        }

        private void ClearSentPayloadsLocked()
        {
            _sentPayloads.Clear();
            _sentPayloadBytes = 0;
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(LoopbackTransport));
        }
    }
}
