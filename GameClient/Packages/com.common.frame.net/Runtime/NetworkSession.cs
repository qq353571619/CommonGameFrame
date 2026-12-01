#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Net
{
    /// <summary>
    /// 网络会话：框架里唯一对业务暴露的连接对象，负责状态机、收发、心跳、超时判定与自动重连。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 分层职责：Session 管「连接的生命周期与语义」，<see cref="INetworkTransport"/> 管「字节搬运」，
    /// <see cref="INetworkMessageCodec"/> 管「帧格式」。三者互不越界，
    /// 所以换传输协议（TCP → WebSocket）不影响重连逻辑，换帧格式不影响心跳与超时。
    /// </para>
    /// <para>
    /// 线程模型：所有方法都可从任意线程调用。内部状态由 <c>_gate</c> 保护，
    /// 状态事件由 <c>_eventGate</c> 串行化后发布。
    /// <b>事件一律在锁外发布</b>——事件处理器里很可能会回调 Session（比如收到断线就去读队列长度），
    /// 若持锁发布就会立刻自锁。这是本类最重要的并发约束。
    /// </para>
    /// <para>
    /// 重连语义：只在 <see cref="NetworkSessionOptions.AutoReconnect"/> 打开且
    /// <see cref="NetworkSessionOptions.MaxReconnectAttempts"/> 大于 0 时生效。
    /// 重连期间状态为 <see cref="NetworkConnectionState.Connecting"/>，
    /// 发送会直接失败（不会排队），因为排队的消息在恢复后往往已经过期，静默补发反而制造状态错乱。
    /// </para>
    /// <para>
    /// 背压策略：不在这里做，而是由 Transport 的接收队列（<see cref="PayloadQueue"/>）承担。
    /// Session 的接收循环读一帧、处理一帧，天然把消费速度反向传递给读取速度。
    /// </para>
    /// </remarks>
    public sealed class NetworkSession : IDisposable
    {
        /// <summary>单次重连退避的上限。指数退避不能无限增长，否则长时间断网后要等很久才能恢复。</summary>
        private static readonly TimeSpan MaximumReconnectDelay = TimeSpan.FromSeconds(30);

        /// <summary>维护循环的最长休眠时间。保证即使心跳与超时都关闭，循环也能定期醒来检查取消。</summary>
        private static readonly TimeSpan MaximumMaintenanceDelay = TimeSpan.FromMinutes(1);

        /// <summary>保护连接、重连、状态位等全部可变状态。锁内禁止任何 IO 与事件发布。</summary>
        private readonly object _gate = new();

        /// <summary>串行化状态事件发布。仅用于保证事件顺序，不与 <c>_gate</c> 嵌套获取时形成环。</summary>
        private readonly object _eventGate = new();

        /// <summary>传输工厂。重连时靠它创建全新的 Transport 实例，因此断线后必须能再次调用。</summary>
        private readonly INetworkTransportFactory _factory;

        /// <summary>构造时快照下来的选项。之后外部修改原始对象不会影响本会话，避免运行期配置漂移。</summary>
        private readonly NetworkSessionOptions _options;

        /// <summary>事件总线。所有对外通知（状态变化、收到消息、错误）都从这里发出。</summary>
        private readonly IEventBus _events;

        /// <summary>消息编解码器。未显式配置时使用内置实现。</summary>
        private readonly INetworkMessageCodec _codec;

        /// <summary>连接互斥量。用「尝试获取、失败即抛」的语义拒绝并发连接，而不是排队等待。</summary>
        private readonly SemaphoreSlim _connectLock = new(1, 1);

        /// <summary>会话级的取消源。仅在 <see cref="Dispose"/> 时取消，生命周期与本对象一致。</summary>
        private readonly CancellationTokenSource _disposeCts = new();

        /// <summary>会话级取消令牌。用于让所有子连接的 CTS 在 Dispose 时级联取消。</summary>
        private readonly CancellationToken _disposeToken;

        /// <summary>当前连接。为 <c>null</c> 表示没有活跃连接（可能正在重连）。仅在 <c>_gate</c> 内读写。</summary>
        private Connection? _connection;

        /// <summary>正在进行的重连操作。非 <c>null</c> 表示处于重连流程中。</summary>
        private ReconnectOperation? _reconnect;

        /// <summary>最近一次接收循环任务。连接断开后仍保留，便于外部等待「接收确实已结束」。</summary>
        private Task? _lastReceiveTask;

        /// <summary>最近一次连接的目标地址。重连必须复用同一个地址，所以必须记住它。</summary>
        private Uri? _endpoint;

        /// <summary>连接状态。用 <see cref="Volatile"/> 读写，允许无锁快速读取。</summary>
        private int _state = (int)NetworkConnectionState.Disconnected;

        /// <summary>是否已释放。用 <see cref="Interlocked"/> 保证 Dispose 只生效一次。</summary>
        private int _disposed;

        /// <summary>是否已被要求停止。主动断开或重连彻底失败时置位，用于让所有「这条连接还算不算当前连接」的判断失效。</summary>
        private bool _stopRequested = true;

        /// <summary>最近一次收到帧的 UTC 时间（Ticks）。IO 线程写、维护循环读，因此用 Volatile 访问。</summary>
        private long _lastReceivedTicks;

        /// <summary>最近一次发出心跳的 UTC 时间（Ticks）。</summary>
        private long _lastHeartbeatTicks;

        /// <summary>状态版本号。每次状态变更自增，用于抑制「迟到的旧状态事件」。</summary>
        private long _stateVersion;

        /// <summary>用单个 Transport 构造会话，关闭自动重连。</summary>
        /// <param name="transport">已创建好的传输实例。</param>
        /// <param name="events">事件总线。</param>
        /// <exception cref="ArgumentNullException">任一参数为 <c>null</c> 时抛出。</exception>
        /// <remarks>
        /// 这个重载服务于「传输实例已经确定、且不需要重建」的场景（测试、单连接代理）。
        /// 之所以强制关掉自动重连：重连必须能造出**新的** Transport 实例，
        /// 而单实例工厂永远返回同一个已断开的对象，重连必然连续失败并刷出一串错误事件。
        /// </remarks>
        public NetworkSession(INetworkTransport transport, IEventBus events)
            : this(new SingleTransportFactory(transport), events, new NetworkSessionOptions { AutoReconnect = false }) { }

        /// <summary>用传输工厂构造会话。</summary>
        /// <param name="factory">传输工厂，每次连接/重连都会调用它创建新实例。</param>
        /// <param name="events">事件总线。</param>
        /// <param name="options">会话选项；为 <c>null</c> 时使用默认值。</param>
        /// <exception cref="ArgumentNullException"><paramref name="factory"/> 或 <paramref name="events"/> 为 <c>null</c> 时抛出。</exception>
        /// <exception cref="ArgumentOutOfRangeException">选项校验失败时抛出。</exception>
        public NetworkSession(INetworkTransportFactory factory, IEventBus events, NetworkSessionOptions? options = null)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _events = events ?? throw new ArgumentNullException(nameof(events));

            // 复制并校验：既把非法配置挡在构造期，也切断调用方与内部配置之间的引用，
            // 避免运行期有人改了原始 options 导致「已连接会话的协议版本突然变了」这种诡异问题。
            _options = (options ?? new NetworkSessionOptions()).CopyAndValidate();

            // 内置 Codec 需要知道协议版本与心跳消息 Id，所以必须等 options 就绪后才能创建。
            _codec = _options.MessageCodec
                ?? new BuiltInNetworkMessageCodec(_options.ProtocolVersion, _options.HeartbeatMessageId);
            _disposeToken = _disposeCts.Token;
        }

        /// <summary>当前连接状态。</summary>
        public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);

        /// <summary>本会话使用的协议版本。与帧头里的版本号应一致，不一致的入站帧会被判定为断线。</summary>
        public int ProtocolVersion => _options.ProtocolVersion;

        /// <summary>本会话使用的编解码器。业务在自定义拼帧时可能需要直接调用。</summary>
        public INetworkMessageCodec MessageCodec => _codec;

        /// <summary>最近一次收到帧的 UTC 时间。可用来给 UI 显示「最后活跃时间」或做弱网诊断。</summary>
        public DateTime LastReceivedUtc => new(Volatile.Read(ref _lastReceivedTicks), DateTimeKind.Utc);

        /// <summary>The current receive loop, or the last one after a disconnect. Expected cancellation completes normally.</summary>
        /// <remarks>
        /// 断开连接后依然返回「上一次的接收循环」，而不是立刻变成已完成——
        /// 这样外部在收到断线事件后仍能 await 到接收协程真正退出的那一刻，
        /// 从而安全地释放与接收相关的下游资源。正常取消会以「成功完成」结束，不产生异常。
        /// </remarks>
        public Task ReceiveLoopTask
        {
            get
            {
                lock (_gate)
                    return _connection?.ReceiveTask ?? _lastReceiveTask ?? Task.CompletedTask;
            }
        }

        /// <summary>建立连接。</summary>
        /// <param name="endpoint">目标地址，scheme 决定使用哪种 Transport。</param>
        /// <param name="cancellationToken">连接取消令牌。</param>
        /// <returns>连接建立完成的任务。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="endpoint"/> 为 <c>null</c> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">已有连接尝试在进行，或当前不处于可连接状态时抛出。</exception>
        /// <exception cref="OperationCanceledException">取消令牌被触发时抛出。</exception>
        /// <exception cref="ObjectDisposedException">会话已释放时抛出。</exception>
        /// <remarks>
        /// 注意这里**不会**走自动重连：显式连接失败就是失败，把原因抛给调用方。
        /// 只有「已建立的连接意外断开」才触发重连，否则用户点一次连接、程序偷偷重试三次，
        /// 排障时看到的错误信息会与真实首次失败原因完全不同。
        /// </remarks>
        public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
            if (endpoint == null)
                throw new ArgumentNullException(nameof(endpoint));
            cancellationToken.ThrowIfCancellationRequested();

            // Wait(0) 即「非阻塞抢锁」：抢不到说明另一次连接正在进行，直接失败。
            // 不用 await 排队，是因为两个并发连接请求里必定有一个是误用，
            // 静默排队会让误用变成「连了两次」，最终留下一个无人持有的连接。
            if (!_connectLock.Wait(0))
                throw new InvalidOperationException("A network connection attempt is already in progress.");

            try
            {
                await ConnectInternalAsync(endpoint, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // 无论成功失败都释放，否则一次失败会让后续所有连接请求都被判为「正在连接中」。
                _connectLock.Release();
            }
        }

        /// <summary>发送原始载荷，不带消息 Id（消息 Id 固定为 0）。</summary>
        /// <param name="payload">业务载荷，由 Codec 负责加帧头。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>写入传输通道后完成的任务。</returns>
        /// <exception cref="InvalidOperationException">当前未连接，或配置了自定义 Codec 时抛出。</exception>
        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
            => SendAsync(ReadOnlyMemory<byte>.Empty, payload, cancellationToken);

        /// <summary>按消息 Id 发送载荷。</summary>
        /// <param name="messageId">消息 Id，写入内置帧头供对端路由。</param>
        /// <param name="payload">业务载荷。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>写入传输通道后完成的任务。</returns>
        /// <exception cref="InvalidOperationException">未连接；或配置了自定义 Codec 却传了非 0 的 <paramref name="messageId"/> 时抛出。</exception>
        /// <exception cref="ArgumentOutOfRangeException">编码后的帧超过 Codec 上限时抛出。</exception>
        /// <remarks>
        /// 对内置 Codec 走「直接拼帧」的快路径，对自定义 Codec 只允许 messageId 为 0。
        /// 原因是自定义 Codec 的帧头语义由业务定义，框架无法知道 messageId 该写在哪里，
        /// 与其猜一个位置写进去，不如要求业务改用「帧头 + 消息体」的重载。
        /// </remarks>
        public Task SendAsync(int messageId, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            // 先取连接再拼帧：未连接时应当快速失败，不必浪费一次编码与分配。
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

            // 再做一次上限校验：自定义 Codec 可能返回超过自身 MaxFrameSize 的帧，
            // 放到 Transport 里才失败的话，错误会变成「发送失败」而不是「帧非法」，定位会绕很多。
            if (frame.Length > _codec.MaxFrameSize)
                throw new ArgumentOutOfRangeException(nameof(frame), $"Frames cannot exceed {_codec.MaxFrameSize} bytes.");
            return SendOnConnectionAsync(connection, frame, cancellationToken);
        }

        /// <summary>用自定义帧头发送。</summary>
        /// <param name="header">帧头字节，为空时由 Codec 生成默认帧头。</param>
        /// <param name="body">消息体。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>写入传输通道后完成的任务。</returns>
        /// <exception cref="InvalidOperationException">未连接时抛出。</exception>
        /// <exception cref="ArgumentOutOfRangeException">编码后的帧超过 Codec 上限时抛出。</exception>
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

        /// <summary>用结构化帧头发送。</summary>
        /// <param name="header">帧头结构。</param>
        /// <param name="body">消息体。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>写入传输通道后完成的任务。</returns>
        /// <remarks>
        /// 这里先把帧头编码成字节再走 span 重载，相当于统一收敛到同一条发送路径。
        /// 代价是每次发送多一次 32 字节分配，换来的是「所有发送都经过同样的帧头校验」。
        /// </remarks>
        public Task SendAsync(
            NetworkMessageHeader header,
            ReadOnlyMemory<byte> body,
            CancellationToken cancellationToken = default)
            => SendAsync(header.Encode(), body, cancellationToken);

        /// <summary>主动断开连接。可重复调用。</summary>
        /// <remarks>
        /// <para>
        /// 顺序刻意是「锁内决策、锁外执行」：先在锁内一次性摘掉连接与重连对象、置状态，
        /// 再到锁外取消令牌、释放连接、发布事件。
        /// 这样做的收益是：事件处理器看到的连接状态已经是最终态，
        /// 不必担心自己处理事件时连接又被别的线程改回去。
        /// </para>
        /// <para>
        /// <c>_stopRequested = true</c> 是关键：它让仍在飞行中的 IO 回调（例如接收循环里的
        /// <see cref="HandleConnectionFailure"/>）在检查「我这条连接还算当前连接吗」时得到否定答案，
        /// 从而不会在主动断开之后再补发一次「连接丢失」错误事件。
        /// </para>
        /// </remarks>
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

            // 重连中的会话没有 _connection，但有 _reconnect；两者都要停掉，否则重连循环会继续建新连接。
            if (reconnect != null)
            {
                TryCancel(reconnect.Cts);
                TryDispose(reconnect.Cts);
            }

            // Dispose 连接会级联取消它的 CTS 并释放 Transport，
            // 于是接收循环与维护循环会在下一次检查令牌时退出。
            connection?.Dispose();
            PublishState(NetworkConnectionState.Disconnected, stateVersion);
        }

        /// <summary>释放会话。会先断开连接，再释放会话级令牌。</summary>
        /// <remarks>
        /// 用 <see cref="Interlocked.Exchange(ref int, int)"/> 做一次性门闸，保证并发 Dispose 只有一个真正执行。
        /// 释放顺序是「先取消会话令牌 → 再断开」：
        /// 取消令牌会让所有链接到它的子 CTS 一起取消，接收/维护循环因此立刻退出；
        /// 随后 Disconnect 才能干净地收尾，不会出现「Dispose 返回了但接收循环还在跑」的窗口期。
        /// </remarks>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            TryCancel(_disposeCts);
            Disconnect();
            TryDispose(_disposeCts);
        }

        /// <summary>连接主流程：状态校验 → 建 Transport → 建连接对象 → 连接 → 启动收发循环。</summary>
        /// <param name="endpoint">目标地址。</param>
        /// <param name="cancellationToken">调用方的取消令牌。</param>
        private async Task ConnectInternalAsync(Uri endpoint, CancellationToken cancellationToken)
        {
            long connectingVersion;
            lock (_gate)
            {
                ThrowIfDisposed();

                // 三个条件任一成立都拒绝连接：已有连接、正在重连、或状态不是 Disconnected。
                // 状态判断是冗余的（前两者已经覆盖），保留它是为了防住「状态被别的路径改成 Connecting
                // 但 _connection 与 _reconnect 都是 null」这种中间态。
                if (_connection != null || _reconnect != null || State != NetworkConnectionState.Disconnected)
                    throw new InvalidOperationException($"Network session cannot connect from state '{State}'.");
                _stopRequested = false;
                _endpoint = endpoint;
                connectingVersion = SetStateLocked(NetworkConnectionState.Connecting);
            }

            // 状态事件放在锁外：订阅方可能耗时，绝不能占着状态锁。
            PublishState(NetworkConnectionState.Connecting, connectingVersion);

            INetworkTransport transport;
            try
            {
                transport = CreateTransport(endpoint);
            }
            catch (Exception exception)
            {
                // 此时还没有 Connection 对象，所以传 null 让失败处理走「无连接」分支。
                FailExplicitConnection(null, exception, publishError: true);
                throw;
            }

            Connection connection;
            try
            {
                // 每个连接用自己的 CTS，并链接到会话级令牌：
                // Dispose 会话时能级联取消所有连接，而单次 Disconnect 只影响自己这一条。
                connection = new Connection(transport, CancellationTokenSource.CreateLinkedTokenSource(_disposeToken));
            }
            catch (Exception exception)
            {
                // Connection 构造失败时 Transport 已经创建但还没有归属，必须手动释放，否则连接对象泄漏。
                TryDisposeTransport(transport);
                FailExplicitConnection(null, exception, publishError: true);
                throw;
            }

            lock (_gate)
            {
                // 在「创建 Transport」与「登记连接」之间，可能有别的线程调用了 Disconnect/Dispose。
                // 这里再校验一次，避免把一条已经没人要的连接登记成当前连接。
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
                // 把「连接自身的取消令牌」与「调用方的取消令牌」合并，
                // 于是 Disconnect 与调用方取消都能中断 ConnectAsync。
                using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(connection.Token, cancellationToken);

                // 用 CancelAfter 实现连接超时。InfiniteTimeSpan 表示不设超时（业务自己控制）。
                // 这条超时是必需的：某些网络环境下 Socket Connect 可能挂几十秒，
                // 期间状态一直是 Connecting，用户看到的就是「卡住了」。
                if (_options.ConnectTimeout != Timeout.InfiniteTimeSpan)
                    connectCancellation.CancelAfter(_options.ConnectTimeout);
                await transport.ConnectAsync(endpoint, connectCancellation.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    // 连接期间可能已被 Disconnect：此时这条连接已不再是当前连接，
                    // 即使 TCP 握手成功也不能上报 Connected，否则会留下一条无人使用的死连接。
                    if (!IsCurrentLocked(connection))
                    {
                        if (_disposed != 0)
                            throw new ObjectDisposedException(nameof(NetworkSession));
                        throw new OperationCanceledException("The network connection attempt was cancelled.");
                    }
                    connectedVersion = SetStateLocked(NetworkConnectionState.Connected);

                    // 立刻重置收包时钟：否则 ReceiveTimeout 会从「会话创建时间」开始算，
                    // 连接刚建立就可能被判为长期无收包而误断线。
                    ResetReceiveClockLocked();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 调用方主动取消：属于预期路径，不发 NetworkError，避免上层把用户取消当成故障弹窗。
                FailExplicitConnection(connection, null, publishError: false);
                throw;
            }
            catch (Exception exception)
            {
                FailExplicitConnection(connection, exception, publishError: true);
                throw;
            }

            PublishState(NetworkConnectionState.Connected, connectedVersion);

            // 再做一次当前性检查：从「置 Connected」到「启动接收循环」之间，
            // 理论上可能插入一次 Disconnect，此时不应再启动循环。
            if (IsCurrent(connection))
                StartConnection(connection);
        }

        /// <summary>处理「显式连接」路径的失败，负责回滚状态与发布错误。</summary>
        /// <param name="connection">本次尝试建立的连接；为 <c>null</c> 表示失败发生在创建 Connection 之前。</param>
        /// <param name="exception">失败原因，可为 <c>null</c>（调用方取消）。</param>
        /// <param name="publishError">是否发布 <see cref="NetworkError"/>。</param>
        /// <remarks>
        /// 与 <see cref="HandleConnectionFailure"/> 的区别：这里不允许重连，直接回到 Disconnected。
        /// 两条路径分开实现而不是复用一个方法，是因为「首次连接失败」与「已连接后断开」
        /// 在业务语义上完全不同（前者重试通常无意义，后者才需要退避重连）。
        /// </remarks>
        private void FailExplicitConnection(Connection? connection, Exception? exception, bool publishError)
        {
            var changed = false;
            long stateVersion = 0;
            lock (_gate)
            {
                if (connection != null)
                {
                    // 只有当前连接才需要回滚。若已被别的路径换掉，说明有人接手了，这里什么都不做。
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
                    // 没有连接对象，说明失败发生在建连之前；只要仍在 Connecting 且没人接管，就回落到 Disconnected。
                    _stopRequested = true;
                    stateVersion = SetStateLocked(NetworkConnectionState.Disconnected);
                    changed = true;
                }
            }

            if (!changed)
                return;

            // 先释放连接再发事件：让订阅方在收到「断开」事件时，底层资源确实已经关闭。
            connection?.Dispose();

            // 已释放的会话不再发布任何事件：此时订阅方可能自己也正在销毁，收到事件反而会出错。
            if (_disposed != 0)
                return;
            if (publishError && exception != null)
                _events.Publish(new NetworkError("Connection failed.", exception));
            PublishState(NetworkConnectionState.Disconnected, stateVersion);
        }

        /// <summary>为一条已连通的连接启动接收循环与维护循环。</summary>
        /// <param name="connection">已进入 Connected 状态的连接。</param>
        /// <remarks>
        /// 两次加锁而不是一次：接收循环必须**在锁外**启动，否则循环体第一帧就可能去抢 <c>_gate</c>，
        /// 而启动方还持有它，形成「持锁等待他人完成、他人等待锁」的死锁。
        /// 因此流程是「锁内确认 → 锁外启动 → 锁内登记任务句柄」。
        /// </remarks>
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

                // 维护循环也必须确认连接仍是当前连接才启动，避免为一条已废弃的连接起心跳。
                if (IsCurrentLocked(connection))
                    connection.MaintenanceTask = MaintenanceLoopAsync(connection, connection.Token);
            }
        }

        /// <summary>接收循环：不断取帧、解码、校验，然后作为事件抛给上层。</summary>
        /// <param name="connection">所属连接。</param>
        /// <param name="cancellationToken">该连接的取消令牌。</param>
        /// <remarks>
        /// 这是一个长驻的后台协程，运行在线程池线程上。
        /// 它不直接操作任何 Unity 对象，只发布事件，由订阅方自行切主线程。
        /// 任何一帧解码失败都会终止整条连接——这是刻意的：帧边界一旦错乱，
        /// 后续所有字节都无法再被正确解析，继续读只会把垃圾数据喂给业务。
        /// </remarks>
        private async Task ReceiveLoopAsync(Connection connection, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var frame = await connection.Transport.ReceiveAsync(cancellationToken).ConfigureAwait(false);

                    // 每帧都检查当前性：重连后旧循环可能还会吐出一帧缓冲数据，
                    // 若不检查就会把上一条连接的消息混进新连接的事件流。
                    if (!IsCurrent(connection))
                        return;

                    using var marker = PerformanceMarkers.NetworkReceive.Auto();
                    NetworkProtocolMessage message;
                    try
                    {
                        // 先按 Codec 上限拦一次，再解码。
                        // 解码器内部也有长度校验，但这里的检查发生在解析之前，
                        // 能在恶意长度字段误导解析之前就短路。
                        if (frame.Length > _codec.MaxFrameSize)
                            throw new InvalidDataException($"A network frame cannot exceed {_codec.MaxFrameSize} bytes.");
                        message = _codec.Decode(frame);

                        // 版本不一致视为协议不兼容，直接断线。
                        // 不能静默丢弃：丢弃会让业务表现为「服务端不回包」，
                        // 而真实原因是版本没对上，排查方向会完全跑偏。
                        // 允许 ProtocolVersion 为 0 是因为某些自定义 Codec 不填该字段。
                        if (message.ProtocolVersion > 0 && message.ProtocolVersion != _options.ProtocolVersion)
                            throw new InvalidDataException(
                                $"Protocol version {message.ProtocolVersion} is not supported; expected {_options.ProtocolVersion}.");
                    }
                    catch (Exception exception)
                    {
                        // 解码失败等同于连接不可用：交给统一失败处理，可能触发重连。
                        HandleConnectionFailure(connection, exception);
                        return;
                    }

                    // 在「成功解出一帧」之后才刷新收包时钟。
                    // 放在这里而不是 ReceiveAsync 返回之后，是为了让「收到坏数据」不算作存活证明。
                    Volatile.Write(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);

                    // 心跳只用于刷新存活时间，不投递给业务：业务层不应关心保活细节。
                    if (message.Kind == NetworkMessageKind.Heartbeat)
                        continue;
                    _events.Publish(new NetworkMessageReceived(message));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                // 这里的异常来自 Transport 层（对端关闭、Socket 错误）。
                // 优先取 Transport 记录的 LastError：它保留了最原始的 SocketException，
                // 比这里看到的包装异常更有诊断价值。
                if (!cancellationToken.IsCancellationRequested)
                    HandleConnectionFailure(connection, connection.Transport.LastError ?? exception);
            }
        }

        /// <summary>维护循环：周期性地判定收包超时、发送心跳。</summary>
        /// <param name="connection">所属连接。</param>
        /// <param name="cancellationToken">该连接的取消令牌。</param>
        /// <remarks>
        /// 心跳与超时检查放在同一个循环里，是因为两者共享同一个「下次该醒来的时间」计算。
        /// 拆成两个循环会各自算一遍时间，既不精确也浪费一个常驻任务。
        /// 每次循环结束都用 <see cref="GetNextMaintenanceDelay"/> 计算精确的休眠时长，
        /// 而不是固定 1 秒轮询——后者在心跳间隔为 10 秒时会有最多 1 秒的抖动，
        /// 且空转次数是前者的十倍。
        /// </remarks>
        private async Task MaintenanceLoopAsync(Connection connection, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var nowTicks = DateTime.UtcNow.Ticks;
                    var receiveTimeoutRemaining = GetReceiveTimeoutRemaining(nowTicks);

                    // 超时判定在最前面：即使这一轮本来该发心跳，只要已经超时就直接断线，
                    // 避免「向一个已经死掉的连接发心跳，失败后再断线」的多余往返。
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

                        // 心跳发送也必须受超时预算约束：
                        // 若链路已经半死，SendAsync 可能长时间不返回，维护循环就被卡住了，
                        // 后面的超时判定再也跑不到。用一个比剩余预算更短的令牌限制它，
                        // 保证「发心跳」这个动作本身不会拖死整个循环。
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
                            // 心跳超时不一定是连接坏了，也可能是恰好在这期间收到了数据。
                            // 因此这里复查一次收包时钟，只有确认「确实一直没收到帧」才判定断线。
                            var remaining = GetReceiveTimeoutRemaining(DateTime.UtcNow.Ticks);
                            if (remaining != Timeout.InfiniteTimeSpan && remaining <= TimeSpan.Zero)
                            {
                                var exception = new TimeoutException("No network frame was received before the receive timeout.");
                                HandleConnectionFailure(connection, exception);
                                return;
                            }
                        }

                        // 刚发过心跳，立刻进入下一轮重新评估（可能该处理超时了），不再睡眠。
                        continue;
                    }

                    await Task.Delay(GetNextMaintenanceDelay(nowTicks), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                // 维护循环本身异常同样意味着连接不可信（例如编码心跳失败），统一走断线处理。
                HandleConnectionFailure(connection, connection.Transport.LastError ?? exception);
            }
        }

        /// <summary>计算距离收包超时还剩多久。</summary>
        /// <param name="nowTicks">当前 UTC Ticks。</param>
        /// <returns>剩余时长；未启用收包超时则返回 <see cref="Timeout.InfiniteTimeSpan"/>。可能为负（表示已超时）。</returns>
        private TimeSpan GetReceiveTimeoutRemaining(long nowTicks)
        {
            if (_options.ReceiveTimeout == Timeout.InfiniteTimeSpan)
                return Timeout.InfiniteTimeSpan;
            return _options.ReceiveTimeout - TimeSpan.FromTicks(nowTicks - Volatile.Read(ref _lastReceivedTicks));
        }

        /// <summary>计算维护循环下次该睡多久。</summary>
        /// <param name="nowTicks">当前 UTC Ticks。</param>
        /// <returns>休眠时长，保证为正数。</returns>
        /// <remarks>
        /// 取「收包超时剩余」与「心跳剩余」的较小值，再与 <see cref="MaximumMaintenanceDelay"/> 取小，
        /// 保证两个时机都不会被错过。返回 1 毫秒而不是 0，是因为 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>
        /// 传入 0 或负值会立即完成，等于纯空转，在极端情况下会把一个 CPU 核打满。
        /// </remarks>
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

        /// <summary>统一的「连接失效」入口：清理连接、发布错误、并按配置启动重连。</summary>
        /// <param name="connection">失效的连接。</param>
        /// <param name="exception">失效原因。</param>
        /// <remarks>
        /// <para>
        /// 这是接收循环、维护循环、发送路径三处共用的汇聚点，
        /// 因此必须做到幂等：并发的多个失败回调里只有第一个能把 <c>_connection</c> 摘掉，
        /// 其余的会因为 <see cref="IsCurrentLocked"/> 返回 <c>false</c> 而直接退出。
        /// </para>
        /// <para>
        /// 调用方可能是线程池线程，此处不做任何阻塞等待，重连通过独立任务驱动。
        /// </para>
        /// </remarks>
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
                    // 重连期间对外表现为 Connecting：业务据此显示「重连中」而不是「已断开」。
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

            // 优先用 Transport 记录的底层错误，它能给出 SocketException 这类可操作的信息。
            var failure = connection.Transport.LastError ?? exception;
            connection.Dispose();
            _events.Publish(new NetworkError("Connection lost.", failure));

            if (reconnect == null)
            {
                PublishState(NetworkConnectionState.Disconnected, stateVersion);
                return;
            }

            PublishState(NetworkConnectionState.Connecting, stateVersion);

            // 在锁内启动重连任务，是为了让「校验仍然需要重连」与「登记重连任务」成为原子动作，
            // 否则 Disconnect 可能刚好插在两者之间，导致重连任务在已停止的会话上继续跑。
            lock (_gate)
            {
                if (_disposed == 0 && !_stopRequested && ReferenceEquals(_reconnect, reconnect))
                    reconnect.Task = Task.Run(() => ReconnectLoopAsync(reconnect, reconnect.Token));
                else
                    TryDispose(reconnect.Cts);
            }
        }

        /// <summary>重连循环：按指数退避重试，直到成功、次数耗尽或被取消。</summary>
        /// <param name="operation">本次重连操作，用于判断自己是否已被取代。</param>
        /// <param name="cancellationToken">重连操作的取消令牌。</param>
        /// <remarks>
        /// 每次尝试都**新建** Transport：断开的 Socket 不可重用，
        /// 复用同一个实例是重连实现里最常见的错误。
        /// </remarks>
        private async Task ReconnectLoopAsync(ReconnectOperation operation, CancellationToken cancellationToken)
        {
            for (var attempt = 1; attempt <= _options.MaxReconnectAttempts; attempt++)
            {
                try
                {
                    // 先退避再尝试：既是给服务端恢复的时间，也避免断线瞬间的密集重试把服务端打垮。
                    await Task.Delay(GetReconnectDelay(attempt), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 被取消（用户断开或会话释放），静默退出，不算一次失败。
                    return;
                }

                // 退避期间可能已被新的重连操作取代，或被用户断开。
                if (!IsCurrentReconnect(operation))
                    return;

                INetworkTransport transport;
                try
                {
                    transport = CreateTransport(_endpoint!);
                }
                catch (Exception exception)
                {
                    // 建 Transport 失败也算一次尝试失败，继续下一次退避。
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
                    // 与首次连接同样的处理：Connection 没建成就得手动释放 Transport。
                    TryDisposeTransport(transport);
                    if (!PublishReconnectFailure(operation, attempt, exception))
                        return;
                    continue;
                }

                lock (_gate)
                {
                    if (!IsCurrentReconnect(operation))
                    {
                        // 已被取代：丢弃这条刚建好的连接，不能登记进去。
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
                        // 双重校验：连接期间可能被 Disconnect（_reconnect 被摘掉）
                        // 或者 _connection 被别的路径换掉。任一情况都不应宣布重连成功。
                        if (!IsCurrentReconnect(operation) || !IsCurrentLocked(connection))
                        {
                            connection.Dispose();
                            return;
                        }
                        _reconnect = null;
                        connectedVersion = SetStateLocked(NetworkConnectionState.Connected);
                        ResetReceiveClockLocked();
                    }

                    // 重连成功，释放重连专用的取消源。
                    // 注意这里不能用 _disposeCts，那个必须活到 Dispose 为止。
                    TryDispose(operation.Cts);
                    PublishState(NetworkConnectionState.Connected, connectedVersion);
                    if (IsCurrent(connection))
                        StartConnection(connection);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 重连过程被取消：清理半成品连接后退出，不发布错误。
                    RemoveFailedConnection(connection);
                    connection.Dispose();
                    return;
                }
                catch (Exception exception)
                {
                    // 单次尝试失败：清理连接，视是否还有剩余次数决定继续或终止。
                    var failure = transport.LastError ?? exception;
                    RemoveFailedConnection(connection);
                    connection.Dispose();
                    if (!PublishReconnectFailure(operation, attempt, failure))
                        return;
                }
            }
        }

        /// <summary>发布「单次重连失败」，并决定是否还有下一次。</summary>
        /// <param name="operation">本次重连操作。</param>
        /// <param name="attempt">当前是第几次尝试（从 1 开始）。</param>
        /// <param name="exception">失败原因。</param>
        /// <returns>返回 <c>true</c> 表示应继续下一次尝试；<c>false</c> 表示停止重连。</returns>
        /// <remarks>
        /// 每次失败都发一次错误事件而不是只在最终失败时发一次：
        /// 弱网环境下「重连 5 次才成功」是常态，业务需要看到中间过程才能给出「正在重连（2/5）」这样的反馈。
        /// </remarks>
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
                // 次数耗尽前再确认一次自己仍是当前重连操作，避免重复收尾。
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

        /// <summary>把一条失败的连接从当前连接位上摘掉（仅当它确实是当前连接）。</summary>
        /// <param name="connection">失败的连接。</param>
        private void RemoveFailedConnection(Connection connection)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_connection, connection))
                    _connection = null;
            }
        }

        /// <summary>计算第 <paramref name="attempt"/> 次重连前的退避时长（指数退避，带上限）。</summary>
        /// <param name="attempt">尝试次数，从 1 开始。</param>
        /// <returns>退避时长。</returns>
        /// <remarks>
        /// attempt = 1 时直接返回 <see cref="NetworkSessionOptions.ReconnectDelay"/>（不翻倍），
        /// 之后每次 ×2，直到 <see cref="MaximumReconnectDelay"/> 封顶。
        /// 例如基准 1 秒、上限 30 秒时，序列为 1、2、4、8、16、30、30……
        /// 取指数而非固定间隔，是为了在服务端重启（几秒即可恢复）与长时间断网（避免持续轰炸）之间取得平衡。
        /// </remarks>
        private TimeSpan GetReconnectDelay(int attempt)
        {
            var maximumMilliseconds = MaximumReconnectDelay.TotalMilliseconds;
            var milliseconds = Math.Min(_options.ReconnectDelay.TotalMilliseconds, maximumMilliseconds);

            // 从 1 开始循环，因此 attempt = 1 时循环体不执行，正好让第一次尝试用基准延迟。
            for (var index = 1; index < attempt && milliseconds < maximumMilliseconds; index++)
                milliseconds = Math.Min(milliseconds * 2, maximumMilliseconds);
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        /// <summary>创建传输实例。</summary>
        /// <param name="endpoint">目标地址，用于按 scheme 选择协议。</param>
        /// <returns>新的传输实例。</returns>
        /// <remarks>
        /// 如果工厂实现了 <see cref="IEndpointNetworkTransportFactory"/> 就走「按地址选协议」的路径，
        /// 否则回落到无参创建。这样自定义工厂不必被迫实现地址感知。
        /// </remarks>
        private INetworkTransport CreateTransport(Uri endpoint)
            => _factory is IEndpointNetworkTransportFactory endpointFactory
                ? endpointFactory.Create(endpoint)
                : _factory.Create();

        /// <summary>返回处于 Connected 状态的当前连接，否则抛异常。</summary>
        /// <returns>当前连接。</returns>
        /// <exception cref="ObjectDisposedException">会话已释放时抛出。</exception>
        /// <exception cref="InvalidOperationException">未连接时抛出。</exception>
        /// <remarks>
        /// 这里同步抛异常而不是返回 <c>null</c>，是为了让「未连接就发包」在调用点立刻失败。
        /// 若返回 null 交由调用方判断，很容易被漏判，最终表现为难以复现的空引用或静默丢包。
        /// </remarks>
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

        /// <summary>把帧写到指定连接上，并把「连接令牌」加入取消链。</summary>
        /// <param name="connection">目标连接。</param>
        /// <param name="frame">已编码的完整帧。</param>
        /// <param name="cancellationToken">调用方的取消令牌。</param>
        private async Task SendOnConnectionAsync(Connection connection, byte[] frame, CancellationToken cancellationToken)
        {
            // 链接令牌的意义：连接被 Dispose 时，正在进行的发送应立即失败，
            // 而不是等到网络层自己超时。否则断线瞬间的发送会挂很久。
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Token);
            await SendCoreAsync(connection, frame, linkedCancellation.Token, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>发送的实际执行体，负责把发送异常转成连接失效。</summary>
        /// <param name="connection">目标连接。</param>
        /// <param name="frame">完整帧。</param>
        /// <param name="linkedToken">已链接调用方令牌与连接令牌的组合令牌。</param>
        /// <param name="cancellationToken">调用方原始令牌，用于区分「是谁取消的」。</param>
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
                // 因连接被关闭或会话释放而取消，属于预期路径：连接已经不由我们管了，原样抛出即可。
                throw;
            }
            catch (Exception exception)
            {
                // 写失败意味着这条连接已经不可用（流状态不可信），因此除了把异常抛给调用方，
                // 还要主动触发一次断线处理，让状态机与重连流程及时跟进。
                // 但如果是调用方自己取消的，则不能判定连接坏了——用户主动取消不代表链路有问题。
                if (!connection.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    HandleConnectionFailure(connection, connection.Transport.LastError ?? exception);
                throw;
            }
        }

        /// <summary>判断某条连接是否仍是当前活跃连接。</summary>
        /// <param name="connection">待判断的连接。</param>
        /// <returns>是当前连接返回 <c>true</c>。</returns>
        private bool IsCurrent(Connection connection)
        {
            lock (_gate)
                return IsCurrentLocked(connection);
        }

        /// <summary>在持锁状态下判断连接是否为当前连接。</summary>
        /// <param name="connection">待判断的连接。</param>
        /// <returns>会话未释放、未要求停止、且引用相同则返回 <c>true</c>。</returns>
        /// <remarks>
        /// 三个条件缺一不可：引用相同只能说明「它是被登记的那一个」，
        /// 但一条已停止的连接可能还没被摘掉，因此必须叠加 <c>_stopRequested</c>。
        /// </remarks>
        private bool IsCurrentLocked(Connection connection)
            => _disposed == 0 && !_stopRequested && ReferenceEquals(_connection, connection);

        /// <summary>判断某次重连操作是否仍在进行。</summary>
        /// <param name="operation">待判断的重连操作。</param>
        /// <returns>仍是当前重连操作返回 <c>true</c>。</returns>
        private bool IsCurrentReconnect(ReconnectOperation operation)
        {
            lock (_gate)
                return _disposed == 0 && !_stopRequested && ReferenceEquals(_reconnect, operation);
        }

        /// <summary>在持锁状态下把收包与心跳时钟都归零到「现在」。</summary>
        /// <remarks>
        /// 两个时钟必须一起重置：新连接上「从未收到数据」和「从未发过心跳」都成立，
        /// 若只重置一个，维护循环会立刻因为另一个是旧时间戳而误判。
        /// </remarks>
        private void ResetReceiveClockLocked()
        {
            var now = DateTime.UtcNow.Ticks;
            Volatile.Write(ref _lastReceivedTicks, now);
            Volatile.Write(ref _lastHeartbeatTicks, now);
        }

        /// <summary>在持锁状态下切换状态并递增版本号。</summary>
        /// <param name="state">新状态。</param>
        /// <returns>本次变更对应的版本号，调用方需要在发布事件时带上它。</returns>
        /// <remarks>
        /// 为什么需要版本号：状态在锁内变更、事件在锁外发布。
        /// 如果在这两步之间状态又变了一次，那么先算出的那个旧事件就不该再发出去了，
        /// 否则订阅方会先收到新状态、再收到旧状态，状态机直接错乱。
        /// 递增单调的版本号让 <see cref="PublishState"/> 能识别并丢弃这类陈旧事件。
        /// </remarks>
        private long SetStateLocked(NetworkConnectionState state)
        {
            Volatile.Write(ref _state, (int)state);
            return Interlocked.Increment(ref _stateVersion);
        }

        /// <summary>发布状态事件，并确保事件顺序与状态变更顺序一致。</summary>
        /// <param name="state">要发布的状态。</param>
        /// <param name="version">该状态对应的版本号。</param>
        /// <remarks>
        /// 用 <c>_eventGate</c> 把「校验 + 发布」变成临界区，避免两个线程都通过校验后按相反顺序发布。
        /// 校验条件是两个：版本号仍是最新、状态值仍是期望值——
        /// 版本号防「被新版本挤掉」，状态值防「版本号相同但状态已回退」的极端情况。
        /// </remarks>
        private void PublishState(NetworkConnectionState state, long version)
        {
            lock (_eventGate)
            {
                lock (_gate)
                {
                    if (_stateVersion != version || State != state)
                        return;
                }

                // 注意：发布在 _gate 之外（已退出内层 lock），因此事件处理器里可以安全地回调本对象。
                _events.Publish(new NetworkStateChanged(state));
            }
        }

        /// <summary>已释放时抛异常。</summary>
        /// <exception cref="ObjectDisposedException">会话已释放时抛出。</exception>
        private void ThrowIfDisposed()
        {
            if (_disposed != 0)
                throw new ObjectDisposedException(nameof(NetworkSession));
        }

        /// <summary>安全取消取消源：已被释放时忽略。</summary>
        /// <param name="source">目标取消源。</param>
        /// <remarks>
        /// 取消与释放之间存在天然的竞态：另一个线程可能刚 Dispose 了同一个 CTS。
        /// 这里吞掉 <see cref="ObjectDisposedException"/> 而不是加锁同步，
        /// 因为这类竞态不影响正确性——目标状态（已取消/已释放）本来就达到了。
        /// </remarks>
        private static void TryCancel(CancellationTokenSource source)
        {
            try { source.Cancel(); } catch (ObjectDisposedException) { }
        }

        /// <summary>安全释放取消源：重复释放时忽略。</summary>
        /// <param name="source">目标取消源。</param>
        private static void TryDispose(CancellationTokenSource source)
        {
            try { source.Dispose(); } catch (ObjectDisposedException) { }
        }

        /// <summary>安全释放传输实例。</summary>
        /// <param name="transport">目标传输。</param>
        /// <remarks>
        /// 这里捕获全部异常而不是仅 <see cref="ObjectDisposedException"/>：
        /// Dispose 路径上任何异常都不应该中断清理流程，
        /// 否则会留下「连接对象已丢弃但底层 Socket 未关闭」的句柄泄漏。
        /// </remarks>
        private static void TryDisposeTransport(INetworkTransport transport)
        {
            try { transport.Dispose(); } catch (Exception) { }
        }

        /// <summary>单次连接的持有者：把传输、取消源与收发任务绑成一个整体。</summary>
        /// <remarks>
        /// 之所以要包一层而不是直接在 Session 上散落几个字段：
        /// 每条连接的资源需要能作为一个整体被原子地丢弃，
        /// 而 Session 上同时最多只有一个连接，用对象封装比用多个字段加空值检查更不容易出错。
        /// </remarks>
        private sealed class Connection : IDisposable
        {
            /// <summary>接收循环任务的「占位插槽」。</summary>
            /// <remarks>
            /// 接收循环只能在连接建立完成后才能启动，但外部可能在此之前就来读 <see cref="ReceiveTask"/>。
            /// 用 <see cref="TaskCompletionSource{TResult}"/> 提前把句柄暴露出去，
            /// 等真正启动后再把内层任务塞进去，外部就能正常 await 而不会拿到 null。
            /// </remarks>
            private readonly TaskCompletionSource<Task> _receiveTaskSource =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>是否已释放，保证 Dispose 幂等。</summary>
            private int _disposed;

            /// <summary>底层传输。</summary>
            public INetworkTransport Transport { get; }

            /// <summary>本连接专属的取消源。</summary>
            public CancellationTokenSource Cts { get; }

            /// <summary>本连接专属的取消令牌。所有收发与循环都用它，而不是会话级令牌。</summary>
            public CancellationToken Token { get; }

            /// <summary>接收循环任务。永远非 null（未启动时为未完成的占位任务）。</summary>
            public Task ReceiveTask { get; }

            /// <summary>维护循环任务。可能为 <c>null</c>（连接在启动循环前就被丢弃）。</summary>
            public Task? MaintenanceTask { get; set; }

            /// <summary>创建一个连接持有者。</summary>
            /// <param name="transport">底层传输。</param>
            /// <param name="cts">本连接的取消源，调用方负责链接会话级令牌。</param>
            public Connection(INetworkTransport transport, CancellationTokenSource cts)
            {
                Transport = transport;
                Cts = cts;
                Token = cts.Token;

                // Unwrap() 让外部 await 的是「内层接收循环」，而不是「返回接收循环的任务」。
                // 少了 Unwrap，await 会立刻完成（拿到的是一个 Task 对象），断线等待就完全失效了。
                ReceiveTask = _receiveTaskSource.Task.Unwrap();
            }

            /// <summary>填入真正的接收循环任务。</summary>
            /// <param name="task">接收循环任务。</param>
            public void SetReceiveTask(Task task)
                => _receiveTaskSource.TrySetResult(task);

            /// <summary>释放本连接：取消 → 释放传输 → 释放取消源 → 兜底完成占位任务。</summary>
            /// <remarks>
            /// 顺序很重要：必须先 Cancel 再 Dispose 传输，
            /// 这样仍在 await 的收发操作会先收到「已取消」，而不是「对象已释放」这种更难处理的异常。
            /// </remarks>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                TryCancel(Cts);
                TryDisposeTransport(Transport);
                TryDispose(Cts);

                // 兜底：若接收循环从未启动（连接在 StartConnection 之前就被丢弃），
                // 占位任务将永远不完成，外部的 await 会永久挂起。这里显式给一个已完成的任务。
                _receiveTaskSource.TrySetResult(Task.CompletedTask);
            }
        }

        /// <summary>一次重连过程的句柄。</summary>
        /// <remarks>
        /// 用对象身份而不是布尔标志来标识「当前这次重连」：
        /// 连续两次断线会产生两个操作对象，前者在退避醒来后通过引用比较就能发现自己已被取代，
        /// 从而安静退出，不需要额外的「第几代」计数器。
        /// </remarks>
        private sealed class ReconnectOperation
        {
            /// <summary>本次重连的取消源。被取代或完成后释放。</summary>
            public CancellationTokenSource Cts { get; } = new();

            /// <summary>本次重连的取消令牌。</summary>
            public CancellationToken Token { get; }

            /// <summary>重连任务句柄。由 <see cref="HandleConnectionFailure"/> 在锁内赋值，便于外部观测。</summary>
            public Task Task { get; set; } = Task.CompletedTask;

            /// <summary>创建重连操作并缓存令牌。</summary>
            public ReconnectOperation() => Token = Cts.Token;
        }
    }
}
