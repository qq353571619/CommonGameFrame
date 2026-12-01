#nullable enable

using System;
using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

// WebSocket 在 Unity WebGL 上由浏览器提供，托管端没有可用的 ClientWebSocket 实现，
// 因此这里做条件编译：非 WebGL 走真实实现，WebGL 走一个「调用即抛」的替身。
// 之所以不干脆删掉类型，是因为上层代码会无条件引用 WebSocketTransport（例如工厂里），
// 少了这个类型 WebGL 打包会直接编译失败。
#if !UNITY_WEBGL
namespace Frame.Net
{
    /// <summary>
    /// 基于 WebSocket 的传输实现。消息边界由 WebSocket 协议保证，因此没有长度前缀。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 与 TCP 的差别：WebSocket 是「消息」语义而非「字节流」语义，
    /// 一个 WebSocket 消息正好对应一个帧，框架不需要自己做粘包/拆包。
    /// 但协议头里的 <see cref="NetworkProtocol"/> 帧仍然保留——
    /// 这样同一条业务消息在 TCP 与 WebSocket 之间可以无缝切换。
    /// </para>
    /// <para>
    /// 两套保活机制并存，不要混淆：
    /// </para>
    /// <list type="bullet">
    /// <item><description><c>KeepAliveInterval</c>：WebSocket 协议级的 ping/pong，由 <see cref="ClientWebSocket"/> 自己发，只保证连接没被中间设备回收。</description></item>
    /// <item><description>协议层心跳：由 <see cref="NetworkSession"/> 的维护循环发，用于业务层的「对端是否还活着」判定。</description></item>
    /// </list>
    /// <para>
    /// 支持分片：一条逻辑消息可能被拆成多个 WebSocket 帧，本类会累积到 <c>EndOfMessage</c> 为止。
    /// </para>
    /// </remarks>
    public sealed class WebSocketTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        /// <summary>单帧上限默认值，与协议层一致。</summary>
        public const int DefaultMaxFrameSize = NetworkProtocol.MaxFrameSize;

        /// <summary>接收队列默认允许排队的帧数。</summary>
        public const int DefaultMaxReceiveMessages = 256;

        /// <summary>接收队列默认允许排队的字节数，16 MB。</summary>
        public const long DefaultMaxReceiveBytes = 16L * 1024 * 1024;

        /// <summary>保护连接字段与状态位的同步锁。</summary>
        private readonly object _gate = new();

        /// <summary>接收队列。读取循环写入，上层取出。</summary>
        private readonly PayloadQueue _incoming;

        /// <summary>发送串行化信号量。ClientWebSocket 不允许两个发送操作同时进行（会抛 InvalidOperationException）。</summary>
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        /// <summary>单帧上限，构造时固定。</summary>
        private readonly int _maxFrameSize;

        /// <summary>WebSocket 协议级 ping 间隔。<c>default</c> 表示沿用 <see cref="ClientWebSocket"/> 的默认值。</summary>
        private readonly TimeSpan _keepAliveInterval;

        /// <summary>可选的子协议名。服务端通常会据此选择处理分支。</summary>
        private readonly string? _subProtocol;

        /// <summary>当前 WebSocket 客户端。为 <c>null</c> 表示未连接。</summary>
        private ClientWebSocket? _socket;

        /// <summary>当前连接的取消源，同时充当连接代际标识。</summary>
        private CancellationTokenSource? _connectionCts;

        /// <summary>连接状态。</summary>
        private int _state = (int)NetworkConnectionState.Disconnected;

        /// <summary>是否已释放。</summary>
        private int _disposed;

        /// <summary>创建 WebSocket 传输实例。</summary>
        /// <param name="maxReceiveMessages">接收队列帧数上限。</param>
        /// <param name="maxReceiveBytes">接收队列字节上限。</param>
        /// <param name="maxFrameSize">单帧上限。</param>
        /// <param name="keepAliveInterval">协议级 ping 间隔；<c>default</c> 表示用库默认值，<c>InfiniteTimeSpan</c> 表示关闭。</param>
        /// <param name="subProtocol">子协议名。</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxFrameSize"/> 不为正数，或 <paramref name="keepAliveInterval"/> 为负值（且不是无限）时抛出。</exception>
        public WebSocketTransport(
            int maxReceiveMessages = DefaultMaxReceiveMessages,
            long maxReceiveBytes = DefaultMaxReceiveBytes,
            int maxFrameSize = DefaultMaxFrameSize,
            TimeSpan keepAliveInterval = default,
            string? subProtocol = null)
        {
            if (maxFrameSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxFrameSize));

            // 允许 default(=0) 与 InfiniteTimeSpan(-1ms)，其余负值属于配置错误：
            // 负间隔会让内部定时器行为未定义。
            if (keepAliveInterval < TimeSpan.Zero && keepAliveInterval != Timeout.InfiniteTimeSpan)
                throw new ArgumentOutOfRangeException(nameof(keepAliveInterval));
            _incoming = new PayloadQueue(maxReceiveMessages, maxReceiveBytes);
            _maxFrameSize = maxFrameSize;
            _keepAliveInterval = keepAliveInterval;
            _subProtocol = subProtocol;
            MaxReceiveMessages = maxReceiveMessages;
            MaxReceiveBytes = maxReceiveBytes;
        }

        /// <summary>当前连接状态。</summary>
        public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);

        /// <summary>最近一次导致断开的原因。</summary>
        public Exception? LastError => _incoming.LastError;

        /// <summary>接收队列中的帧数量。</summary>
        public int ReceiveQueueCount => _incoming.Count;

        /// <summary>接收队列中的字节数。</summary>
        public long ReceiveQueueBytes => _incoming.Bytes;

        /// <summary>接收队列帧数上限。</summary>
        public int MaxReceiveMessages { get; }

        /// <summary>接收队列字节上限。</summary>
        public long MaxReceiveBytes { get; }

        /// <summary>单帧上限。</summary>
        public int MaxFrameSize => _maxFrameSize;

        /// <summary>建立 WebSocket 连接。</summary>
        /// <param name="endpoint">目标地址，scheme 必须为 <c>ws</c> 或 <c>wss</c>。</param>
        /// <param name="cancellationToken">连接取消令牌。</param>
        /// <returns>连接建立完成的任务。</returns>
        /// <exception cref="ArgumentException">地址非法或 scheme 不匹配时抛出。</exception>
        /// <exception cref="InvalidOperationException">已在连接或已连接时抛出。</exception>
        /// <exception cref="ObjectDisposedException">实例已释放时抛出。</exception>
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

                    // 重置队列（代际自增），让上一条连接遗留的等待者立刻失败退出。
                    _incoming.Reset();
                    socket = new ClientWebSocket();

                    // 刻意用 `!= default` 判断而不是 `!= TimeSpan.Zero`：
                    // 调用方传 default 表示「不表态」，此时应保留库的默认保活行为；
                    // 只有显式给出非零值时我们才覆盖。
                    if (_keepAliveInterval != default)
                        socket.Options.KeepAliveInterval = _keepAliveInterval;

                    // 空字符串或纯空白视为「不指定子协议」，避免把空串当成合法协议名发给服务端。
                    if (!string.IsNullOrWhiteSpace(_subProtocol))
                        socket.Options.AddSubProtocol(_subProtocol);
                    connectionCts = new CancellationTokenSource();
                    _socket = socket;
                    _connectionCts = connectionCts;
                }

                // ClientWebSocket.ConnectAsync 原生支持取消，直接传调用方令牌即可，
                // 不需要像 TCP/UDP 那样额外包一层 AsyncUtility。
                await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                CancellationToken connectionToken;
                lock (_gate)
                {
                    // 握手期间可能已被断开或替换，这条连接已无人认领。
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || connectionCts.IsCancellationRequested)
                        throw new OperationCanceledException("The WebSocket connection was cancelled.");
                    connectionToken = connectionCts.Token;
                    Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
                }

                // 启动读取循环。WebSocket 的所有收包都必须由同一条循环串行驱动，
                // 因为 ClientWebSocket 不支持并发 ReceiveAsync。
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

        /// <summary>发送一个二进制消息。</summary>
        /// <param name="payload">完整帧字节。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>写入完成的任务。</returns>
        /// <exception cref="ArgumentOutOfRangeException">超过 <see cref="MaxFrameSize"/> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">未连接时抛出。</exception>
        /// <exception cref="IOException">发送前发现连接已断开，或 WebSocket 不处于 Open 状态时抛出。</exception>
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
                    // 拿到信号量后复查连接与状态。
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || State != NetworkConnectionState.Connected)
                        throw new IOException("WebSocket transport disconnected before the frame could be sent.");
                    socket = _socket ?? throw new IOException("WebSocket transport is disconnected.");

                    // 单独的 State 检查：ClientWebSocket 在 CloseReceived/CloseSent 等状态下
                    // 仍可持有对象，但 SendAsync 会抛 InvalidOperationException。
                    // 提前检查能给出更明确的错误，也能避免把「正在关闭」误判成网络故障。
                    if (socket.State != WebSocketState.Open)
                        throw new IOException($"WebSocket is in state '{socket.State}'.");
                }

                // 从此刻起字节可能已经开始进入发送队列，取消的语义与 TCP 类似。
                sendStarted = true;

                // endOfMessage: true —— 一条业务消息就是一个完整的 WebSocket 消息，不做分片发送。
                // 分片需要自己保证多个 SendAsync 之间不被打断，而 _sendLock 只保护单次调用，
                // 因此在有并发发送者时主动分片反而会互相穿插。
                await socket.SendAsync(payload, WebSocketMessageType.Binary, endOfMessage: true, linkedCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (connectionToken.IsCancellationRequested || _disposed != 0)
            {
                throw;
            }
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                // 已开始发送再被取消：WebSocket 的帧可能只写了一半，连接状态不可信。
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

        /// <summary>从接收队列取一条完整消息。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>一条完整消息的字节数组。</returns>
        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
            => _incoming.ReceiveAsync(cancellationToken);

        /// <summary>读取循环：不断取完整消息并放入接收队列。</summary>
        /// <param name="socket">WebSocket 客户端。</param>
        /// <param name="connectionCts">本连接的取消源。</param>
        /// <param name="cancellationToken">本连接的取消令牌。</param>
        private async Task ReadLoopAsync(
            ClientWebSocket socket,
            CancellationTokenSource connectionCts,
            CancellationToken cancellationToken)
        {
            // 从共享池租借 8 KB 缓冲区：WebSocket 的 ReceiveAsync 需要一个可复用的目标缓冲区，
            // 而 8 KB 足以容纳绝大多数游戏消息（更大的消息会走分片累积路径）。
            var buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    // 代际号在每次取消息前捕获，用于拒绝把旧连接的数据写进新队列。
                    var generation = _incoming.Generation;
                    var payload = await ReadMessageAsync(socket, buffer, cancellationToken).ConfigureAwait(false);

                    // 与 TCP 一致：先等容量再入队，形成背压。
                    // 这里之所以能等待（而不是像 UDP 那样丢弃），是因为 WebSocket 底层就是 TCP，
                    // 阻塞读取会自然把压力通过 TCP 窗口回传给服务端，不会真正丢消息。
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
                // 归还缓冲区：读取循环退出后这个 8 KB 块就没有使用者了，必须还池，否则每次重连都泄漏一块。
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>读取一条完整逻辑消息，自动处理分片重组。</summary>
        /// <param name="socket">WebSocket 客户端。</param>
        /// <param name="buffer">复用的接收缓冲区。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>一条完整消息的字节数组（已从缓冲区复制出来）。</returns>
        /// <exception cref="EndOfStreamException">对端发送 Close 帧时抛出。</exception>
        /// <exception cref="InvalidDataException">收到文本消息，或累计长度超过上限时抛出。</exception>
        private async Task<byte[]> ReadMessageAsync(
            ClientWebSocket socket,
            byte[] buffer,
            CancellationToken cancellationToken)
        {
            // 只在真的出现分片时才分配 MemoryStream。
            // 绝大多数消息一帧就结束，这样可以避免每条消息都创建一个流对象。
            MemoryStream? fragmentedMessage = null;
            try
            {
                var messageLength = 0;
                while (true)
                {
                    var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);

                    // Close 帧是 WebSocket 的正常关闭握手。对上层来说它就是「连接结束」，
                    // 抛 EndOfStreamException 以便统一走 Fail 路径（而不是当成正常完成，
                    // 否则 Session 会把「对端优雅关闭」误判为「本地主动断开」，从而不触发重连）。
                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new EndOfStreamException("The remote endpoint closed the WebSocket connection.");

                    // 只支持二进制。文本消息意味着对端用错了协议（或连到了网页服务），
                    // 静默忽略会让问题表现为「收不到消息」，不如直接报错。
                    if (result.MessageType != WebSocketMessageType.Binary)
                        throw new InvalidDataException("WebSocket text messages are not supported by the binary network transport.");

                    // 分片累积也要受单帧上限约束：
                    // 否则对端可以用无数个小分片堆出一个超大消息，把内存耗光（内存放大攻击）。
                    if (result.Count > MaxFrameSize - messageLength)
                        throw new InvalidDataException($"A WebSocket frame cannot exceed {MaxFrameSize} bytes.");

                    messageLength += result.Count;
                    if (result.EndOfMessage)
                    {
                        if (fragmentedMessage == null)
                        {
                            // 未分片的快路径：直接从池化缓冲区复制出精确长度的数组。
                            // 必须复制——缓冲区下一轮就会被覆盖，而返回的数组要交给上层长期持有。
                            var payload = new byte[result.Count];
                            Buffer.BlockCopy(buffer, 0, payload, 0, result.Count);
                            return payload;
                        }

                        // 最后一片也要写进流，然后一次性取出整条消息。
                        fragmentedMessage.Write(buffer, 0, result.Count);
                        return fragmentedMessage.ToArray();
                    }

                    // 尚未结束：把当前片攒起来，继续读下一片。
                    fragmentedMessage ??= new MemoryStream();
                    fragmentedMessage.Write(buffer, 0, result.Count);
                }
            }
            finally
            {
                // 无论正常返回还是抛异常都要释放：中途抛错时这个流已经不可能再被使用。
                fragmentedMessage?.Dispose();
            }
        }

        /// <summary>校验地址格式。</summary>
        /// <param name="endpoint">待校验地址。</param>
        /// <exception cref="ArgumentException">地址为空，或 scheme 不是 <c>ws</c>/<c>wss</c> 时抛出。</exception>
        private static void ValidateEndpoint(Uri endpoint)
        {
            if (endpoint == null
                || (!string.Equals(endpoint.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(endpoint.Scheme, "wss", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("A ws:// or wss:// endpoint is required.", nameof(endpoint));
        }

        /// <summary>把连接标记为失败：关闭队列、状态回落、释放资源。</summary>
        /// <param name="exception">失败原因。</param>
        /// <param name="expectedConnection">期望的连接标识，用于忽略过期回调。</param>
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

        /// <summary>连接尝试失败后的收尾，不记录错误原因。</summary>
        /// <param name="expectedConnection">期望的连接标识。</param>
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

        /// <summary>在持锁状态下释放连接资源并清空字段。</summary>
        private void CloseConnectionLocked()
        {
            var connectionCts = Interlocked.Exchange(ref _connectionCts, null);
            var socket = Interlocked.Exchange(ref _socket, null);

            try { connectionCts?.Cancel(); } catch (ObjectDisposedException) { }

            // 先 Abort 再 Dispose：Abort 会立即丢弃底层 TCP 连接，
            // 不做完整的 Close 握手。这是刻意的——走到 Fail 说明连接已经不可信，
            // 再等一次优雅关闭握手只会在弱网下多拖几十秒。
            // 正常重连不依赖这条链路的优雅关闭，服务端只需按「对端消失」处理即可。
            try { socket?.Abort(); } catch (ObjectDisposedException) { }
            try { socket?.Dispose(); } catch (ObjectDisposedException) { }
            connectionCts?.Dispose();
        }

        /// <summary>释放传输实例。可重复调用。</summary>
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

        /// <summary>已释放时抛异常。</summary>
        /// <exception cref="ObjectDisposedException">实例已释放时抛出。</exception>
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
    /// <summary>
    /// WebGL 平台上的 WebSocket 传输替身：保持类型与接口存在，但任何操作都直接失败。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么需要它：WebGL 的 WebSocket 由浏览器提供，需要通过 <c>jslib</c> 桥接，
    /// 而托管端的 <c>ClientWebSocket</c> 在该平台上无实现。
    /// 如果直接删掉这个类型，WebGL 打包时所有引用它的代码（工厂、模块）都会编译失败。
    /// </para>
    /// <para>
    /// 之所以不做「静默空实现」而是抛 <see cref="PlatformNotSupportedException"/>：
    /// 空实现会让业务以为连接成功了，然后在「发不出去也收不到」的状态里卡很久。
    /// </para>
    /// </remarks>
    public sealed class WebSocketTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        /// <summary>单帧上限默认值（仅用于让属性有合理取值，实际不会收发）。</summary>
        public const int DefaultMaxFrameSize = NetworkProtocol.MaxFrameSize;

        /// <summary>接收队列默认帧数上限（保留常量以维持 API 一致）。</summary>
        public const int DefaultMaxReceiveMessages = 256;

        /// <summary>接收队列默认字节上限（保留常量以维持 API 一致）。</summary>
        public const long DefaultMaxReceiveBytes = 16L * 1024 * 1024;

        /// <summary>创建替身实例。构造参数仅做基本校验，不建立任何资源。</summary>
        /// <param name="maxReceiveMessages">接收队列帧数上限（仅记录）。</param>
        /// <param name="maxReceiveBytes">接收队列字节上限（仅记录）。</param>
        /// <param name="maxFrameSize">单帧上限。</param>
        /// <param name="keepAliveInterval">保活间隔（本实现不使用）。</param>
        /// <param name="subProtocol">子协议名（本实现不使用）。</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxFrameSize"/> 不为正数时抛出。</exception>
        /// <remarks>
        /// 构造阶段仍保留参数校验，是为了让「配置本身写错了」在 WebGL 上也能被尽早发现，
        /// 而不是等到真正调用连接时才报一个和配置无关的平台错误。
        /// </remarks>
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

        /// <summary>永远是 <see cref="NetworkConnectionState.Disconnected"/>：本平台无法连接。</summary>
        public NetworkConnectionState State => NetworkConnectionState.Disconnected;

        /// <summary>永远为 <c>null</c>：没有连接就不会有连接错误。</summary>
        public Exception? LastError => null;

        /// <summary>永远为 0：不存在接收队列。</summary>
        public int ReceiveQueueCount => 0;

        /// <summary>永远为 0：不存在接收队列。</summary>
        public long ReceiveQueueBytes => 0;

        /// <summary>接收队列帧数上限（配置值，仅用于诊断展示）。</summary>
        public int MaxReceiveMessages { get; }

        /// <summary>接收队列字节上限（配置值，仅用于诊断展示）。</summary>
        public long MaxReceiveBytes { get; }

        /// <summary>单帧上限（配置值，仅用于诊断展示）。</summary>
        public int MaxFrameSize { get; }

        /// <summary>始终返回一个已失败的任务。</summary>
        /// <param name="endpoint">未使用。</param>
        /// <param name="cancellationToken">未使用。</param>
        /// <returns>一个包含 <see cref="PlatformNotSupportedException"/> 的已失败任务。</returns>
        /// <remarks>
        /// 返回已失败的任务而不是直接抛异常，是为了保持与接口一致的异步签名：
        /// 调用方写的是 <c>await ConnectAsync(...)</c>，同步抛与异步失败在使用上感受一致，
        /// 但异步失败不会让「没写 try/catch 的调用方」在奇怪的位置炸掉。
        /// </remarks>
        public Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
            => Task.FromException(new PlatformNotSupportedException("WebSocket sockets are not supported on Unity WebGL."));

        /// <summary>始终返回一个已失败的任务。</summary>
        /// <param name="payload">未使用。</param>
        /// <param name="cancellationToken">未使用。</param>
        /// <returns>一个包含 <see cref="PlatformNotSupportedException"/> 的已失败任务。</returns>
        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
            => Task.FromException(new PlatformNotSupportedException("WebSocket sockets are not supported on Unity WebGL."));

        /// <summary>始终返回一个已失败的任务。</summary>
        /// <param name="cancellationToken">未使用。</param>
        /// <returns>一个包含 <see cref="PlatformNotSupportedException"/> 的已失败任务。</returns>
        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
            => Task.FromException<byte[]>(new PlatformNotSupportedException("WebSocket sockets are not supported on Unity WebGL."));

        /// <summary>空实现：本类型不持有任何资源，无需释放。</summary>
        public void Dispose() { }
    }
}

#endif
