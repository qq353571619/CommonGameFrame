#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Net
{
    /// <summary>连接的三种状态。状态机只允许 Disconnected → Connecting → Connected，以及任意状态回落到 Disconnected。</summary>
    /// <remarks>
    /// 不存在 Connected → Connecting 的直达路径：任何重连都必须先经过一次 Disconnected，
    /// 否则「旧连接还在收包、新连接已经开始连接」的两个活跃连接会同时存在，
    /// 导致事件乱序、发送落错管道。
    /// </remarks>
    public enum NetworkConnectionState
    {
        /// <summary>未连接，或连接已断开。此状态可以发起新的连接。</summary>
        Disconnected,

        /// <summary>正在连接（含重连退避阶段）。此状态不接受发送，也不接受第二个连接请求。</summary>
        Connecting,

        /// <summary>已连接，可正常收发。</summary>
        Connected
    }

    /// <summary>
    /// 传输层抽象：把「一条连接上的字节收发」封装成统一的异步接口。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 契约一：<see cref="ReceiveAsync"/> 每次返回一个**完整帧**，不做粘包/拆包暴露。
    /// 基于流的实现（TCP/WebSocket）内部负责重组，基于数据报的实现（UDP）依赖报文边界。
    /// 上层因此永远不需要关心半包。
    /// </para>
    /// <para>
    /// 契约二：返回的数组所有权转移给调用方，实现不得复用该数组。
    /// 若是从池里租借的缓冲区，必须在交出前复制一份，否则下一轮读取会覆盖上层正在处理的数据。
    /// </para>
    /// <para>
    /// 契约三：实现必须允许「接收与发送并发」，但同一时刻只应有一个接收者。
    /// 部分实现会把接收结果放入内部队列（见 <see cref="INetworkReceiveQueueTransport"/>），
    /// 此时多个接收者可以安全地并发 await。
    /// </para>
    /// <para>
    /// 线程模型：实现的方法会在线程池线程上被调用，返回值可能在线程池线程上完成。
    /// 事件发布、UI 更新必须由调用方（<see cref="NetworkSession"/>）切回主线程，
    /// 传输层自身不触碰任何 Unity API。
    /// </para>
    /// </remarks>
    public interface INetworkTransport : IDisposable
    {
        /// <summary>当前连接状态。可从任意线程读取，不得阻塞。</summary>
        NetworkConnectionState State { get; }

        /// <summary>最近一次导致连接失败的原因；未发生过失败时为 <c>null</c>。</summary>
        /// <remarks>
        /// 存在的意义是把「传输层看到的底层异常（如 SocketException）」透传给上层，
        /// 上层在包装 <see cref="NetworkError"/> 时优先取它，而不是笼统的取消异常。
        /// </remarks>
        Exception? LastError { get; }

        /// <summary>建立连接。</summary>
        /// <param name="endpoint">目标地址，形如 <c>tcp://host:port</c>、<c>udp://host:port</c>、<c>ws(s)://host/path</c>。</param>
        /// <param name="cancellationToken">取消令牌。取消后连接必须回到 <see cref="NetworkConnectionState.Disconnected"/>。</param>
        /// <returns>连接建立完成的任务。</returns>
        /// <exception cref="InvalidOperationException">当前状态不是 Disconnected（已在连接或已连接）时抛出。</exception>
        /// <exception cref="ArgumentException">地址缺失或 scheme 与本实现不匹配时抛出。</exception>
        /// <exception cref="OperationCanceledException">取消令牌被触发时抛出。</exception>
        Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default);

        /// <summary>发送一个完整帧。</summary>
        /// <param name="payload">完整帧字节（已由 Codec 拼装完毕），实现不得修改其内容。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>该帧被写入传输通道后完成的任务。</returns>
        /// <exception cref="InvalidOperationException">当前未处于 Connected 状态时抛出。</exception>
        /// <remarks>
        /// 并发调用必须安全。基于流的实现会内部串行化写入，
        /// 否则两个帧的字节会交错，对端收到的是无法解析的垃圾数据。
        /// </remarks>
        Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default);

        /// <summary>等待并取出一个完整帧。</summary>
        /// <param name="cancellationToken">接收取消令牌。</param>
        /// <returns>一个完整帧的字节数组，所有权归调用方。</returns>
        /// <exception cref="OperationCanceledException">取消令牌被触发时抛出。</exception>
        /// <exception cref="System.IO.IOException">连接断开时抛出；异常对象即断线原因。</exception>
        Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>Optional receive-queue diagnostics for transports that buffer inbound frames.</summary>
    /// <remarks>
    /// 带内部接收队列的实现（TCP/UDP/WebSocket/Loopback）额外暴露这组指标。
    /// 业务侧可用它判断「客户端处理不过来」还是「网络真慢」——
    /// 队列长期贴着上限说明是消费端瓶颈，而不是链路问题。
    /// 通过独立接口暴露而不是塞进 <see cref="INetworkTransport"/>，是为了让不做缓冲的实现不必假装有队列。
    /// </remarks>
    public interface INetworkReceiveQueueTransport
    {
        /// <summary>当前排队等待上层取走的帧数量。</summary>
        int ReceiveQueueCount { get; }

        /// <summary>当前排队帧的总字节数。</summary>
        long ReceiveQueueBytes { get; }

        /// <summary>队列允许的最大帧数量。达到上限后接收循环会暂停读取（或丢弃，视实现而定）。</summary>
        int MaxReceiveMessages { get; }

        /// <summary>队列允许的最大字节数。</summary>
        long MaxReceiveBytes { get; }
    }

    /// <summary>连接状态变化事件。</summary>
    /// <remarks>
    /// 只在状态**真正发生变化**且该变化仍是最新状态时发布，
    /// 因此订阅方可以把它当作可靠的状态镜像，不必自己去重。
    /// 事件可能在任意线程上抛出，涉及 UI 的操作需要自行切主线程。
    /// </remarks>
    public readonly struct NetworkStateChanged
    {
        /// <summary>创建状态变化事件。</summary>
        /// <param name="state">变化后的新状态。</param>
        public NetworkStateChanged(NetworkConnectionState state) => State = state;

        /// <summary>变化后的新状态。事件里不带旧状态，因为订阅方持有上一次的值即可自行比较。</summary>
        public NetworkConnectionState State { get; }
    }

    /// <summary>收到一条业务消息的事件。</summary>
    /// <remarks>
    /// <para>
    /// 结构体而非类：网络热路径上每条消息都要发布一次事件，避免每条消息一次堆分配。
    /// </para>
    /// <para>
    /// 心跳帧不会以本事件形式抛出——它在 <see cref="NetworkSession"/> 的接收循环里已被消费，
    /// 只用于刷新「最后收包时间」。
    /// </para>
    /// </remarks>
    public readonly struct NetworkMessageReceived
    {
        /// <summary>只带载荷的简化构造，其余字段全部取默认值。</summary>
        /// <param name="payload">消息体。帧头被视为空。</param>
        /// <remarks>适合「不关心消息类型、只关心里面的字节」的场景，例如自定义二次封装协议。</remarks>
        public NetworkMessageReceived(byte[] payload)
            : this(Array.Empty<byte>(), payload, 0, 0, NetworkMessageKind.Normal, NetworkMessageFlags.None, 0, 0) { }

        /// <summary>带版本、消息 Id 与消息类型的构造，帧头按类型自动推导。</summary>
        /// <param name="payload">消息体。</param>
        /// <param name="protocolVersion">协议版本。</param>
        /// <param name="messageId">消息 Id。</param>
        /// <param name="kind">消息类型。</param>
        /// <remarks>
        /// 帧头字节留空，只把 <see cref="Flags"/> 按 <paramref name="kind"/> 填好。
        /// 这是因为调用方手里没有原始帧头字节，凭空生成一份反而会与真实帧头不一致。
        /// </remarks>
        public NetworkMessageReceived(byte[] payload, int protocolVersion, int messageId, NetworkMessageKind kind)
            : this(
                Array.Empty<byte>(),
                payload,
                protocolVersion,
                messageId,
                kind,
                kind == NetworkMessageKind.Heartbeat ? NetworkMessageFlags.Heartbeat : NetworkMessageFlags.None,
                0,
                0) { }

        /// <summary>由协议消息直接构造，字段全部原样搬运。</summary>
        /// <param name="message">解码后的协议消息。</param>
        /// <remarks>
        /// 这是接收循环实际使用的构造：保留原始帧头字节，
        /// 便于业务侧做签名校验或转发时不必重新编码帧头。
        /// </remarks>
        public NetworkMessageReceived(NetworkProtocolMessage message)
            : this(
                message.HeaderBytes,
                message.Payload,
                message.ProtocolVersion,
                message.MessageId,
                message.Kind,
                message.Flags,
                message.Sequence,
                message.CorrelationId) { }

        /// <summary>全字段构造。</summary>
        /// <param name="header">原始帧头字节，不得为 <c>null</c>。</param>
        /// <param name="payload">消息体，不得为 <c>null</c>。</param>
        /// <param name="protocolVersion">协议版本。</param>
        /// <param name="messageId">消息 Id，用于路由到具体处理逻辑。</param>
        /// <param name="kind">消息类型（普通/心跳）。</param>
        /// <param name="flags">帧标志位。</param>
        /// <param name="sequence">发送序号，用于排序与去重。</param>
        /// <param name="correlationId">请求-响应关联 Id，响应方回填请求方的值。</param>
        /// <exception cref="ArgumentNullException"><paramref name="header"/> 或 <paramref name="payload"/> 为 <c>null</c> 时抛出。</exception>
        public NetworkMessageReceived(
            byte[] header,
            byte[] payload,
            int protocolVersion,
            int messageId,
            NetworkMessageKind kind,
            NetworkMessageFlags flags,
            uint sequence,
            long correlationId)
        {
            // 两个数组都是结构体的「外部所有权」，这里只做空值校验而不做防御性复制：
            // 事件是每条消息都要发的高频路径，复制一次就是一次整帧的内存分配。
            // 约定数组在交给订阅方之后不再被任何人修改，由 Session 的接收循环保证。
            Header = header ?? throw new ArgumentNullException(nameof(header));
            Payload = payload ?? throw new ArgumentNullException(nameof(payload));
            ProtocolVersion = protocolVersion;
            MessageId = messageId;
            Kind = kind;
            Flags = flags;
            Sequence = sequence;
            CorrelationId = correlationId;
        }

        /// <summary>原始帧头字节，长度通常为 32（内置协议）。</summary>
        public byte[] Header { get; }

        /// <summary>消息体字节。</summary>
        public byte[] Payload { get; }

        /// <summary>消息体的别名。保留两个名字是为了兼容「按 body 命名」的业务代码习惯。</summary>
        public byte[] Body => Payload;

        /// <summary>协议版本。</summary>
        public int ProtocolVersion { get; }

        /// <summary>消息 Id。</summary>
        public int MessageId { get; }

        /// <summary>消息类型。</summary>
        public NetworkMessageKind Kind { get; }

        /// <summary>帧标志位，可用于判断是否压缩/加密。</summary>
        public NetworkMessageFlags Flags { get; }

        /// <summary>发送方递增序号。重连后不保证连续，只能用于同一连接内的排序。</summary>
        public uint Sequence { get; }

        /// <summary>请求-响应关联 Id。0 表示这条消息不参与请求响应配对。</summary>
        public long CorrelationId { get; }
    }

    /// <summary>网络错误事件。</summary>
    /// <remarks>
    /// 连接失败、连接丢失、重连单次失败都会发布本事件。
    /// 上层据此可以区分「彻底断开」（随后还会收到一次 Disconnected 状态事件）
    /// 与「重连途中某次失败」（状态仍为 Connecting）。
    /// </remarks>
    public readonly struct NetworkError
    {
        /// <summary>创建错误事件。</summary>
        /// <param name="message">给人看的错误摘要，用于日志与提示。</param>
        /// <param name="exception">原始异常，便于定位到具体 Socket 错误码；可能为 <c>null</c>（例如主动取消）。</param>
        public NetworkError(string message, Exception? exception = null)
        {
            Message = message;
            Exception = exception;
        }

        /// <summary>错误摘要。</summary>
        public string Message { get; }

        /// <summary>原始异常。为 <c>null</c> 表示这是预期内的中断（如用户主动断开）。</summary>
        public Exception? Exception { get; }
    }
}
