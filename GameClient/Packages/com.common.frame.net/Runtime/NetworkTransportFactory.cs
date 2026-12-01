#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Net
{
    /// <summary>
    /// 传输工厂。每次连接（尤其是每次重连）都调用它创建**新的**传输实例。
    /// </summary>
    /// <remarks>
    /// 之所以是工厂而不是「直接持有传输实例」：断开的 Socket 无法复用，
    /// 重连必须能拿到一个全新的对象。这是整个重连机制能成立的前提。
    /// 实现必须是无状态的、可并发调用的，且每次返回互不共享的新实例。
    /// </remarks>
    public interface INetworkTransportFactory
    {
        /// <summary>创建一个新的传输实例。</summary>
        /// <returns>新实例，所有权交给调用方。</returns>
        INetworkTransport Create();
    }

    /// <summary>
    /// 能根据目标地址选择协议的传输工厂。
    /// </summary>
    /// <remarks>
    /// 单独抽一个接口而不是把 <c>Create(Uri)</c> 塞进 <see cref="INetworkTransportFactory"/>，
    /// 是为了让「只支持单一协议」的自定义工厂不必实现一个它用不上的重载。
    /// <see cref="NetworkSession"/> 会做类型判断，实现本接口的工厂按地址选协议，否则回落到无参创建。
    /// </remarks>
    public interface IEndpointNetworkTransportFactory : INetworkTransportFactory
    {
        /// <summary>按目标地址创建传输实例。</summary>
        /// <param name="endpoint">目标地址，scheme 决定协议类型。</param>
        /// <returns>新实例。</returns>
        INetworkTransport Create(Uri endpoint);
    }

    /// <summary>
    /// 只返回同一个实例的工厂。仅用于「传输实例已确定」的场景，例如单元测试或人工注入。
    /// </summary>
    /// <remarks>
    /// 注意它**不支持重连**：<see cref="Create"/> 每次返回的都是同一个对象，
    /// 而该对象在断开后已经不可用，重连会连续失败。
    /// 正因如此，<see cref="NetworkSession"/> 的单实例构造函数会强制关闭自动重连。
    /// </remarks>
    public sealed class SingleTransportFactory : INetworkTransportFactory
    {
        /// <summary>被复用的唯一实例。</summary>
        private readonly INetworkTransport _transport;

        /// <summary>用给定实例创建工厂。</summary>
        /// <param name="transport">唯一实例，不得为 <c>null</c>。</param>
        /// <exception cref="ArgumentNullException"><paramref name="transport"/> 为 <c>null</c> 时抛出。</exception>
        public SingleTransportFactory(INetworkTransport transport)
            => _transport = transport ?? throw new ArgumentNullException(nameof(transport));

        /// <summary>返回同一个实例。</summary>
        /// <returns>构造时传入的实例。</returns>
        public INetworkTransport Create() => _transport;
    }

    /// <summary>创建 <see cref="TcpTransport"/> 的工厂，队列水位在工厂里配置好，之后每个连接都复用同一组参数。</summary>
    public sealed class TcpTransportFactory : INetworkTransportFactory
    {
        /// <summary>接收队列帧数上限。</summary>
        private readonly int _maxReceiveMessages;

        /// <summary>接收队列字节上限。</summary>
        private readonly long _maxReceiveBytes;

        /// <summary>创建 TCP 工厂。</summary>
        /// <param name="maxReceiveMessages">接收队列帧数上限。</param>
        /// <param name="maxReceiveBytes">接收队列字节上限。</param>
        /// <exception cref="ArgumentOutOfRangeException">任一上限不为正数时抛出。</exception>
        /// <remarks>
        /// 在工厂这一层就校验，而不是等到建 Transport 时：工厂通常在启动期构造，
        /// 配置写错能在启动日志里立刻看到，而不是等到第一次连接失败。
        /// </remarks>
        public TcpTransportFactory(
            int maxReceiveMessages = TcpTransport.DefaultMaxReceiveMessages,
            long maxReceiveBytes = TcpTransport.DefaultMaxReceiveBytes)
        {
            if (maxReceiveMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveMessages));
            if (maxReceiveBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveBytes));
            _maxReceiveMessages = maxReceiveMessages;
            _maxReceiveBytes = maxReceiveBytes;
        }

        /// <summary>创建新的 TCP 传输实例。</summary>
        /// <returns>新实例。</returns>
        public INetworkTransport Create() => new TcpTransport(_maxReceiveMessages, _maxReceiveBytes);
    }

    /// <summary>创建 <see cref="UdpTransport"/> 的工厂。</summary>
    public sealed class UdpTransportFactory : INetworkTransportFactory
    {
        /// <summary>接收队列帧数上限。</summary>
        private readonly int _maxReceiveMessages;

        /// <summary>接收队列字节上限。</summary>
        private readonly long _maxReceiveBytes;

        /// <summary>单个数据报上限。</summary>
        private readonly int _maxDatagramSize;

        /// <summary>创建 UDP 工厂。</summary>
        /// <param name="maxReceiveMessages">接收队列帧数上限。</param>
        /// <param name="maxReceiveBytes">接收队列字节上限。</param>
        /// <param name="maxDatagramSize">单个数据报上限，不得超过 65507。</param>
        /// <exception cref="ArgumentOutOfRangeException">任一参数越界时抛出。</exception>
        public UdpTransportFactory(
            int maxReceiveMessages = UdpTransport.DefaultMaxReceiveMessages,
            long maxReceiveBytes = UdpTransport.DefaultMaxReceiveBytes,
            int maxDatagramSize = UdpTransport.DefaultMaxDatagramSize)
        {
            if (maxReceiveMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveMessages));
            if (maxReceiveBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveBytes));
            if (maxDatagramSize <= 0 || maxDatagramSize > UdpTransport.DefaultMaxDatagramSize)
                throw new ArgumentOutOfRangeException(nameof(maxDatagramSize));
            _maxReceiveMessages = maxReceiveMessages;
            _maxReceiveBytes = maxReceiveBytes;
            _maxDatagramSize = maxDatagramSize;
        }

        /// <summary>创建新的 UDP 传输实例。</summary>
        /// <returns>新实例。</returns>
        public INetworkTransport Create() => new UdpTransport(_maxReceiveMessages, _maxReceiveBytes, _maxDatagramSize);
    }

    /// <summary>创建 <see cref="WebSocketTransport"/> 的工厂。</summary>
    /// <remarks>
    /// 在 WebGL 平台上 <see cref="WebSocketTransport"/> 是一个「调用即抛」的替身，
    /// 本工厂仍然返回它，因此错误会在连接时以 <see cref="PlatformNotSupportedException"/> 暴露。
    /// </remarks>
    public sealed class WebSocketTransportFactory : INetworkTransportFactory
    {
        /// <summary>接收队列帧数上限。</summary>
        private readonly int _maxReceiveMessages;

        /// <summary>接收队列字节上限。</summary>
        private readonly long _maxReceiveBytes;

        /// <summary>单帧上限。</summary>
        private readonly int _maxFrameSize;

        /// <summary>WebSocket 协议级 ping 间隔。</summary>
        private readonly TimeSpan _keepAliveInterval;

        /// <summary>子协议名。</summary>
        private readonly string? _subProtocol;

        /// <summary>创建 WebSocket 工厂。</summary>
        /// <param name="maxReceiveMessages">接收队列帧数上限。</param>
        /// <param name="maxReceiveBytes">接收队列字节上限。</param>
        /// <param name="maxFrameSize">单帧上限。</param>
        /// <param name="keepAliveInterval">协议级 ping 间隔；<c>default</c> 表示用库默认值。</param>
        /// <param name="subProtocol">子协议名。</param>
        /// <exception cref="ArgumentOutOfRangeException">任一参数越界时抛出。</exception>
        public WebSocketTransportFactory(
            int maxReceiveMessages = WebSocketTransport.DefaultMaxReceiveMessages,
            long maxReceiveBytes = WebSocketTransport.DefaultMaxReceiveBytes,
            int maxFrameSize = WebSocketTransport.DefaultMaxFrameSize,
            TimeSpan keepAliveInterval = default,
            string? subProtocol = null)
        {
            if (maxReceiveMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveMessages));
            if (maxReceiveBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxReceiveBytes));
            if (maxFrameSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxFrameSize));

            // 允许 0（default）与无限，拒绝其余负值。与 WebSocketTransport 的校验保持一致，
            // 避免「工厂放过了、建实例时才炸」这种延后失败。
            if (keepAliveInterval < TimeSpan.Zero && keepAliveInterval != Timeout.InfiniteTimeSpan)
                throw new ArgumentOutOfRangeException(nameof(keepAliveInterval));
            _maxReceiveMessages = maxReceiveMessages;
            _maxReceiveBytes = maxReceiveBytes;
            _maxFrameSize = maxFrameSize;
            _keepAliveInterval = keepAliveInterval;
            _subProtocol = subProtocol;
        }

        /// <summary>创建新的 WebSocket 传输实例。</summary>
        /// <returns>新实例。</returns>
        public INetworkTransport Create() => new WebSocketTransport(
            _maxReceiveMessages, _maxReceiveBytes, _maxFrameSize, _keepAliveInterval, _subProtocol);
    }

    /// <summary>
    /// 组合工厂：按地址的 scheme 选择具体协议，是「一个 Session 支持多种协议」的标准做法。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 支持四种 scheme：<c>tcp</c>、<c>udp</c>、<c>ws</c>/<c>wss</c>、<c>loopback</c>。
    /// 这个设计的好处是：业务只需要换一个连接地址（例如把 <c>tcp://</c> 改成 <c>wss://</c>）
    /// 就能切换到另一种传输，而不需要改任何连接代码，也便于用 loopback 做本地联调。
    /// </para>
    /// <para>
    /// 各子工厂都可以被替换，便于注入自定义实现（例如带代理的 TCP、带压缩的 WebSocket）。
    /// </para>
    /// </remarks>
    public sealed class CompositeTransportFactory : IEndpointNetworkTransportFactory
    {
        /// <summary>TCP 子工厂。</summary>
        private readonly INetworkTransportFactory _tcpFactory;

        /// <summary>UDP 子工厂。</summary>
        private readonly INetworkTransportFactory _udpFactory;

        /// <summary>WebSocket 子工厂。</summary>
        private readonly INetworkTransportFactory _webSocketFactory;

        /// <summary>回环子工厂。</summary>
        private readonly INetworkTransportFactory _loopbackFactory;

        /// <summary>创建组合工厂。未传入的子工厂使用框架默认实现。</summary>
        /// <param name="tcpFactory">TCP 子工厂，为 <c>null</c> 时用 <see cref="TcpTransportFactory"/>。</param>
        /// <param name="udpFactory">UDP 子工厂，为 <c>null</c> 时用 <see cref="UdpTransportFactory"/>。</param>
        /// <param name="webSocketFactory">WebSocket 子工厂，为 <c>null</c> 时用 <see cref="WebSocketTransportFactory"/>。</param>
        /// <param name="loopbackFactory">回环子工厂，为 <c>null</c> 时用 <see cref="LoopbackTransportFactory"/>。</param>
        public CompositeTransportFactory(
            INetworkTransportFactory? tcpFactory = null,
            INetworkTransportFactory? udpFactory = null,
            INetworkTransportFactory? webSocketFactory = null,
            INetworkTransportFactory? loopbackFactory = null)
        {
            // 全部给默认值，保证即使用户只关心一种协议也能直接 new 出来用。
            _tcpFactory = tcpFactory ?? new TcpTransportFactory();
            _udpFactory = udpFactory ?? new UdpTransportFactory();
            _webSocketFactory = webSocketFactory ?? new WebSocketTransportFactory();
            _loopbackFactory = loopbackFactory ?? new LoopbackTransportFactory();
        }

        /// <summary>不支持无参创建：没有地址就无法决定用哪种协议。</summary>
        /// <returns>永不返回。</returns>
        /// <exception cref="InvalidOperationException">总是抛出。</exception>
        /// <remarks>
        /// 这里选择抛异常而不是「默认返回 TCP」：默认值会让「忘记传地址」的 bug
        /// 变成「连了 TCP 但连不上」的网络问题，排查成本高得多。
        /// </remarks>
        public INetworkTransport Create()
            => throw new InvalidOperationException("An endpoint is required to select a network transport.");

        /// <summary>按地址 scheme 创建对应协议的传输实例。</summary>
        /// <param name="endpoint">目标地址。</param>
        /// <returns>与 scheme 匹配的传输实例。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="endpoint"/> 为 <c>null</c> 时抛出。</exception>
        /// <exception cref="ArgumentException">scheme 不受支持时抛出。</exception>
        /// <remarks>
        /// 全部使用 OrdinalIgnoreCase 比较：URI scheme 本身不区分大小写，
        /// 若用序数比较，<c>TCP://host</c> 会被判为不支持，而这种写法在配置文件里很常见。
        /// </remarks>
        public INetworkTransport Create(Uri endpoint)
        {
            if (endpoint == null)
                throw new ArgumentNullException(nameof(endpoint));
            if (string.Equals(endpoint.Scheme, "tcp", StringComparison.OrdinalIgnoreCase))
                return _tcpFactory.Create();
            if (string.Equals(endpoint.Scheme, "udp", StringComparison.OrdinalIgnoreCase))
                return _udpFactory.Create();
            if (string.Equals(endpoint.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                || string.Equals(endpoint.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
                return _webSocketFactory.Create();
            if (string.Equals(endpoint.Scheme, "loopback", StringComparison.OrdinalIgnoreCase))
                return _loopbackFactory.Create();
            throw new ArgumentException($"Unsupported network endpoint scheme '{endpoint.Scheme}'.", nameof(endpoint));
        }
    }

    /// <summary>创建 <see cref="LoopbackTransport"/> 的工厂。用于本地联调与自动化测试。</summary>
    public sealed class LoopbackTransportFactory : INetworkTransportFactory
    {
        /// <summary>创建新的回环传输实例。</summary>
        /// <returns>新实例。</returns>
        public INetworkTransport Create() => new LoopbackTransport();
    }

    /// <summary>
    /// 会话选项：协议版本、编解码器、重连策略、超时与心跳参数。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 默认值是按「公网移动端」调过的：10 秒心跳、30 秒收包超时、15 秒连接超时、3 次重连。
    /// 内网环境可以把超时压短，弱网环境则应放宽，否则会出现「其实没断，但被误判为超时」的频繁重连。
    /// </para>
    /// <para>
    /// 注意本类型是可变对象，便于在容器里注册后由业务改字段。
    /// 但 <see cref="NetworkSession"/> 在构造时会调用 <see cref="CopyAndValidate"/> 做一次快照，
    /// 因此**创建会话之后再改这里不会生效**——这是一道有意的隔离：
    /// 否则运行期改协议版本会让收发两端口径不一致，是最难查的一类问题。
    /// </para>
    /// </remarks>
    public sealed class NetworkSessionOptions
    {
        /// <summary>默认协议版本。</summary>
        public const int DefaultProtocolVersion = 1;

        /// <summary>协议版本。会写入每个出站帧的帧头，并用于校验入站帧。</summary>
        public int ProtocolVersion { get; set; } = DefaultProtocolVersion;

        /// <summary>自定义编解码器。为 <c>null</c> 时使用 <see cref="BuiltInNetworkMessageCodec"/>。</summary>
        public INetworkMessageCodec? MessageCodec { get; set; }

        /// <summary>连接意外断开时是否自动重连。注意「首次连接失败」永远不会重连。</summary>
        public bool AutoReconnect { get; set; } = true;

        /// <summary>最大重连尝试次数。为 0 等同于关闭重连。</summary>
        public int MaxReconnectAttempts { get; set; } = 3;

        /// <summary>首次重连的退避基准时长，之后按 2 的幂递增，上限 30 秒。</summary>
        public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>单次连接（含重连）的超时。<see cref="Timeout.InfiniteTimeSpan"/> 表示不设超时。</summary>
        public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>多长时间没收到任何完整帧就判定连接已死。<see cref="Timeout.InfiniteTimeSpan"/> 表示不检测。</summary>
        /// <remarks>
        /// 这个值是「心跳间隔 + 允许的抖动」。若设得比心跳间隔还小，
        /// 会在两次心跳之间就被判超时，导致连接反复断开重连。默认 30 秒 = 3 个心跳周期。
        /// </remarks>
        public TimeSpan ReceiveTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>心跳发送间隔。<see cref="Timeout.InfiniteTimeSpan"/> 表示不主动发心跳。</summary>
        public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>心跳帧使用的消息 Id。</summary>
        public int HeartbeatMessageId { get; set; }

        /// <summary>复制并校验选项。返回的是一份独立快照。</summary>
        /// <returns>校验通过的新选项实例。</returns>
        /// <exception cref="ArgumentOutOfRangeException">任一字段非法时抛出。</exception>
        /// <remarks>
        /// 之所以「复制」而不是「校验后继续用原对象」：
        /// 原对象可能仍被业务持有并继续修改，若直接引用，一次运行期的赋值就能改变已连接会话的行为。
        /// 复制一次的成本只在创建会话时发生，代价可以忽略。
        /// </remarks>
        internal NetworkSessionOptions CopyAndValidate()
        {
            // 协议版本必须是正数：0 在解码头里被视为「未填写」，会让出站帧被对端拒绝。
            if (ProtocolVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(ProtocolVersion));

            // 允许 0（表示关闭重连），但不允许负数——负数会让重连循环的循环条件直接失效，
            // 表现为「配了重连却从没重连过」。
            if (MaxReconnectAttempts < 0)
                throw new ArgumentOutOfRangeException(nameof(MaxReconnectAttempts));

            // 负延迟会让 Task.Delay 立即返回，等于把退避变成忙等。
            if (ReconnectDelay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ReconnectDelay));
            if (!IsPositiveOrInfinite(ConnectTimeout))
                throw new ArgumentOutOfRangeException(nameof(ConnectTimeout));
            if (!IsPositiveOrInfinite(ReceiveTimeout))
                throw new ArgumentOutOfRangeException(nameof(ReceiveTimeout));
            if (!IsPositiveOrInfinite(HeartbeatInterval))
                throw new ArgumentOutOfRangeException(nameof(HeartbeatInterval));

            // 逐字段复制而不是 MemberwiseClone：这是显式白名单，
            // 将来新增字段若忘了加进来，编译期不会报错但行为会变成「新字段永远用默认值」——
            // 所以新增字段时务必同步修改这里。
            return new NetworkSessionOptions
            {
                ProtocolVersion = ProtocolVersion,
                MessageCodec = MessageCodec,
                AutoReconnect = AutoReconnect,
                MaxReconnectAttempts = MaxReconnectAttempts,
                ReconnectDelay = ReconnectDelay,
                ConnectTimeout = ConnectTimeout,
                ReceiveTimeout = ReceiveTimeout,
                HeartbeatInterval = HeartbeatInterval,
                HeartbeatMessageId = HeartbeatMessageId
            };
        }

        /// <summary>判断时间跨度是「正数」还是「无限」。</summary>
        /// <param name="value">待判断的值。</param>
        /// <returns>为正数或等于 <see cref="Timeout.InfiniteTimeSpan"/> 时返回 <c>true</c>。</returns>
        /// <remarks>
        /// 允许无限是因为「不做超时检测」是合法配置（例如需要长时间挂机的场景）。
        /// 注意 <see cref="Timeout.InfiniteTimeSpan"/> 是 -1 毫秒，本身是个负数，
        /// 所以不能简单地用 <c>&gt; TimeSpan.Zero</c> 判断。
        /// </remarks>
        private static bool IsPositiveOrInfinite(TimeSpan value)
            => value == Timeout.InfiniteTimeSpan || value > TimeSpan.Zero;
    }
}
