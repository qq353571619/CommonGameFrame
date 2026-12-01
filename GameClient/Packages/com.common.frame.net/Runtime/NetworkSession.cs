#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Net
{
    public sealed class NetworkSession : IDisposable
    {
        private static readonly TimeSpan MaximumReconnectDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan MaximumMaintenanceDelay = TimeSpan.FromMinutes(1);

        private readonly object _gate = new();
        private readonly object _eventGate = new();
        private readonly INetworkTransportFactory _factory;
        private readonly NetworkSessionOptions _options;
        private readonly IEventBus _events;
        private readonly INetworkMessageCodec _codec;
        private readonly SemaphoreSlim _connectLock = new(1, 1);
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly CancellationToken _disposeToken;
        private Connection? _connection;
        private ReconnectOperation? _reconnect;
        private Task? _lastReceiveTask;
        private Uri? _endpoint;
        private int _state = (int)NetworkConnectionState.Disconnected;
        private int _disposed;
        private bool _stopRequested = true;
        private long _lastReceivedTicks;
        private long _lastHeartbeatTicks;
        private long _stateVersion;

        public NetworkSession(INetworkTransport transport, IEventBus events)
            : this(new SingleTransportFactory(transport), events, new NetworkSessionOptions { AutoReconnect = false }) { }

        public NetworkSession(INetworkTransportFactory factory, IEventBus events, NetworkSessionOptions? options = null)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _options = (options ?? new NetworkSessionOptions()).CopyAndValidate();
            _codec = _options.MessageCodec
                ?? new BuiltInNetworkMessageCodec(_options.ProtocolVersion, _options.HeartbeatMessageId);
            _disposeToken = _disposeCts.Token;
        }

        public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);
        public int ProtocolVersion => _options.ProtocolVersion;
        public INetworkMessageCodec MessageCodec => _codec;
        public DateTime LastReceivedUtc => new(Volatile.Read(ref _lastReceivedTicks), DateTimeKind.Utc);

        /// <summary>The current receive loop, or the last one after a disconnect. Expected cancellation completes normally.</summary>
        public Task ReceiveLoopTask
        {
            get
            {
                lock (_gate)
                    return _connection?.ReceiveTask ?? _lastReceiveTask ?? Task.CompletedTask;
            }
        }

        public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
            if (endpoint == null)
                throw new ArgumentNullException(nameof(endpoint));
            cancellationToken.ThrowIfCancellationRequested();
            if (!_connectLock.Wait(0))
                throw new InvalidOperationException("A network connection attempt is already in progress.");

            try
            {
                await ConnectInternalAsync(endpoint, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _connectLock.Release();
            }
        }

        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
            => SendAsync(ReadOnlyMemory<byte>.Empty, payload, cancellationToken);

        public Task SendAsync(int messageId, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            var connection = GetConnectedConnection();
            byte[] frame;
            if (_codec is BuiltInNetworkMessageCodec)
            {
                frame = NetworkProtocol.Encode(_options.ProtocolVersion, messageId, NetworkMessageKind.Normal, payload.Span);
            }
            else
            {
                if (messageId != 0)
                    throw new InvalidOperationException("Use SendAsync(header, body) when a custom message codec is configured.");
                frame = _codec.Encode(ReadOnlySpan<byte>.Empty, payload.Span);
            }
            if (frame.Length > _codec.MaxFrameSize)
                throw new ArgumentOutOfRangeException(nameof(frame), $"Frames cannot exceed {_codec.MaxFrameSize} bytes.");
            return SendOnConnectionAsync(connection, frame, cancellationToken);
        }

        public Task SendAsync(
            ReadOnlyMemory<byte> header,
            ReadOnlyMemory<byte> body,
            CancellationToken cancellationToken = default)
        {
            var connection = GetConnectedConnection();
            var frame = _codec.Encode(header.Span, body.Span);
            if (frame.Length > _codec.MaxFrameSize)
                throw new ArgumentOutOfRangeException(nameof(frame), $"Frames cannot exceed {_codec.MaxFrameSize} bytes.");
            return SendOnConnectionAsync(connection, frame, cancellationToken);
        }

        public Task SendAsync(
            NetworkMessageHeader header,
            ReadOnlyMemory<byte> body,
            CancellationToken cancellationToken = default)
            => SendAsync(header.Encode(), body, cancellationToken);

        public void Disconnect()
        {
            Connection? connection;
            ReconnectOperation? reconnect;
            long stateVersion;
            lock (_gate)
            {
                _stopRequested = true;
                connection = _connection;
                reconnect = _reconnect;
                _connection = null;
                _reconnect = null;
                stateVersion = SetStateLocked(NetworkConnectionState.Disconnected);
            }

            if (reconnect != null)
            {
                TryCancel(reconnect.Cts);
                TryDispose(reconnect.Cts);
            }
            connection?.Dispose();
            PublishState(NetworkConnectionState.Disconnected, stateVersion);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            TryCancel(_disposeCts);
            Disconnect();
            TryDispose(_disposeCts);
        }

        private async Task ConnectInternalAsync(Uri endpoint, CancellationToken cancellationToken)
        {
            long connectingVersion;
            lock (_gate)
            {
                ThrowIfDisposed();
                if (_connection != null || _reconnect != null || State != NetworkConnectionState.Disconnected)
                    throw new InvalidOperationException($"Network session cannot connect from state '{State}'.");
                _stopRequested = false;
                _endpoint = endpoint;
                connectingVersion = SetStateLocked(NetworkConnectionState.Connecting);
            }
            PublishState(NetworkConnectionState.Connecting, connectingVersion);

            INetworkTransport transport;
            try
            {
                transport = CreateTransport(endpoint);
            }
            catch (Exception exception)
            {
                FailExplicitConnection(null, exception, publishError: true);
                throw;
            }

            Connection connection;
            try
            {
                connection = new Connection(transport, CancellationTokenSource.CreateLinkedTokenSource(_disposeToken));
            }
            catch (Exception exception)
            {
                TryDisposeTransport(transport);
                FailExplicitConnection(null, exception, publishError: true);
                throw;
            }

            lock (_gate)
            {
                if (_disposed != 0 || _stopRequested || _connection != null)
                {
                    connection.Dispose();
                    if (_disposed != 0)
                        throw new ObjectDisposedException(nameof(NetworkSession));
                    throw new OperationCanceledException("The network connection attempt was cancelled.");
                }
                _connection = connection;
            }

            long connectedVersion = 0;
            try
            {
                using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(connection.Token, cancellationToken);
                if (_options.ConnectTimeout != Timeout.InfiniteTimeSpan)
                    connectCancellation.CancelAfter(_options.ConnectTimeout);
                await transport.ConnectAsync(endpoint, connectCancellation.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!IsCurrentLocked(connection))
                    {
                        if (_disposed != 0)
                            throw new ObjectDisposedException(nameof(NetworkSession));
                        throw new OperationCanceledException("The network connection attempt was cancelled.");
                    }
                    connectedVersion = SetStateLocked(NetworkConnectionState.Connected);
                    ResetReceiveClockLocked();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                FailExplicitConnection(connection, null, publishError: false);
                throw;
            }
            catch (Exception exception)
            {
                FailExplicitConnection(connection, exception, publishError: true);
                throw;
            }

            PublishState(NetworkConnectionState.Connected, connectedVersion);
            if (IsCurrent(connection))
                StartConnection(connection);
        }

        private void FailExplicitConnection(Connection? connection, Exception? exception, bool publishError)
        {
            var changed = false;
            long stateVersion = 0;
            lock (_gate)
            {
                if (connection != null)
                {
                    if (ReferenceEquals(_connection, connection))
                    {
                        _connection = null;
                        _stopRequested = true;
                        stateVersion = SetStateLocked(NetworkConnectionState.Disconnected);
                        changed = true;
                    }
                }
                else if (_disposed == 0 && _connection == null && State == NetworkConnectionState.Connecting)
                {
                    _stopRequested = true;
                    stateVersion = SetStateLocked(NetworkConnectionState.Disconnected);
                    changed = true;
                }
            }

            if (!changed)
                return;
            connection?.Dispose();
            if (_disposed != 0)
                return;
            if (publishError && exception != null)
                _events.Publish(new NetworkError("Connection failed.", exception));
            PublishState(NetworkConnectionState.Disconnected, stateVersion);
        }

        private void StartConnection(Connection connection)
        {
            Task receiveTask;
            lock (_gate)
            {
                if (!IsCurrentLocked(connection))
                    return;
            }

            receiveTask = ReceiveLoopAsync(connection, connection.Token);
            lock (_gate)
            {
                connection.SetReceiveTask(receiveTask);
                _lastReceiveTask = receiveTask;
                if (IsCurrentLocked(connection))
                    connection.MaintenanceTask = MaintenanceLoopAsync(connection, connection.Token);
            }
        }

        private async Task ReceiveLoopAsync(Connection connection, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var frame = await connection.Transport.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                    if (!IsCurrent(connection))
                        return;

                    using var marker = PerformanceMarkers.NetworkReceive.Auto();
                    NetworkProtocolMessage message;
                    try
                    {
                        if (frame.Length > _codec.MaxFrameSize)
                            throw new InvalidDataException($"A network frame cannot exceed {_codec.MaxFrameSize} bytes.");
                        message = _codec.Decode(frame);
                        if (message.ProtocolVersion > 0 && message.ProtocolVersion != _options.ProtocolVersion)
                            throw new InvalidDataException(
                                $"Protocol version {message.ProtocolVersion} is not supported; expected {_options.ProtocolVersion}.");
                    }
                    catch (Exception exception)
                    {
                        HandleConnectionFailure(connection, exception);
                        return;
                    }

                    Volatile.Write(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);
                    if (message.Kind == NetworkMessageKind.Heartbeat)
                        continue;
                    _events.Publish(new NetworkMessageReceived(message));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                if (!cancellationToken.IsCancellationRequested)
                    HandleConnectionFailure(connection, connection.Transport.LastError ?? exception);
            }
        }

        private async Task MaintenanceLoopAsync(Connection connection, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var nowTicks = DateTime.UtcNow.Ticks;
                    var receiveTimeoutRemaining = GetReceiveTimeoutRemaining(nowTicks);
                    if (receiveTimeoutRemaining != Timeout.InfiniteTimeSpan && receiveTimeoutRemaining <= TimeSpan.Zero)
                    {
                        var exception = new TimeoutException("No network frame was received before the receive timeout.");
                        HandleConnectionFailure(connection, exception);
                        return;
                    }

                    if (_options.HeartbeatInterval != Timeout.InfiniteTimeSpan
                        && nowTicks - Volatile.Read(ref _lastHeartbeatTicks) >= _options.HeartbeatInterval.Ticks)
                    {
                        var heartbeat = _codec.EncodeHeartbeat();
                        using var heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        if (receiveTimeoutRemaining != Timeout.InfiniteTimeSpan)
                            heartbeatCancellation.CancelAfter(receiveTimeoutRemaining < MaximumMaintenanceDelay
                                ? receiveTimeoutRemaining
                                : MaximumMaintenanceDelay);
                        try
                        {
                            await SendOnConnectionAsync(connection, heartbeat, heartbeatCancellation.Token).ConfigureAwait(false);
                            Volatile.Write(ref _lastHeartbeatTicks, DateTime.UtcNow.Ticks);
                        }
                        catch (OperationCanceledException)
                            when (heartbeatCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                        {
                            var remaining = GetReceiveTimeoutRemaining(DateTime.UtcNow.Ticks);
                            if (remaining != Timeout.InfiniteTimeSpan && remaining <= TimeSpan.Zero)
                            {
                                var exception = new TimeoutException("No network frame was received before the receive timeout.");
                                HandleConnectionFailure(connection, exception);
                                return;
                            }
                        }
                        continue;
                    }

                    await Task.Delay(GetNextMaintenanceDelay(nowTicks), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                HandleConnectionFailure(connection, connection.Transport.LastError ?? exception);
            }
        }

        private TimeSpan GetReceiveTimeoutRemaining(long nowTicks)
        {
            if (_options.ReceiveTimeout == Timeout.InfiniteTimeSpan)
                return Timeout.InfiniteTimeSpan;
            return _options.ReceiveTimeout - TimeSpan.FromTicks(nowTicks - Volatile.Read(ref _lastReceivedTicks));
        }

        private TimeSpan GetNextMaintenanceDelay(long nowTicks)
        {
            var delay = MaximumMaintenanceDelay;
            var receiveRemaining = GetReceiveTimeoutRemaining(nowTicks);
            if (receiveRemaining != Timeout.InfiniteTimeSpan && receiveRemaining < delay)
                delay = receiveRemaining;
            if (_options.HeartbeatInterval != Timeout.InfiniteTimeSpan)
            {
                var remaining = _options.HeartbeatInterval - TimeSpan.FromTicks(nowTicks - Volatile.Read(ref _lastHeartbeatTicks));
                if (remaining < delay)
                    delay = remaining;
            }
            if (delay <= TimeSpan.Zero)
                return TimeSpan.FromMilliseconds(1);
            return delay;
        }

        private void HandleConnectionFailure(Connection connection, Exception exception)
        {
            ReconnectOperation? reconnect = null;
            long stateVersion = 0;
            lock (_gate)
            {
                if (!IsCurrentLocked(connection))
                    return;
                _connection = null;
                if (_options.AutoReconnect && _options.MaxReconnectAttempts > 0)
                {
                    stateVersion = SetStateLocked(NetworkConnectionState.Connecting);
                    reconnect = new ReconnectOperation();
                    _reconnect = reconnect;
                }
                else
                {
                    _stopRequested = true;
                    stateVersion = SetStateLocked(NetworkConnectionState.Disconnected);
                }
            }

            var failure = connection.Transport.LastError ?? exception;
            connection.Dispose();
            _events.Publish(new NetworkError("Connection lost.", failure));

            if (reconnect == null)
            {
                PublishState(NetworkConnectionState.Disconnected, stateVersion);
                return;
            }

            PublishState(NetworkConnectionState.Connecting, stateVersion);
            lock (_gate)
            {
                if (_disposed == 0 && !_stopRequested && ReferenceEquals(_reconnect, reconnect))
                    reconnect.Task = Task.Run(() => ReconnectLoopAsync(reconnect, reconnect.Token));
                else
                    TryDispose(reconnect.Cts);
            }
        }

        private async Task ReconnectLoopAsync(ReconnectOperation operation, CancellationToken cancellationToken)
        {
            for (var attempt = 1; attempt <= _options.MaxReconnectAttempts; attempt++)
            {
                try
                {
                    await Task.Delay(GetReconnectDelay(attempt), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                if (!IsCurrentReconnect(operation))
                    return;

                INetworkTransport transport;
                try
                {
                    transport = CreateTransport(_endpoint!);
                }
                catch (Exception exception)
                {
                    if (!PublishReconnectFailure(operation, attempt, exception))
                        return;
                    continue;
                }

                Connection connection;
                try
                {
                    connection = new Connection(transport, CancellationTokenSource.CreateLinkedTokenSource(_disposeToken));
                }
                catch (Exception exception)
                {
                    TryDisposeTransport(transport);
                    if (!PublishReconnectFailure(operation, attempt, exception))
                        return;
                    continue;
                }

                lock (_gate)
                {
                    if (!IsCurrentReconnect(operation))
                    {
                        connection.Dispose();
                        return;
                    }
                    _connection = connection;
                }

                try
                {
                    using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                    if (_options.ConnectTimeout != Timeout.InfiniteTimeSpan)
                        connectCancellation.CancelAfter(_options.ConnectTimeout);
                    await transport.ConnectAsync(_endpoint!, connectCancellation.Token).ConfigureAwait(false);
                    long connectedVersion;
                    lock (_gate)
                    {
                        if (!IsCurrentReconnect(operation) || !IsCurrentLocked(connection))
                        {
                            connection.Dispose();
                            return;
                        }
                        _reconnect = null;
                        connectedVersion = SetStateLocked(NetworkConnectionState.Connected);
                        ResetReceiveClockLocked();
                    }

                    TryDispose(operation.Cts);
                    PublishState(NetworkConnectionState.Connected, connectedVersion);
                    if (IsCurrent(connection))
                        StartConnection(connection);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    RemoveFailedConnection(connection);
                    connection.Dispose();
                    return;
                }
                catch (Exception exception)
                {
                    var failure = transport.LastError ?? exception;
                    RemoveFailedConnection(connection);
                    connection.Dispose();
                    if (!PublishReconnectFailure(operation, attempt, failure))
                        return;
                }
            }
        }

        private bool PublishReconnectFailure(ReconnectOperation operation, int attempt, Exception exception)
        {
            if (!IsCurrentReconnect(operation))
                return false;
            _events.Publish(new NetworkError($"Reconnect attempt {attempt} failed.", exception));
            if (attempt < _options.MaxReconnectAttempts)
                return true;

            long stateVersion;
            lock (_gate)
            {
                if (!ReferenceEquals(_reconnect, operation))
                    return false;
                _reconnect = null;
                _stopRequested = true;
                stateVersion = SetStateLocked(NetworkConnectionState.Disconnected);
            }
            TryDispose(operation.Cts);
            PublishState(NetworkConnectionState.Disconnected, stateVersion);
            return false;
        }

        private void RemoveFailedConnection(Connection connection)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_connection, connection))
                    _connection = null;
            }
        }

        private TimeSpan GetReconnectDelay(int attempt)
        {
            var maximumMilliseconds = MaximumReconnectDelay.TotalMilliseconds;
            var milliseconds = Math.Min(_options.ReconnectDelay.TotalMilliseconds, maximumMilliseconds);
            for (var index = 1; index < attempt && milliseconds < maximumMilliseconds; index++)
                milliseconds = Math.Min(milliseconds * 2, maximumMilliseconds);
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        private INetworkTransport CreateTransport(Uri endpoint)
            => _factory is IEndpointNetworkTransportFactory endpointFactory
                ? endpointFactory.Create(endpoint)
                : _factory.Create();

        private Connection GetConnectedConnection()
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (State != NetworkConnectionState.Connected || _connection == null)
                    throw new InvalidOperationException("Network session is not connected.");
                return _connection;
            }
        }

        private async Task SendOnConnectionAsync(Connection connection, byte[] frame, CancellationToken cancellationToken)
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Token);
            await SendCoreAsync(connection, frame, linkedCancellation.Token, cancellationToken).ConfigureAwait(false);
        }

        private async Task SendCoreAsync(
            Connection connection,
            byte[] frame,
            CancellationToken linkedToken,
            CancellationToken cancellationToken)
        {
            try
            {
                using var marker = PerformanceMarkers.NetworkSend.Auto();
                await connection.Transport.SendAsync(frame, linkedToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (connection.Token.IsCancellationRequested || _disposed != 0)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (!connection.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    HandleConnectionFailure(connection, connection.Transport.LastError ?? exception);
                throw;
            }
        }

        private bool IsCurrent(Connection connection)
        {
            lock (_gate)
                return IsCurrentLocked(connection);
        }

        private bool IsCurrentLocked(Connection connection)
            => _disposed == 0 && !_stopRequested && ReferenceEquals(_connection, connection);

        private bool IsCurrentReconnect(ReconnectOperation operation)
        {
            lock (_gate)
                return _disposed == 0 && !_stopRequested && ReferenceEquals(_reconnect, operation);
        }

        private void ResetReceiveClockLocked()
        {
            var now = DateTime.UtcNow.Ticks;
            Volatile.Write(ref _lastReceivedTicks, now);
            Volatile.Write(ref _lastHeartbeatTicks, now);
        }

        private long SetStateLocked(NetworkConnectionState state)
        {
            Volatile.Write(ref _state, (int)state);
            return Interlocked.Increment(ref _stateVersion);
        }

        private void PublishState(NetworkConnectionState state, long version)
        {
            lock (_eventGate)
            {
                lock (_gate)
                {
                    if (_stateVersion != version || State != state)
                        return;
                }
                _events.Publish(new NetworkStateChanged(state));
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed != 0)
                throw new ObjectDisposedException(nameof(NetworkSession));
        }

        private static void TryCancel(CancellationTokenSource source)
        {
            try { source.Cancel(); } catch (ObjectDisposedException) { }
        }

        private static void TryDispose(CancellationTokenSource source)
        {
            try { source.Dispose(); } catch (ObjectDisposedException) { }
        }

        private static void TryDisposeTransport(INetworkTransport transport)
        {
            try { transport.Dispose(); } catch (Exception) { }
        }

        private sealed class Connection : IDisposable
        {
            private readonly TaskCompletionSource<Task> _receiveTaskSource =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _disposed;
            public INetworkTransport Transport { get; }
            public CancellationTokenSource Cts { get; }
            public CancellationToken Token { get; }
            public Task ReceiveTask { get; }
            public Task? MaintenanceTask { get; set; }

            public Connection(INetworkTransport transport, CancellationTokenSource cts)
            {
                Transport = transport;
                Cts = cts;
                Token = cts.Token;
                ReceiveTask = _receiveTaskSource.Task.Unwrap();
            }

            public void SetReceiveTask(Task task)
                => _receiveTaskSource.TrySetResult(task);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                TryCancel(Cts);
                TryDisposeTransport(Transport);
                TryDispose(Cts);
                _receiveTaskSource.TrySetResult(Task.CompletedTask);
            }
        }

        private sealed class ReconnectOperation
        {
            public CancellationTokenSource Cts { get; } = new();
            public CancellationToken Token { get; }
            public Task Task { get; set; } = Task.CompletedTask;

            public ReconnectOperation() => Token = Cts.Token;
        }
    }
}
