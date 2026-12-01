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
    /// <summary>
    /// 基于 UDP 的传输实现。依赖数据报边界完成「一次 Receive 一帧」，因此**没有**长度前缀。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 与 <see cref="TcpTransport"/> 的语义差异（这是选型时最该想清楚的一点）：
    /// </para>
    /// <list type="bullet">
    /// <item><description>不保证送达：丢包由网络与接收队列共同造成，本类只负责计数，不重传。</description></item>
    /// <item><description>不保证顺序：上层的 Sequence 字段就是为排序/去重准备的。</description></item>
    /// <item><description>天然有消息边界：一个数据报就是一个帧，不存在粘包/半包。</description></item>
    /// </list>
    /// <para>
    /// 背压策略与 TCP 相反：队列满时**丢弃**而不是阻塞读取。
    /// 理由是 UDP 不重传，阻塞读取只会让丢弃从「应用层队列」转移到「内核接收缓冲区」，
    /// 同时把延迟越堆越高；实时性场景下，丢掉过期数据比补发旧数据更有价值。
    /// 丢弃数量通过 <see cref="DroppedReceiveMessages"/> 暴露，便于监控链路质量。
    /// </para>
    /// </remarks>
    public sealed class UdpTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        /// <summary>UDP 数据报的理论最大载荷：65535 − 20（IP 头）− 8（UDP 头）。</summary>
        public const int DefaultMaxDatagramSize = 65507;

        /// <summary>接收队列默认允许排队的帧数。</summary>
        public const int DefaultMaxReceiveMessages = 256;

        /// <summary>接收队列默认允许排队的字节数，16 MB。</summary>
        public const long DefaultMaxReceiveBytes = 16L * 1024 * 1024;

        /// <summary>保护连接字段与状态位的同步锁。</summary>
        private readonly object _gate = new();

        /// <summary>接收队列。读取循环写入，上层取出。</summary>
        private readonly PayloadQueue _incoming;

        /// <summary>发送串行化信号量。UdpClient 的发送虽无流式串行要求，但统一串行化可避免底层 socket 状态竞争。</summary>
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        /// <summary>单个数据报允许的最大字节数，构造时固定。</summary>
        private readonly int _maxDatagramSize;

        /// <summary>当前 UDP 客户端。为 <c>null</c> 表示未连接。仅在 <c>_gate</c> 内读写。</summary>
        private UdpClient? _client;

        /// <summary>当前连接的取消源，同时充当连接代际标识。</summary>
        private CancellationTokenSource? _connectionCts;

        /// <summary>连接状态。</summary>
        private int _state = (int)NetworkConnectionState.Disconnected;

        /// <summary>是否已释放。</summary>
        private int _disposed;

        /// <summary>因「数据报过大」或「接收队列已满」而被丢弃的数据报数量。</summary>
        /// <remarks>
        /// 用 long 而不是 int：长时间运行（尤其弱网）时累积量可能很大，int 会溢出成负数，
        /// 监控面板上出现负的丢包数是非常难解释的现象。
        /// </remarks>
        private long _droppedReceiveMessages;

        /// <summary>创建 UDP 传输实例。</summary>
        /// <param name="maxReceiveMessages">接收队列帧数上限。</param>
        /// <param name="maxReceiveBytes">接收队列字节上限。</param>
        /// <param name="maxDatagramSize">单个数据报上限，不得超过 <see cref="DefaultMaxDatagramSize"/>。</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDatagramSize"/> 超出 <c>1..65507</c> 时抛出。</exception>
        public UdpTransport(
            int maxReceiveMessages = DefaultMaxReceiveMessages,
            long maxReceiveBytes = DefaultMaxReceiveBytes,
            int maxDatagramSize = DefaultMaxDatagramSize)
        {
            // 上限卡在 65507 而不是 65535：超过它的数据报在 IP 层就会被分片，
            // 任一分片丢失都会导致整个数据报丢失，可靠性反而更差。
            if (maxDatagramSize <= 0 || maxDatagramSize > DefaultMaxDatagramSize)
                throw new ArgumentOutOfRangeException(nameof(maxDatagramSize));
            _incoming = new PayloadQueue(maxReceiveMessages, maxReceiveBytes);
            _maxDatagramSize = maxDatagramSize;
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

        /// <summary>本传输允许的单帧上限，等于构造时指定的数据报上限。</summary>
        /// <remarks>
        /// 注意它比 <see cref="NetworkProtocol.MaxFrameSize"/>（1 MB）小得多。
        /// 因此走 UDP 时，上层 Codec 的 <c>MaxFrameSize</c> 会被这个值压住，
        /// 超过 64 KB 的业务消息必须自行分片，否则在发送处就会被拒绝。
        /// </remarks>
        public int MaxFrameSize => _maxDatagramSize;

        /// <summary>累计被丢弃的数据报数量。持续增长说明消费端跟不上或链路在丢包。</summary>
        public long DroppedReceiveMessages => Interlocked.Read(ref _droppedReceiveMessages);

        /// <summary>建立 UDP「连接」（本质是设置对端地址并启动读取循环）。</summary>
        /// <param name="endpoint">目标地址，scheme 必须为 <c>udp</c>。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>连接建立完成的任务。</returns>
        /// <exception cref="PlatformNotSupportedException">在 Unity WebGL 上调用时抛出。</exception>
        /// <exception cref="ArgumentException">地址非法或 scheme 不是 <c>udp</c> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">已连接或正在连接时抛出。</exception>
        public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
#if UNITY_WEBGL
            // WebGL 只有 WebSocket，没有 UDP。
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

                    // 重置接收队列（代际自增），并把上一轮的丢包计数清零，
                    // 否则监控上会把上一条连接的丢包算到新连接头上。
                    _incoming.Reset();
                    Interlocked.Exchange(ref _droppedReceiveMessages, 0);
                    client = new UdpClient();
                    connectionCts = new CancellationTokenSource();
                    _client = client;
                    _connectionCts = connectionCts;
                }

                // UdpClient.Connect 是同步方法（内部只做一次 bind/connect 系统调用），
                // 但 DNS 解析可能阻塞数百毫秒。用 Task.Run 把它挪到线程池，
                // 避免在调用方的线程（可能是主线程）上同步阻塞。
                var connectTask = Task.Run(() => client.Connect(endpoint.Host, endpoint.Port), cancellationToken);
                await AsyncUtility.WithCancellation(connectTask, cancellationToken).ConfigureAwait(false);
                CancellationToken connectionToken;
                lock (_gate)
                {
                    // 期间可能已被 Disconnect/Dispose，这条连接不再属于任何人。
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || connectionCts.IsCancellationRequested)
                        throw new OperationCanceledException("The UDP connection was cancelled.");
                    connectionToken = connectionCts.Token;
                    Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
                }

                // 启动读取循环。UDP 的「连接」只确定了默认对端，仍需持续 Receive 才能拿到数据。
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

        /// <summary>发送一个数据报。</summary>
        /// <param name="payload">完整帧；发送时不再添加任何长度前缀。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>发送完成的任务（仅表示已交给内核，不表示对端收到）。</returns>
        /// <exception cref="ArgumentOutOfRangeException">超过 <see cref="MaxFrameSize"/> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">未连接时抛出。</exception>
        /// <exception cref="IOException">发送字节数与请求不符时抛出（视为连接异常）。</exception>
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
                    // 拿到信号量后复查：期间可能已经断开，此时发送必然失败且失败原因无意义。
                    if (_disposed != 0 || !ReferenceEquals(_connectionCts, connectionCts) || State != NetworkConnectionState.Connected)
                        throw new IOException("UDP transport disconnected before the datagram could be sent.");
                    client = _client ?? throw new IOException("UDP transport is disconnected.");
                }

                Task<int> sendTask;

                // 零拷贝快路径：如果调用方传进来的是一段数组支撑的 Memory，
                // 就直接把底层数组切片交给 Socket，省掉一次整帧复制。
                // 热点路径（每帧同步数据）上这一份复制就是可观的 GC 压力。
                if (MemoryMarshal.TryGetArray(payload, out var segment) && segment.Array != null)
                    sendTask = client.Client.SendAsync(
                        new ArraySegment<byte>(segment.Array, segment.Offset, segment.Count), SocketFlags.None);
                else
                {
                    // 兜底路径：Memory 来自池或原生内存，没有可直接使用的托管数组，只能复制一份。
                    var bytes = payload.ToArray();
                    sendTask = client.Client.SendAsync(new ArraySegment<byte>(bytes), SocketFlags.None);
                }

                // Socket.SendAsync 不接受取消令牌，用 AsyncUtility 包一层以获得可取消语义。
                var sent = await AsyncUtility.WithCancellation(sendTask, linkedCancellation.Token).ConfigureAwait(false);

                // UDP 是「全有或全无」的：要么整个数据报发出，要么一个字节都没发。
                // 出现部分发送说明底层行为异常（或缓冲区被截断），此时连接不可信。
                if (sent != payload.Length)
                    throw new IOException($"UDP sent {sent} of {payload.Length} bytes.");
            }
            catch (OperationCanceledException) when (connectionToken.IsCancellationRequested || _disposed != 0)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 调用方取消：UDP 发送是原子的，取消时要么未发、要么已完整发出，不存在「半帧污染流」的问题，
                // 因此这里不像 TCP 那样把取消升级为断线。
                throw;
            }
            catch (Exception exception)
            {
                // 其他失败（例如 ICMP 端口不可达导致的 ConnectionReset）说明对端不可用，走断线流程。
                Fail(exception, connectionCts);
                throw;
            }
            finally
            {
                _sendLock.Release();
            }
        }

        /// <summary>从接收队列取一帧。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>一个完整帧。</returns>
        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
            => _incoming.ReceiveAsync(cancellationToken);

        /// <summary>读取循环：持续接收数据报并放入接收队列。</summary>
        /// <param name="client">UDP 客户端。</param>
        /// <param name="connectionCts">本连接的取消源。</param>
        /// <param name="cancellationToken">本连接的取消令牌。</param>
        /// <remarks>
        /// 这里既不做长度前缀解析，也不等待容量：数据报边界天然就是一帧，
        /// 而队列满时选择丢弃（<see cref="PayloadQueue.TryEnqueue"/> 返回 <c>false</c>），
        /// 以保证读取循环永远跟得上内核，不在应用层制造额外延迟。
        /// </remarks>
        private async Task ReadLoopAsync(
            UdpClient client,
            CancellationTokenSource connectionCts,
            CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    // 记录代际，防止重连后把旧连接的数据报写进新连接的队列。
                    var generation = _incoming.Generation;

                    // UdpClient.ReceiveAsync 没有取消重载，用 AsyncUtility 包装成可取消的。
                    // 取消时底层接收仍在后台挂着，但会被随后的 UdpClient.Dispose 一并终结。
                    var result = await AsyncUtility.WithCancellation(client.ReceiveAsync(), cancellationToken).ConfigureAwait(false);

                    // 超限数据报直接丢弃：它连协议帧的最小长度都不满足，
                    // 既不可能被正确解析，也不该占用队列。
                    if (result.Buffer.Length > MaxFrameSize)
                    {
                        Interlocked.Increment(ref _droppedReceiveMessages);
                        continue;
                    }

                    // 队列满 → 丢弃并计数。这是 UDP 的背压选择：宁可丢新包，也不阻塞读取。
                    if (!_incoming.TryEnqueue(result.Buffer, generation))
                        Interlocked.Increment(ref _droppedReceiveMessages);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                // UDP 上最常见的异常是「端口不可达」（ICMP Port Unreachable 会在下次 Receive 时以
                // ConnectionReset 形式抛出）。此时对端确实不可用，按断线处理。
                Fail(exception, connectionCts);
            }
        }

        /// <summary>校验地址格式。</summary>
        /// <param name="endpoint">待校验地址。</param>
        /// <exception cref="ArgumentException">地址为空、scheme 不是 <c>udp</c>，或缺少端口时抛出。</exception>
        private static void ValidateEndpoint(Uri endpoint)
        {
            if (endpoint == null || !string.Equals(endpoint.Scheme, "udp", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A udp://host:port endpoint is required.", nameof(endpoint));

            // 端口必须显式给出：UDP 没有「默认端口」的概念，缺省值（-1）会让 Connect 直接失败，
            // 提前检查能给出更明确的错误信息。
            if (endpoint.Port <= 0)
                throw new ArgumentException("A UDP port is required.", nameof(endpoint));
        }

        /// <summary>把连接标记为失败：关闭队列、状态回落、释放资源。</summary>
        /// <param name="exception">失败原因，会传给所有等待接收的调用方。</param>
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
            var client = Interlocked.Exchange(ref _client, null);

            // 先取消（唤醒挂起的 ReceiveAsync），再释放 Socket。
            try { connectionCts?.Cancel(); } catch (ObjectDisposedException) { }
            try { client?.Dispose(); } catch (ObjectDisposedException) { }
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
                throw new ObjectDisposedException(nameof(UdpTransport));
        }
    }
}
