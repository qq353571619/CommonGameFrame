#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Net
{
    /// <summary>A cancellation-aware payload queue with optional message and byte watermarks.</summary>
    internal sealed class PayloadQueue
    {
        private readonly object _gate = new();
        private readonly Queue<byte[]> _payloads = new();
        private readonly List<TaskCompletionSource<bool>> _receiveWaiters = new();
        private readonly List<TaskCompletionSource<bool>> _spaceWaiters = new();
        private readonly int _maxMessages;
        private readonly long _maxBytes;
        private long _queuedBytes;
        private long _generation;
        private long _closedGeneration = -1;
        private bool _closed = true;
        private Exception? _error;
        private Exception? _lastCloseError;

        public PayloadQueue(int maxMessages = int.MaxValue, long maxBytes = long.MaxValue)
        {
            if (maxMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxMessages));
            if (maxBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            _maxMessages = maxMessages;
            _maxBytes = maxBytes;
        }

        public int Count
        {
            get { lock (_gate) return _payloads.Count; }
        }

        public long Bytes
        {
            get { lock (_gate) return _queuedBytes; }
        }

        public Exception? LastError
        {
            get { lock (_gate) return _error; }
        }

        public long Generation
        {
            get { lock (_gate) return _generation; }
        }

        public void Enqueue(byte[] payload)
            => Enqueue(payload, Generation);

        public void Enqueue(byte[] payload, long generation)
            => TryEnqueue(payload, generation, throwOnFull: true);

        public bool TryEnqueue(byte[] payload, long generation)
            => TryEnqueue(payload, generation, throwOnFull: false);

        private bool TryEnqueue(byte[] payload, long generation, bool throwOnFull)
        {
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));

            lock (_gate)
            {
                ThrowIfGenerationChangedLocked(generation);
                ThrowIfClosed();
                if (_payloads.Count >= _maxMessages || payload.Length > _maxBytes - _queuedBytes)
                {
                    if (throwOnFull)
                        throw new InvalidOperationException("The payload queue has no capacity for this frame.");
                    return false;
                }
                _payloads.Enqueue(payload);
                _queuedBytes += payload.Length;
                SignalOne(_receiveWaiters);
                return true;
            }
        }

        public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            var generation = -1L;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TaskCompletionSource<bool> waiter;
                lock (_gate)
                {
                    ThrowIfGenerationChangedLocked(generation);
                    if (_payloads.Count > 0)
                        return DequeueLocked();
                    ThrowIfClosed();
                    generation = _generation;
                    waiter = NewWaiter();
                    _receiveWaiters.Add(waiter);
                }

                await WaitForSignalAsync(waiter, _receiveWaiters, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task WaitForCapacityAsync(
            int payloadBytes,
            CancellationToken cancellationToken = default,
            long expectedGeneration = -1)
        {
            if (payloadBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(payloadBytes));

            var generation = expectedGeneration;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TaskCompletionSource<bool> waiter;
                lock (_gate)
                {
                    ThrowIfGenerationChangedLocked(generation);
                    ThrowIfClosed();
                    if (payloadBytes > _maxBytes)
                        throw new InvalidDataException($"A {payloadBytes}-byte frame exceeds the {_maxBytes}-byte receive queue.");
                    if (_payloads.Count < _maxMessages && payloadBytes <= _maxBytes - _queuedBytes)
                        return;
                    generation = _generation;
                    waiter = NewWaiter();
                    _spaceWaiters.Add(waiter);
                }

                await WaitForSignalAsync(waiter, _spaceWaiters, cancellationToken).ConfigureAwait(false);
            }
        }

        public void Close(Exception? error = null)
        {
            lock (_gate)
            {
                if (_closed)
                    return;
                _closed = true;
                _error = error;
                _closedGeneration = _generation;
                _lastCloseError = error ?? new IOException("Network transport is disconnected.");
                SignalAll(_receiveWaiters, _lastCloseError);
                SignalAll(_spaceWaiters, _lastCloseError);
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                if (!_closed)
                    throw new InvalidOperationException("Only a closed payload queue can be reset.");
                _closed = false;
                _generation++;
                _error = null;
                _payloads.Clear();
                _queuedBytes = 0;
                _receiveWaiters.Clear();
                _spaceWaiters.Clear();
            }
        }

        private byte[] DequeueLocked()
        {
            var payload = _payloads.Dequeue();
            _queuedBytes -= payload.Length;
            SignalOne(_spaceWaiters);
            return payload;
        }

        private void ThrowIfClosed()
        {
            if (!_closed)
                return;
            if (_error != null)
                ExceptionDispatchInfo.Capture(_error).Throw();
            throw new IOException("Network transport is disconnected.");
        }

        private void ThrowIfGenerationChangedLocked(long generation)
        {
            if (generation < 0 || generation == _generation)
                return;
            if (_closedGeneration == generation && _lastCloseError != null)
                ExceptionDispatchInfo.Capture(_lastCloseError).Throw();
            throw new IOException("The payload queue was reset while an operation was waiting.");
        }

        private static TaskCompletionSource<bool> NewWaiter()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task WaitForSignalAsync(
            TaskCompletionSource<bool> waiter,
            List<TaskCompletionSource<bool>> waiters,
            CancellationToken cancellationToken)
        {
            try
            {
                using (cancellationToken.Register(() => waiter.TrySetCanceled(cancellationToken)))
                    await waiter.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                    waiters.Remove(waiter);
            }
        }

        private static void SignalOne(List<TaskCompletionSource<bool>> waiters)
        {
            for (var index = waiters.Count - 1; index >= 0; index--)
            {
                var waiter = waiters[index];
                waiters.RemoveAt(index);
                if (waiter.TrySetResult(true))
                    return;
            }
        }

        private static void SignalAll(List<TaskCompletionSource<bool>> waiters, Exception error)
        {
            foreach (var waiter in waiters)
                waiter.TrySetException(error);
            waiters.Clear();
        }
    }
}
