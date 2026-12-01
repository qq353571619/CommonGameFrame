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
    /// <summary>
    /// 基于 TCP 的传输实现。在「无消息边界的字节流」之上重建帧边界，并提供有界接收队列。
    /// </summary>
    /// <remarks>
    /// <para>
    /// TCP 帧格式（与本类强绑定）：<c>[4 字节小端长度][帧体]</c>。
    /// 这 4 字节长度是**传输层拆包**用的，只表示帧体长度；
    /// 帧体本身还是一个完整的 <see cref="NetworkProtocol"/> 帧，里面又有一个 32 字节大端帧头，
    /// 帧头偏移 8 处还有一个 <c>TotalLength</c>。
    /// </para>
    /// <para>
    /// 也就是说同一条链路上存在**两个长度字段，且字节序不同**。
    /// 这是最容易踩的坑：把长度前缀写成大端，对端会把 1 KB 的帧读成 16 MB 然后卡住等数据；
    /// 反过来把帧头的 TotalLength 写成小端，则永远过不了帧头的自校验。
    /// 之所以保留双重长度而不是复用一个，是因为传输层不应该依赖上层协议格式——
    /// 这样换帧格式（甚至发裸载荷）时传输层不用改。
    /// </para>
    /// <para>
    /// 线程模型：读取循环跑在线程池上（<see cref="ConnectAsync"/> 成功后 fire-and-forget 启动）；
    /// 发送可被任意线程并发调用，内部用信号量串行化；
    /// 所有公开状态都通过 <c>_gate</c> 或 <see cref="Volatile"/> 保护。
    /// 本类不接触任何 Unity API。
    /// </para>
    /// </remarks>
    public sealed class TcpTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        /// <summary>单帧上限，与协议层保持一致。</summary>
        public const int MaxFrameSize = NetworkProtocol.MaxFrameSize;

        /// <summary>接收队列默认允许排队的帧数。</summary>
        public const int DefaultMaxReceiveMessages = 256;

        /// <summary>接收队列默认允许排队的字节数，16 MB。</summary>
        /// <remarks>
        /// 256 帧 × 16 MB 的组合意味着：正常情况下先撞到数量上限（小包多），
        /// 大批量下发时先撞到字节上限。两道水位共同防止「消息又大又多」时内存失控。
        /// </remarks>
        public const long DefaultMaxReceiveBytes = 16L * 1024 * 1024;

        /// <summary>保护连接字段与状态位的同步锁。锁内不做 IO、不发布回调。</summary>
        private readonly object _gate = new();

        /// <summary>接收队列。读取循环写入，上层通过 <see cref="ReceiveAsync"/> 取出。</summary>
        private readonly PayloadQueue _incoming;

        /// <summary>发送串行化信号量。<see cref="NetworkStream"/> 不支持并发写，必须保证同一时刻只有一个写入者。</summary>
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        /// <summary>当前 TCP 客户端。为 <c>null</c> 表示未连接。仅在 <c>_gate</c> 内读写。</summary>
        private TcpClient? _client;

        /// <summary>当前网络流。与 <see cref="_client"/> 同生共死。仅在 <c>_gate</c> 内读写。</summary>
        private NetworkStream? _stream;

        /// <summary>
        /// 当前连接的取消源。
        /// 除了控制取消，它还充当「连接代际标识」：所有异步回调都拿自己的引用与它对比，
        /// 不一致就说明这条连接已被替换，必须立刻收手。
        /// </summary>
        private CancellationTokenSource? _connectionCts;

        /// <summary>连接状态。用 Volatile 读写以支持无锁快查。</summary>
        private int _state = (int)NetworkConnectionState.Disconnected;

        /// <summary>是否已释放。</summary>
        private int _disposed;

        /// <summary>创建一个 TCP 传输实例。</summary>
        /// <param name="maxReceiveMessages">接收队列的帧数上限。</param>
        /// <param name="maxReceiveBytes">接收队列的字节数上限。</param>
        /// <exception cref="ArgumentOutOfRangeException">上限不为正数时抛出（由 <see cref="PayloadQueue"/> 校验）。</exception>
        public TcpTransport(int maxReceiveMessages = DefaultMaxReceiveMessages, long maxReceiveBytes = DefaultMaxReceiveBytes)
        {
            _incoming = new PayloadQueue(maxReceiveMessages, maxReceiveBytes);
            MaxReceiveMessages = maxReceiveMessages;
            MaxReceiveBytes = maxReceiveBytes;
        }

        /// <summary>当前连接状态。</summary>
        public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);

        /// <summary>最近一次导致断开的原因；未失败过时为 <c>null</c>。</summary>
        /// <remarks>
        /// 直接从接收队列取，是因为所有失败路径最终都会调用 <see cref="Fail"/>，
        /// 而它一定会把异常交给 <see cref="PayloadQueue.Close"/>。这样错误只有一个权威来源。
        /// </remarks>
        public Exception? LastError => _incoming.LastError;

        /// <summary>接收队列中的帧数量。</summary>
        public int ReceiveQueueCount => _incoming.Count;

        /// <summary>接收队列中的字节数。</summary>
        public long ReceiveQueueBytes => _incoming.Bytes;

        /// <summary>接收队列帧数上限。</summary>
        public int MaxReceiveMessages { get; }

        /// <summary>接收队列字节上限。</summary>
        public long MaxReceiveBytes { get; }

        /// <summary>建立 TCP 连接，成功后自动启动读取循环。</summary>
        /// <param name="endpoint">目标地址，scheme 必须为 <c>tcp</c>。</param>
        /// <param name="cancellationToken">连接取消令牌。</param>
        /// <returns>连接建立完成的任务。</returns>
        /// <exception cref="PlatformNotSupportedException">在 Unity WebGL 上调用时抛出（无 Socket 支持）。</exception>
        /// <exception cref="ArgumentException">地址为空或 scheme 不是 <c>tcp</c> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">已在连接或已连接时抛出。</exception>
        /// <exception cref="ObjectDisposedException">实例已释放时抛出。</exception>
        /// <exception cref="OperationCanceledException">取消令牌被触发时抛出。</exception>
        public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
#if UNITY_WEBGL
            // WebGL 运行在浏览器的 JS 沙箱里，没有原始 Socket。
            // 这里显式抛异常而不是静默失败，是为了让业务在启动期就能发现协议选错了。
            throw new PlatformNotSupportedException("TCP sockets are not supported on Unity WebGL.");
#endif
            if (endpoint == null || !string.Equals(endpoint.Scheme, "tcp", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A tcp://host:port endpoint is required.", nameof(endpoint));
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ThrowIfDisposed();

                // CAS 一步完成「检查 + 置位」：非 Disconnected 时既报错又不会错误地改掉状态。
                // 用 CAS 而不是先读后写，是为了防止两个线程同时通过检查。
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

                    // 必须在建立新连接前重置队列：Reset 会让代际自增，
                    // 上一条连接遗留的等待者因此会失败退出，而不是取走新连接的数据。
                    _incoming.Reset();
                    client = new TcpClient();
                    connectionCts = new CancellationTokenSource();
                    _client = client;
                    _connectionCts = connectionCts;
                }

                // TcpClient.ConnectAsync 不可取消（旧版本 TFM 上），所以用 AsyncUtility 把它包成可取消的：
                // 调用方一旦取消，立即返回取消异常，底层连接尝试在后台自行结束，不会阻塞调用方。
                await AsyncUtility.WithCancellation(client.ConnectAsync(endpoint.Host, endpoint.Port), cancellationToken).ConfigureAwait(false);
                NetworkStream stream;
                CancellationToken connectionToken;
                lock (_gate)
                {
                    // 握手期间可能已被 Disconnect 或 Dispose：此时 _connectionCts 已被换掉或取消，
                    // 这条连接不再属于任何人，必须放弃。
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || connectionCts.IsCancellationRequested)
                        throw new OperationCanceledException("The TCP connection was cancelled.");

                    // 关闭 Nagle 算法：它会把小包攒到一定量再发，最多引入 200 ms 延迟。
                    // 对实时游戏来说「多花一点带宽换低延迟」是正确的取舍。
                    client.NoDelay = true;
                    stream = client.GetStream();
                    connectionToken = connectionCts.Token;
                    _stream = stream;
                    Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
                }

                // fire-and-forget 启动读取循环：连接建立后必须有人持续把数据搬进队列，
                // 否则上层永远等不到 ReceiveAsync 返回。
                // 有意丢弃返回的 Task：它的异常已在内部全部处理并转成 Fail，不会泄漏未观察异常。
                _ = ReadLoopAsync(stream, connectionCts, connectionToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposed != 0)
            {
                // 主动取消不算故障，所以走「不带错误」的收尾，队列里的等待者会收到通用的断开异常。
                CloseAfterConnectFailure(connectionCts);
                throw;
            }
            catch (Exception exception)
            {
                // 真实失败（连接被拒、DNS 失败等）：记录原因并回落到 Disconnected。
                Fail(exception, connectionCts);
                throw;
            }
        }

        /// <summary>发送一帧。内部会加上 4 字节长度前缀。</summary>
        /// <param name="payload">完整帧（已由 Codec 编码），本方法不再解析其内容。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>写入并冲刷完成后结束的任务。</returns>
        /// <exception cref="ArgumentOutOfRangeException">帧超过 <see cref="MaxFrameSize"/> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">未连接时抛出。</exception>
        /// <exception cref="IOException">发送过程中连接失效时抛出。</exception>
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

            // 锁外再查一次状态：上面拿到的引用可能是刚被废弃的。
            // 这次检查是「尽力而为」，真正的保证仍靠下面持锁后的复查。
            if (State != NetworkConnectionState.Connected)
                throw new InvalidOperationException("TCP transport is not connected.");

            // 链接调用方令牌与连接令牌：连接被 Dispose 时，正在等待信号量的发送也应立刻失败，
            // 否则它会一直排在队列里，直到前面的发送超时才被唤醒。
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectionToken);
            await _sendLock.WaitAsync(linkedCancellation.Token).ConfigureAwait(false);
            var writeStarted = false;
            try
            {
                lock (_gate)
                {
                    // 持锁复查：拿到信号量之后连接可能已经断开，
                    // 此时再写会抛出一个语义模糊的 Socket 异常，不如主动给出明确错误。
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || State != NetworkConnectionState.Connected)
                        throw new IOException("TCP transport disconnected before the frame could be sent.");
                    stream = _stream ?? throw new IOException("TCP transport is disconnected.");
                }

                // 从这里开始字节已经可能进入 Socket 缓冲区，「取消」的语义随之改变，
                // 所以用这个标志区分「还没开始写」与「写到一半」。
                writeStarted = true;
                var frameLength = sizeof(int) + payload.Length;

                // 从共享池租借缓冲区，避免每次发送都分配一块新内存（GC 压力在高频发包时很可观）。
                // 注意 Rent 返回的数组长度通常大于请求长度，所以下面所有切片都必须显式指定长度。
                var frame = ArrayPool<byte>.Shared.Rent(frameLength);
                try
                {
                    // 长度前缀用小端写：这是本传输层的私有约定，与帧头的大端无关。
                    // 之所以选小端，是因为绝大多数客户端与服务端都是 x86/ARM 小端，省一次字节交换。
                    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, sizeof(int)), payload.Length);
                    payload.CopyTo(frame.AsMemory(sizeof(int)));

                    // 长度前缀与帧体一次 Write 写出，而不是分两次：
                    // 分两次会在两次调用之间留下一个「只有长度没有内容」的可见窗口，
                    // 虽然 TCP 流语义上不会丢数据，但会让对端的读取提前返回 0 字节可用，
                    // 增加对端处理半包的分支；一次写出最省心。
                    await stream.WriteAsync(frame.AsMemory(0, frameLength), linkedCancellation.Token).ConfigureAwait(false);

                    // 显式 Flush：部分平台上的 NetworkStream 有内部缓冲，不冲刷可能导致帧滞留。
                    await stream.FlushAsync(linkedCancellation.Token).ConfigureAwait(false);
                }
                finally
                {
                    // 必须在 finally 里归还：写入抛异常时同样要还，否则池会持续流失缓冲区。
                    ArrayPool<byte>.Shared.Return(frame);
                }
            }
            catch (OperationCanceledException) when (connectionToken.IsCancellationRequested || _disposed != 0)
            {
                // 连接侧取消：连接已经不可用，交给上层（Session）去处理断线，这里只透传。
                throw;
            }
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                // 调用方取消。若尚未开始写，帧一个字节都没发出去，连接完全健康，可以安全取消。
                if (writeStarted)
                    Fail(new IOException("TCP frame transmission was cancelled after it began.", exception), connectionCts);
                throw;
            }
            catch (Exception exception)
            {
                // 写入失败意味着流的内部状态已不确定（可能发出半帧），
                // 继续复用这条连接会让对端收到无法解析的数据，因此直接判定连接失效。
                Fail(exception, connectionCts);
                throw;
            }
            finally
            {
                // 无论哪条路径退出都必须释放信号量，否则后续所有发送都会永久阻塞。
                _sendLock.Release();
            }
        }

        /// <summary>从接收队列取一帧。队列为空时挂起。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完整帧，所有权交给调用方。</returns>
        /// <exception cref="OperationCanceledException">取消令牌被触发时抛出。</exception>
        /// <exception cref="IOException">连接已断开时抛出，异常内容即断线原因。</exception>
        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
            => _incoming.ReceiveAsync(cancellationToken);

        /// <summary>读取循环：从流里不断拆出完整帧并放入接收队列。</summary>
        /// <param name="stream">网络流。</param>
        /// <param name="connectionCts">本连接的取消源。</param>
        /// <param name="cancellationToken">本连接的取消令牌。</param>
        /// <remarks>
        /// 拆包流程严格分三步：读长度 → 等队列容量 → 读帧体。
        /// 「等容量」放在「读帧体」之前是背压的关键：
        /// 此时数据还留在内核接收缓冲区里，TCP 窗口不会继续打开，
        /// 对端发送速率被自然限流，而本地也不会提前分配好一大块内存等着被撑爆。
        /// </remarks>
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
                    // 每帧都在循环开头取一次代际号。
                    // 若在等待过程中队列被 Reset（发生了重连），后续入队会因为代际不符被拒绝，
                    // 从而避免把旧连接的数据写进新连接的队列。
                    var generation = _incoming.Generation;
                    if (!await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false))
                        throw new EndOfStreamException("The remote endpoint closed the connection.");
                    var length = BinaryPrimitives.ReadInt32LittleEndian(header);

                    // 长度校验不能省：负数会让 new byte[length] 抛溢出异常，
                    // 超大值则会导致一次巨大内存分配。两者都是典型的攻击面。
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
                // 读取循环的任何异常都等价于「连接已废」：置状态、关队列、释放 Socket，
                // 让所有等待 ReceiveAsync 的调用方立刻收到异常而不是永久挂起。
                Fail(exception, connectionCts);
            }
        }

        /// <summary>从流里精确读满指定字节数。</summary>
        /// <param name="stream">网络流。</param>
        /// <param name="buffer">目标缓冲区，会读到填满为止。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>读到足够数据返回 <c>true</c>；对端关闭返回 <c>false</c>。</returns>
        /// <remarks>
        /// TCP 是字节流，一次 <c>ReadAsync</c> 可能只返回 1 个字节（数据还在路上）。
        /// 如果把它当成「读完了」，就会把半个长度前缀当成完整长度、把半个帧体当成整帧，
        /// 之后整个流彻底错位。这就是所谓「半包」，必须用循环凑满。
        /// </remarks>
        private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);

                // 返回 0 是 TCP 的「有序关闭」信号（FIN），不是暂时没数据。
                // 这里不重试而是明确告知调用方「对端已关闭」，让它走断线流程。
                if (read == 0)
                    return false;
                offset += read;
            }
            return true;
        }

        /// <summary>把连接标记为失败：关闭接收队列、状态回落、释放底层资源。</summary>
        /// <param name="exception">失败原因，会原样传给所有等待接收的调用方。</param>
        /// <param name="expectedConnection">期望的连接标识；不为 <c>null</c> 时必须与当前一致才执行。</param>
        /// <remarks>
        /// <paramref name="expectedConnection"/> 这个参数是本类防错的关键：
        /// 一条已断开的旧连接的读取循环可能晚于新连接才抛异常，
        /// 若不校验身份就去 Fail，会直接把刚建立好的新连接一起关掉。
        /// </remarks>
        private void Fail(Exception exception, CancellationTokenSource? expectedConnection)
        {
            lock (_gate)
            {
                if (_disposed != 0
                    || (expectedConnection != null && !ReferenceEquals(_connectionCts, expectedConnection)))
                    return;

                // 先关队列：把异常交给所有挂起的接收者，它们会立刻以 Faulted 结束，
                // 上层 Session 的接收循环因此能马上感知断线。
                _incoming.Close(exception);
                Volatile.Write(ref _state, (int)NetworkConnectionState.Disconnected);
                CloseConnectionLocked();
            }
        }

        /// <summary>连接尝试失败后的收尾：不记录错误原因，仅释放资源。</summary>
        /// <param name="expectedConnection">期望的连接标识。</param>
        /// <remarks>
        /// 与 <see cref="Fail"/> 的唯一区别是调用 <see cref="PayloadQueue.Close(Exception)"/> 时不传异常。
        /// 用于「调用方主动取消」这种预期路径——此时不想让 LastError 里留下一个看起来像故障的异常。
        /// </remarks>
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

        /// <summary>在持锁状态下释放连接资源，并清空所有连接字段。</summary>
        /// <remarks>
        /// 用 <see cref="Interlocked.Exchange{T}(ref T, T)"/> 先把字段换成 <c>null</c> 再操作局部变量，
        /// 是为了让「字段已清空」这件事在其他线程看来是原子的：
        /// 一旦字段变 null，迟到的回调就无法再通过 <c>ReferenceEquals</c> 身份校验，
        /// 也就不会重复释放。
        /// </remarks>
        private void CloseConnectionLocked()
        {
            var connectionCts = Interlocked.Exchange(ref _connectionCts, null);
            var stream = Interlocked.Exchange(ref _stream, null);
            var client = Interlocked.Exchange(ref _client, null);

            // 先取消再释放：让仍在 await 的操作收到「已取消」而不是「对象已释放」。
            // 每个 Dispose 都单独 try：任意一个失败都不能阻断后续清理，否则句柄会泄漏。
            try { connectionCts?.Cancel(); } catch (ObjectDisposedException) { }
            try { stream?.Dispose(); } catch (ObjectDisposedException) { }
            try { client?.Dispose(); } catch (ObjectDisposedException) { }
            connectionCts?.Dispose();
        }

        /// <summary>释放传输实例。可重复调用。</summary>
        /// <remarks>
        /// 这里先置 <c>_disposed</c> 再进锁：置位之后所有进入临界区的路径都会看到「已释放」，
        /// 从而拒绝新的连接/发送，不会与正在进行的清理交错。
        /// </remarks>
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
                throw new ObjectDisposedException(nameof(TcpTransport));
        }
    }
}
