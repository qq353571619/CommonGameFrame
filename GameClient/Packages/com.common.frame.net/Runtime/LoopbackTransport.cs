#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Net
{
    /// <summary>
    /// 本地回环传输：不发真实网络包，把「发送」记录到内存列表，把「接收」完全交给调用方注入。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 用途有三类：编辑器里跑纯逻辑、自动化测试模拟服务端、以及「单机模式」下让上层代码不必分支。
    /// </para>
    /// <para>
    /// 工作方式：调用 <see cref="SendAsync"/> 时只把字节复制进 <see cref="SentPayloads"/>，
    /// 于是测试可以断言「上层到底发了什么」；
    /// 服务端方向的流量由测试代码通过 <see cref="EnqueueIncoming"/> 主动灌进来。
    /// 收发两个方向都是同步完成的（返回已完成的 Task），因此不会引入任何时序不确定性。
    /// </para>
    /// <para>
    /// 所有的队列也都有上限：<see cref="SentPayloads"/> 满了会从**头部**丢弃最旧的记录。
    /// 这一点很重要——如果无界增长，一个漏了断言、反复发包的测试跑几分钟就会吃掉几个 G 内存。
    /// 也正因如此，本类只适合验证「最近发了什么」，不适合做完整的历史归档。
    /// </para>
    /// </remarks>
    public sealed class LoopbackTransport : INetworkTransport, INetworkReceiveQueueTransport
    {
        /// <summary>单帧上限，与协议层一致。</summary>
        public const int MaxFrameSize = NetworkProtocol.MaxFrameSize;

        /// <summary>接收队列默认帧数上限，复用 TCP 的默认值以保持各传输行为一致。</summary>
        public const int DefaultMaxReceiveMessages = TcpTransport.DefaultMaxReceiveMessages;

        /// <summary>接收队列默认字节上限，复用 TCP 的默认值。</summary>
        public const long DefaultMaxReceiveBytes = TcpTransport.DefaultMaxReceiveBytes;

        /// <summary>发送记录默认最多保留的帧数。</summary>
        public const int DefaultMaxSentPayloads = 256;

        /// <summary>发送记录默认最多占用的字节数，16 MB。</summary>
        public const long DefaultMaxSentBytes = 16L * 1024 * 1024;

        /// <summary>保护全部可变状态的同步锁。因为完全没有 IO，这里的锁不会造成任何阻塞风险。</summary>
        private readonly object _gate = new();

        /// <summary>接收队列，由 <see cref="EnqueueIncoming"/> 写入。</summary>
        private readonly PayloadQueue _incoming;

        /// <summary>已发送帧的副本，按发送顺序排列（队首最旧）。</summary>
        private readonly List<byte[]> _sentPayloads = new();

        /// <summary>发送记录帧数上限。</summary>
        private readonly int _maxSentPayloads;

        /// <summary>发送记录字节上限。</summary>
        private readonly long _maxSentBytes;

        /// <summary>当前发送记录的总字节数，与列表同步增减。</summary>
        private long _sentPayloadBytes;

        /// <summary>连接状态。</summary>
        private int _state = (int)NetworkConnectionState.Disconnected;

        /// <summary>是否已释放。</summary>
        private int _disposed;

        /// <summary>创建回环传输实例。</summary>
        /// <param name="maxReceiveMessages">接收队列帧数上限。</param>
        /// <param name="maxReceiveBytes">接收队列字节上限。</param>
        /// <param name="maxSentPayloads">发送记录帧数上限。</param>
        /// <param name="maxSentBytes">发送记录字节上限。</param>
        /// <exception cref="ArgumentOutOfRangeException">发送记录上限不为正数时抛出。</exception>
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

        /// <summary>Returns a bounded snapshot so concurrent sends cannot mutate an exposed collection.</summary>
        /// <remarks>
        /// 每次都 <c>ToArray()</c> 复制一份，而不是把内部列表暴露出去：
        /// 若直接返回内部列表，测试在遍历时若有发送发生，就会抛「集合已被修改」；
        /// 而且在锁外遍历内部列表本身就不安全。
        /// 复制的代价可以接受——这个属性只在断言时被读，不在热路径上。
        /// </remarks>
        public IReadOnlyCollection<byte[]> SentPayloads
        {
            get { lock (_gate) return _sentPayloads.ToArray(); }
        }

        /// <summary>「连接」到目标地址。实际上不建立任何网络资源，只是把状态置为 Connected。</summary>
        /// <param name="endpoint">任意地址（不做 scheme 校验，回环不需要）。</param>
        /// <param name="cancellationToken">取消令牌，已取消时立刻失败。</param>
        /// <returns>已完成的任务。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="endpoint"/> 为 <c>null</c> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">已连接或正在连接时抛出。</exception>
        /// <exception cref="ObjectDisposedException">实例已释放时抛出。</exception>
        public Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (endpoint == null)
                throw new ArgumentNullException(nameof(endpoint));
            lock (_gate)
            {
                ThrowIfDisposed();

                // 直接比较状态位而不做 CAS：整段逻辑都在锁内，不存在并发写。
                if (_state != (int)NetworkConnectionState.Disconnected)
                    throw new InvalidOperationException("Loopback transport is already connected or connecting.");

                // 重置接收队列并清空发送记录，模拟「新连接从干净状态开始」。
                _incoming.Reset();
                ClearSentPayloadsLocked();
                Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
            }
            return Task.CompletedTask;
        }

        /// <summary>「发送」一帧：只记录到 <see cref="SentPayloads"/>，不产生任何真实流量。</summary>
        /// <param name="payload">完整帧。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已完成的任务。</returns>
        /// <exception cref="ArgumentOutOfRangeException">超过 <see cref="MaxFrameSize"/> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">未连接时抛出。</exception>
        /// <exception cref="ObjectDisposedException">实例已释放时抛出。</exception>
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

                // ToArray 是必要的：调用方的 Memory 可能指向一块会被复用的池化缓冲区，
                // 直接存引用会让测试断言的「发出去的字节」在稍后被悄悄改写。
                RecordSentPayloadLocked(payload.ToArray());
            }
            return Task.CompletedTask;
        }

        /// <summary>从接收队列取一帧。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>一帧数据。</returns>
        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
            => _incoming.ReceiveAsync(cancellationToken);

        /// <summary>注入一帧「服务端下发」的数据，模拟收到消息。</summary>
        /// <param name="payload">要注入的帧。</param>
        /// <exception cref="ArgumentNullException"><paramref name="payload"/> 为 <c>null</c> 时抛出。</exception>
        /// <exception cref="ArgumentOutOfRangeException">超过 <see cref="MaxFrameSize"/> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">未连接时抛出。</exception>
        /// <exception cref="ObjectDisposedException">实例已释放时抛出。</exception>
        /// <remarks>
        /// 内部做了一次 <c>Clone()</c>：测试代码常把同一个 byte[] 反复复用并修改内容，
        /// 若不复制，队列里的「历史消息」会随着复用被改写，断言结果完全不可信。
        /// </remarks>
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

        /// <summary>断开连接，并把等待中的接收者全部唤起。</summary>
        /// <remarks>
        /// 这是接口之外的额外方法：真实传输靠底层 Socket 关闭来感知断开，
        /// 而回环没有底层，只能由测试显式调用，才能让上层走一遍「断线 → 重连」的完整流程。
        /// </remarks>
        public void Disconnect()
        {
            lock (_gate)
            {
                Volatile.Write(ref _state, (int)NetworkConnectionState.Disconnected);
                _incoming.Close();
                ClearSentPayloadsLocked();
            }
        }

        /// <summary>释放实例。可重复调用。</summary>
        /// <remarks>
        /// 这里把 <see cref="Interlocked.Exchange(ref int, int)"/> 放进锁内，
        /// 而不是像其他传输那样放在锁外：因为整段清理逻辑必须完整执行一次，
        /// 而本类没有「清理期间还要拒绝新操作」的并发压力，放在锁内更直观。
        /// </remarks>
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

        /// <summary>记录一次发送，并在超出上限时从头部裁剪。</summary>
        /// <param name="payload">要记录的帧（调用方已复制）。</param>
        /// <remarks>
        /// 用「从头部逐条丢弃」而不是「整批清空」：测试通常关心**最近**发了什么，
        /// 保留尾部（最新的 N 条）比清空更有用，也不会让断言里的序号突然全部失配。
        /// </remarks>
        private void RecordSentPayloadLocked(byte[] payload)
        {
            while (_sentPayloads.Count > 0
                && (_sentPayloads.Count >= _maxSentPayloads || payload.Length > _maxSentBytes - _sentPayloadBytes))
            {
                _sentPayloadBytes -= _sentPayloads[0].Length;
                _sentPayloads.RemoveAt(0);
            }

            // 单帧就超过总上限：此时无论怎么裁剪都放不下，直接放弃记录。
            // 注意这里返回而不是抛异常——发送本身是成功的，只是「观测记录」装不下，
            // 不该因此让业务逻辑失败。
            if (payload.Length > _maxSentBytes)
                return;
            _sentPayloads.Add(payload);
            _sentPayloadBytes += payload.Length;
        }

        /// <summary>清空发送记录与字节计数。</summary>
        private void ClearSentPayloadsLocked()
        {
            _sentPayloads.Clear();
            _sentPayloadBytes = 0;
        }

        /// <summary>已释放时抛异常。</summary>
        /// <exception cref="ObjectDisposedException">实例已释放时抛出。</exception>
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(LoopbackTransport));
        }
    }
}
