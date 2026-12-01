#nullable enable

using System;
using System.Buffers.Binary;
using System.IO;

namespace Frame.Net
{
    /// <summary>帧标志位。多个标志可以同时置位，用于描述同一帧的多种属性。</summary>
    /// <remarks>
    /// 用 <see cref="FlagsAttribute"/> 声明是因为它是位域，不是互斥枚举。
    /// 底层类型定为 <c>ushort</c> 而非 <c>int</c>：帧头里只预留了 2 字节给标志位，
    /// 如果用 int，编码时就必须做范围检查，而用 ushort 可以在类型层面消除这类错误。
    /// </remarks>
    [Flags]
    public enum NetworkMessageFlags : ushort
    {
        /// <summary>无任何标志的普通帧。</summary>
        None = 0,

        /// <summary>心跳帧。置位后 <see cref="NetworkMessageHeader.Kind"/> 会返回 Heartbeat。</summary>
        Heartbeat = 1 << 0,

        /// <summary>请求帧。配合 <see cref="NetworkMessageHeader.CorrelationId"/> 做请求响应配对。</summary>
        Request = 1 << 1,

        /// <summary>响应帧。其 CorrelationId 应回填对应请求帧的值。</summary>
        Response = 1 << 2,

        /// <summary>错误响应。业务层见到此位应跳过正常解析，直接读错误码。</summary>
        Error = 1 << 3,

        /// <summary>消息体已压缩。框架只透传该标志，不负责解压——解压策略属于业务 Codec。</summary>
        Compressed = 1 << 4,

        /// <summary>消息体已加密。同样只透传标志，加解密由自定义 Codec 完成。</summary>
        Encrypted = 1 << 5
    }

    /// <summary>消息类型。与 <see cref="NetworkMessageFlags.Heartbeat"/> 冗余，但提供了更直白的读法。</summary>
    /// <remarks>
    /// 这是「派生视图」而非独立字段：解码后不会单独存一份，而是由标志位实时计算。
    /// 好处是两者永不可能不一致。
    /// </remarks>
    public enum NetworkMessageKind : byte
    {
        /// <summary>普通业务消息。</summary>
        Normal = 0,

        /// <summary>心跳消息。接收方只刷新存活时间，不投递给业务。</summary>
        Heartbeat = 1
    }

    /// <summary>
    /// 网络帧头。固定 32 字节，采用**大端序**，可作为值类型自由复制。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 字节布局（偏移单位为字节）：
    /// </para>
    /// <code>
    /// 0  .. 3   魔数 MagicValue (UInt32)
    /// 4  .. 5   协议版本 ProtocolVersion (UInt16)
    /// 6  .. 7   帧头长度 HeaderLength (UInt16)
    /// 8  .. 11  整帧长度 TotalLength (Int32)
    /// 12 .. 15  消息 Id MessageId (Int32)
    /// 16 .. 19  序号 Sequence (UInt32)
    /// 20 .. 21  标志位 Flags (UInt16)
    /// 22 .. 23  保留字段，恒为 0
    /// 24 .. 31  关联 Id CorrelationId (Int64)
    /// </code>
    /// <para>
    /// 为什么用大端：网络序即大端，抓包工具、Wireshark 以及绝大多数服务端语言默认按网络序读写，
    /// 跨端联调时不需要任何额外说明。代价是 x86 上多几次字节交换，可忽略。
    /// </para>
    /// <para>
    /// 为什么自带 TotalLength：流式传输（TCP）需要在帧头里再放一次长度，
    /// 这样接收方既能靠传输层的长度前缀拆包，又能靠帧头做一次独立的一致性交叉校验，
    /// 任一处写错都能被立刻发现，而不是把错误数据喂给业务。
    /// </para>
    /// <para>
    /// HeaderLength 与 TotalLength 分开存，是为将来支持「扩展帧头」留位置：
    /// 自定义 Codec 可以在 32 字节之后追加字段，并把 HeaderLength 写成更大的值。
    /// 此时 <see cref="Encode"/> 与 <see cref="WriteTo"/> 会拒绝工作（它们只会写 32 字节），
    /// 必须走按字节原样搬运的路径。
    /// </para>
    /// </remarks>
    public readonly struct NetworkMessageHeader : IEquatable<NetworkMessageHeader>
    {
        /// <summary>内置帧头的固定长度，32 字节。</summary>
        public const int Size = 32;

        /// <summary>帧头魔数。按大端写入后内存中的字节依次为 <c>0x46 0x47 0x4E 0x46</c>，即 ASCII 的 "FGNF"。</summary>
        /// <remarks>
        /// 选成可读字符是刻意的：抓包时一眼就能认出这是本框架的帧；
        /// 同时魔数能挡掉「连到了错误的端口」这类事故——例如误连到 HTTP 服务，
        /// 收到的第一个 4 字节必然对不上，直接判定为协议错误并断开。
        /// </remarks>
        public const uint MagicValue = 0x46474E46;

        /// <summary>构造一个标准的 32 字节帧头。</summary>
        /// <param name="protocolVersion">协议版本，必须落在 <c>1..65535</c>。</param>
        /// <param name="messageId">消息 Id，用于路由。</param>
        /// <param name="flags">标志位。</param>
        /// <param name="sequence">发送序号，0 表示不使用序号。</param>
        /// <param name="correlationId">请求响应关联 Id，0 表示不参与配对。</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="protocolVersion"/> 不在 UInt16 正数范围内时抛出。</exception>
        /// <remarks>
        /// 这里把 <see cref="TotalLength"/> 直接设成 32，只表示「单独一个帧头」，
        /// 真实的总长度要等 <see cref="NetworkProtocol.Encode(NetworkMessageHeader, ReadOnlySpan{byte})"/> 拼上消息体后再回填。
        /// 这一点很容易踩坑：直接把这个帧头发出去，对端会认为这是一条空消息。
        /// </remarks>
        public NetworkMessageHeader(
            int protocolVersion,
            int messageId,
            NetworkMessageFlags flags,
            uint sequence = 0,
            long correlationId = 0)
        {
            // 版本号要写进 UInt16 字段，所以必须在这里挡住越界值。
            // 之所以不截断而是抛异常：版本号被截断会导致两端「以为版本一致但实际不同」，
            // 这类问题在联调现场极难定位，不如在构造时就炸掉。
            if (protocolVersion <= 0 || protocolVersion > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(protocolVersion), "Protocol version must fit in a positive UInt16.");
            ProtocolVersion = protocolVersion;
            MessageId = messageId;
            Flags = flags;
            Sequence = sequence;
            CorrelationId = correlationId;
            HeaderLength = Size;
            TotalLength = Size;
        }

        /// <summary>内部构造：允许指定任意帧头长度与整帧长度，仅供解码路径使用。</summary>
        /// <param name="protocolVersion">协议版本，已由调用方校验。</param>
        /// <param name="messageId">消息 Id。</param>
        /// <param name="flags">标志位。</param>
        /// <param name="sequence">发送序号。</param>
        /// <param name="correlationId">关联 Id。</param>
        /// <param name="headerLength">帧头实际长度，可能大于 32（扩展帧头）。</param>
        /// <param name="totalLength">整帧长度，来自帧头原始字节。</param>
        /// <remarks>
        /// 之所以要一个可以绕过版本校验的私有重载，是因为解码时版本已由 <see cref="TryDecode"/> 校验过，
        /// 再走公开构造会重复校验并多做一次分配。
        /// 更重要的是它允许 <paramref name="headerLength"/> 不等于 32，
        /// 从而让解码侧能如实反映「对端用了扩展帧头」这件事。
        /// </remarks>
        private NetworkMessageHeader(
            int protocolVersion,
            int messageId,
            NetworkMessageFlags flags,
            uint sequence,
            long correlationId,
            int headerLength,
            int totalLength)
        {
            ProtocolVersion = protocolVersion;
            MessageId = messageId;
            Flags = flags;
            Sequence = sequence;
            CorrelationId = correlationId;
            HeaderLength = headerLength;
            TotalLength = totalLength;
        }

        /// <summary>协议版本。</summary>
        public int ProtocolVersion { get; }

        /// <summary>消息 Id。</summary>
        public int MessageId { get; }

        /// <summary>标志位。</summary>
        public NetworkMessageFlags Flags { get; }

        /// <summary>发送序号。</summary>
        public uint Sequence { get; }

        /// <summary>请求响应关联 Id。</summary>
        public long CorrelationId { get; }

        /// <summary>帧头实际长度。内置协议恒为 32。</summary>
        public int HeaderLength { get; }

        /// <summary>整帧长度（帧头 + 消息体）。由编码或解码路径填充。</summary>
        public int TotalLength { get; }

        /// <summary>由标志位推导出的消息类型。</summary>
        /// <remarks>
        /// 用计算属性而不是字段，保证与 <see cref="Flags"/> 不会出现「标志说心跳、类型说普通」的矛盾状态。
        /// </remarks>
        public NetworkMessageKind Kind => (Flags & NetworkMessageFlags.Heartbeat) != 0
            ? NetworkMessageKind.Heartbeat
            : NetworkMessageKind.Normal;

        /// <summary>把帧头编码成 32 字节数组。</summary>
        /// <returns>新分配的帧头字节数组。</returns>
        /// <exception cref="InvalidOperationException">帧头长度不是 32（即扩展帧头）时抛出。</exception>
        /// <remarks>
        /// 扩展帧头的完整字节只存在于原始帧里，本结构体并不保存那部分内容，
        /// 所以重新编码必然丢数据。这里选择抛异常而不是静默截断，
        /// 避免「发出去的帧头少了扩展字段」这种只能靠对端报错才发现的问题。
        /// </remarks>
        public byte[] Encode()
        {
            if (HeaderLength != Size)
                throw new InvalidOperationException("Only the built-in header can be re-encoded without its extension bytes.");
            var header = new byte[Size];
            WriteTo(header);
            return header;
        }

        /// <summary>把帧头写入目标缓冲区的前 32 字节。</summary>
        /// <param name="destination">目标缓冲区，长度至少 32 字节。</param>
        /// <exception cref="ArgumentException"><paramref name="destination"/> 长度不足 32 字节时抛出。</exception>
        /// <exception cref="InvalidOperationException">帧头长度不是 32 时抛出。</exception>
        /// <remarks>
        /// 每个字段都显式使用 BigEndian 写入方法，不依赖运行平台的字节序。
        /// 这在 ARM 与 x86 混合部署（例如移动端连 Linux 服务器）时是硬性要求。
        /// </remarks>
        public void WriteTo(Span<byte> destination)
        {
            if (destination.Length < Size)
                throw new ArgumentException("The destination is shorter than the network header.", nameof(destination));
            if (HeaderLength != Size)
                throw new InvalidOperationException("Only the built-in header can be written without its extension bytes.");

            // 逐字段按上表偏移写入。用常量切片而不是游标累加，是为了让偏移与协议文档一一对应，
            // 后续改字段时不会因为前面某个字段变长而整体错位。
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(0, 4), MagicValue);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(4, 2), (ushort)ProtocolVersion);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(6, 2), (ushort)HeaderLength);
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), (uint)TotalLength);
            BinaryPrimitives.WriteInt32BigEndian(destination.Slice(12, 4), MessageId);
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(16, 4), Sequence);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(20, 2), (ushort)Flags);

            // 保留位写 0：将来若要加新字段，可以启用这里而不改变 HeaderLength，
            // 老客户端读到未知值时至少能保证字段对齐。
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(22, 2), 0);
            BinaryPrimitives.WriteInt64BigEndian(destination.Slice(24, 8), CorrelationId);
        }

        /// <summary>尝试从字节中解析帧头。失败不抛异常，而是通过返回值与 <paramref name="error"/> 报告原因。</summary>
        /// <param name="header">帧头字节，长度应恰好等于帧头声明长度。</param>
        /// <param name="message">解析成功时输出帧头；失败时为 <c>default</c>。</param>
        /// <param name="error">失败原因；成功时为 <c>null</c>。</param>
        /// <returns>解析成功返回 <c>true</c>。</returns>
        /// <remarks>
        /// 用 Try 模式而不是抛异常，是因为这段代码在接收热路径上：
        /// 一旦对端持续发坏包，异常驱动的解析会拖垮 CPU 并刷满日志。
        /// </remarks>
        public static bool TryDecode(ReadOnlySpan<byte> header, out NetworkMessageHeader message, out Exception? error)
        {
            // 连帧头都凑不齐，说明调用方切片的边界就错了，直接拒绝。
            if (header.Length < Size)
            {
                message = default;
                error = new InvalidDataException("A network header is shorter than the built-in header.");
                return false;
            }

            // 魔数校验放在最前面：它的失败概率最高（连错端口、接到非本协议数据），
            // 提前返回能省掉后续所有读取。
            var magic = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(0, 4));
            if (magic != MagicValue)
            {
                message = default;
                error = new InvalidDataException($"Invalid network header magic: 0x{magic:X8}.");
                return false;
            }

            // 版本 0 是非法值，把它当作坏包处理，而不是「兼容旧版本」。
            var protocolVersion = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(4, 2));
            if (protocolVersion == 0)
            {
                message = default;
                error = new InvalidDataException("Network protocol version must be positive.");
                return false;
            }

            // 关键校验：帧头里声明的长度必须与实际传入的长度一致。
            // 少了这条，扩展帧头与内置帧头就无法区分，解码器可能只读了前 32 字节却以为读完了整个头。
            var headerLength = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(6, 2));
            if (headerLength != header.Length)
            {
                message = default;
                error = new InvalidDataException("The network header length does not match the supplied header.");
                return false;
            }

            // 整帧长度不能小于帧头长度，否则「消息体长度为负」，后续任何切片都会越界。
            var totalLength = BinaryPrimitives.ReadInt32BigEndian(header.Slice(8, 4));
            if (totalLength < headerLength)
            {
                message = default;
                error = new InvalidDataException("The network frame length is shorter than its header.");
                return false;
            }

            // 注意字段读取顺序与写入顺序一致（12 → 20 → 16 → 24），
            // 只是因为参数顺序按语义排列，与内存偏移无关；偏移始终写死在 Slice 参数里。
            message = new NetworkMessageHeader(
                protocolVersion,
                BinaryPrimitives.ReadInt32BigEndian(header.Slice(12, 4)),
                (NetworkMessageFlags)BinaryPrimitives.ReadUInt16BigEndian(header.Slice(20, 2)),
                BinaryPrimitives.ReadUInt32BigEndian(header.Slice(16, 4)),
                BinaryPrimitives.ReadInt64BigEndian(header.Slice(24, 8)),
                headerLength,
                totalLength);
            error = null;
            return true;
        }

        /// <summary>逐字段比较。不使用默认的结构体比较，因为本结构体包含自动属性（值类型字段），语义上应该按值相等。</summary>
        /// <param name="other">另一个帧头。</param>
        /// <returns>所有协议字段都相同时返回 <c>true</c>。</returns>
        public bool Equals(NetworkMessageHeader other)
            => ProtocolVersion == other.ProtocolVersion
                && MessageId == other.MessageId
                && Flags == other.Flags
                && Sequence == other.Sequence
                && CorrelationId == other.CorrelationId
                && HeaderLength == other.HeaderLength
                && TotalLength == other.TotalLength;

        /// <summary>装箱比较。仅在字典、集合等场景使用，热路径应调用强类型重载以避免装箱。</summary>
        /// <param name="obj">待比较对象。</param>
        /// <returns>类型与值都相同时返回 <c>true</c>。</returns>
        public override bool Equals(object? obj) => obj is NetworkMessageHeader other && Equals(other);

        /// <summary>组合所有协议字段的哈希值。</summary>
        /// <returns>与 <see cref="Equals(NetworkMessageHeader)"/> 保持一致的哈希码。</returns>
        /// <remarks>
        /// 用 <see cref="HashCode.Combine{T1, T2, T3, T4, T5, T6, T7}(T1, T2, T3, T4, T5, T6, T7)"/> 而不是手写异或，
        /// 因为异或在字段值对称时会退化（例如两组字段互相交换后哈希相同），加剧哈希冲突。
        /// </remarks>
        public override int GetHashCode() => HashCode.Combine(
            ProtocolVersion, MessageId, Flags, Sequence, CorrelationId, HeaderLength, TotalLength);
    }

    /// <summary>
    /// 解码后的协议消息：原始帧头字节 + 消息体 + 各元数据字段。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="NetworkMessageReceived"/> 的区别在于：本类型是「编解码层的产物」，
    /// 保留 <see cref="Header"/> 这个结构化帧头（解码路径会有值）；
    /// 而事件类型是「给业务看的」，额外做了字段扁平化。
    /// 两者都持有原始字节数组引用，不做复制，因此都只在本次事件分发期间有效。
    /// </remarks>
    public readonly struct NetworkProtocolMessage
    {
        /// <summary>按「版本 + 消息 Id + 类型」构造，帧头字节自动生成。</summary>
        /// <param name="protocolVersion">协议版本。</param>
        /// <param name="messageId">消息 Id。</param>
        /// <param name="kind">消息类型。</param>
        /// <param name="payload">消息体，<c>null</c> 会被替换成空数组。</param>
        /// <exception cref="ArgumentOutOfRangeException">协议版本非法时抛出。</exception>
        /// <remarks>
        /// 构造函数里就调用 <c>Encode()</c> 生成帧头字节，而不是延迟到发送时再生成：
        /// 这样对象一旦构造完成就是「自洽可发送」的，不会在发送线程上再做一次可能失败的操作。
        /// </remarks>
        public NetworkProtocolMessage(
            int protocolVersion,
            int messageId,
            NetworkMessageKind kind,
            byte[] payload)
            : this(
                new NetworkMessageHeader(
                    protocolVersion,
                    messageId,
                    kind == NetworkMessageKind.Heartbeat ? NetworkMessageFlags.Heartbeat : NetworkMessageFlags.None).Encode(),
                payload ?? Array.Empty<byte>(),
                protocolVersion,
                messageId,
                kind,
                kind == NetworkMessageKind.Heartbeat ? NetworkMessageFlags.Heartbeat : NetworkMessageFlags.None,
                0,
                0)
        { }

        /// <summary>全字段构造，主要用于解码路径。</summary>
        /// <param name="header">原始帧头字节，不得为 <c>null</c>。</param>
        /// <param name="payload">消息体，不得为 <c>null</c>。</param>
        /// <param name="protocolVersion">协议版本。</param>
        /// <param name="messageId">消息 Id。</param>
        /// <param name="kind">消息类型。</param>
        /// <param name="flags">标志位。</param>
        /// <param name="sequence">序号。</param>
        /// <param name="correlationId">关联 Id。</param>
        /// <param name="parsedHeader">已解析的帧头结构；仅在解码路径传入，手工构造时为 <c>null</c>。</param>
        /// <exception cref="ArgumentNullException"><paramref name="header"/> 或 <paramref name="payload"/> 为 <c>null</c> 时抛出。</exception>
        public NetworkProtocolMessage(
            byte[] header,
            byte[] payload,
            int protocolVersion,
            int messageId,
            NetworkMessageKind kind,
            NetworkMessageFlags flags,
            uint sequence,
            long correlationId,
            NetworkMessageHeader? parsedHeader = null)
        {
            HeaderBytes = header ?? throw new ArgumentNullException(nameof(header));
            Payload = payload ?? throw new ArgumentNullException(nameof(payload));
            ProtocolVersion = protocolVersion;
            MessageId = messageId;
            Kind = kind;
            Flags = flags;
            Sequence = sequence;
            CorrelationId = correlationId;

            // parsedHeader 为 null 表示这是手工构造的消息，帧头结构可以按字节长度反推；
            // 非 null 时则携带了扩展帧头的真实长度等解码信息，不能覆盖。
            Header = parsedHeader;

            // 用两段长度相加而不是读帧头的 TotalLength：
            // 手工构造的路径没有可读的 TotalLength，统一由实际字节数推导更可靠。
            TotalLength = HeaderBytes.Length + Payload.Length;
        }

        /// <summary>原始帧头字节，长度等于 <see cref="NetworkMessageHeader.HeaderLength"/>。</summary>
        public byte[] HeaderBytes { get; }

        /// <summary>消息体字节。</summary>
        public byte[] Payload { get; }

        /// <summary>消息体的别名，便于业务代码按 body 命名读取。</summary>
        public byte[] Body => Payload;

        /// <summary>协议版本。</summary>
        public int ProtocolVersion { get; }

        /// <summary>消息 Id。</summary>
        public int MessageId { get; }

        /// <summary>消息类型。</summary>
        public NetworkMessageKind Kind { get; }

        /// <summary>标志位。</summary>
        public NetworkMessageFlags Flags { get; }

        /// <summary>发送序号。</summary>
        public uint Sequence { get; }

        /// <summary>请求响应关联 Id。</summary>
        public long CorrelationId { get; }

        /// <summary>已解析的帧头结构；手工构造的消息此值为 <c>null</c>。</summary>
        public NetworkMessageHeader? Header { get; }

        /// <summary>整帧字节数（帧头 + 消息体）。</summary>
        public int TotalLength { get; }
    }

    /// <summary>
    /// 内置协议的编码/解码入口，集中定义帧格式常量与全部帧操作方法。
    /// </summary>
    /// <remarks>
    /// 全部是静态无状态方法，可在任意线程并发调用。
    /// 方法分为两类：<c>Encode</c> 负责「拼帧」，<c>Decode</c> 负责「拆帧」并做严格自校验。
    /// 解码侧一律选择「宁可报错也不猜」，因为一次误解析往往表现为业务层的诡异数据错误，
    /// 比直接断开连接难查得多。
    /// </remarks>
    public static class NetworkProtocol
    {
        /// <summary>单帧最大字节数，1 MB。</summary>
        /// <remarks>
        /// 取 1 MB 是一个折中：足够容纳绝大多数游戏消息（含批量同步、配置文件下发），
        /// 又不至于让一个坏长度字段导致 2 GB 级别的分配。
        /// 如果业务确实需要传更大的数据，应当分片传输，而不是抬高这个上限——
        /// 单帧越大，粘包/拆包的内存峰值与重传成本越高。
        /// </remarks>
        public const int MaxFrameSize = 1024 * 1024;

        /// <summary>帧头长度，与 <see cref="NetworkMessageHeader.Size"/> 保持一致。</summary>
        public const int HeaderSize = NetworkMessageHeader.Size;

        /// <summary>单帧允许的最大消息体长度（等于总上限减去帧头）。</summary>
        public const int MaxPayloadSize = MaxFrameSize - HeaderSize;

        /// <summary>按「版本 + 消息 Id + 类型」编码一个帧。</summary>
        /// <param name="protocolVersion">协议版本。</param>
        /// <param name="messageId">消息 Id。</param>
        /// <param name="kind">消息类型。</param>
        /// <param name="payload">消息体，默认空。</param>
        /// <returns>完整帧字节。</returns>
        /// <exception cref="ArgumentOutOfRangeException">消息类型非法，或消息体超出上限时抛出。</exception>
        /// <remarks>
        /// 这里的显式类型检查看起来多余（枚举只有两个值），但 <c>(NetworkMessageKind)99</c> 这种写法是合法的，
        /// 而 99 编码进标志位后对端只会看到「无标志的普通消息」，语义被悄悄篡改。
        /// </remarks>
        public static byte[] Encode(
            int protocolVersion,
            int messageId,
            NetworkMessageKind kind,
            ReadOnlySpan<byte> payload = default)
        {
            if (kind != NetworkMessageKind.Normal && kind != NetworkMessageKind.Heartbeat)
                throw new ArgumentOutOfRangeException(nameof(kind));
            var flags = kind == NetworkMessageKind.Heartbeat ? NetworkMessageFlags.Heartbeat : NetworkMessageFlags.None;
            return Encode(new NetworkMessageHeader(protocolVersion, messageId, flags), payload);
        }

        /// <summary>编码一个心跳帧（消息体为空）。</summary>
        /// <param name="protocolVersion">协议版本。</param>
        /// <param name="messageId">心跳使用的消息 Id，默认 0。</param>
        /// <returns>完整心跳帧。</returns>
        public static byte[] EncodeHeartbeat(int protocolVersion, int messageId = 0)
            => Encode(protocolVersion, messageId, NetworkMessageKind.Heartbeat);

        /// <summary>用结构化帧头编码一个完整帧。</summary>
        /// <param name="header">帧头。</param>
        /// <param name="payload">消息体，默认空。</param>
        /// <returns>完整帧字节。</returns>
        /// <exception cref="ArgumentOutOfRangeException">消息体超出 <see cref="MaxPayloadSize"/> 时抛出。</exception>
        /// <exception cref="InvalidOperationException">帧头是扩展帧头（长度不为 32）时抛出。</exception>
        /// <remarks>
        /// 关键点：<see cref="NetworkMessageHeader.WriteTo"/> 写进去的 TotalLength 是构造时的值 32，
        /// 必须在拼上消息体之后**回填**真实长度（下面第 8 字节起的 4 字节）。
        /// 漏掉这一步，对端会按 32 字节的长度去解析一个 1 KB 的帧，进而触发长度校验失败并断线。
        /// </remarks>
        public static byte[] Encode(NetworkMessageHeader header, ReadOnlySpan<byte> payload = default)
        {
            if (payload.Length > MaxPayloadSize)
                throw new ArgumentOutOfRangeException(nameof(payload), $"Frames cannot exceed {MaxFrameSize} bytes.");

            var frame = new byte[HeaderSize + payload.Length];
            header.WriteTo(frame);

            // 回填整帧长度。偏移 8..11 与协议表一致，大端写入。
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8, 4), frame.Length);
            payload.CopyTo(frame.AsSpan(HeaderSize));
            return frame;
        }

        /// <summary>用「原始帧头字节」编码一个完整帧，支持扩展帧头。</summary>
        /// <param name="header">原始帧头字节，长度必须在 32 到 <see cref="MaxFrameSize"/> 之间且魔数合法。</param>
        /// <param name="payload">消息体。</param>
        /// <returns>完整帧字节。</returns>
        /// <exception cref="ArgumentException">帧头长度非法时抛出。</exception>
        /// <exception cref="InvalidDataException">帧头内容（魔数/版本/自洽性）非法时抛出。</exception>
        /// <exception cref="ArgumentOutOfRangeException">整帧超出上限时抛出。</exception>
        /// <remarks>
        /// 走这条路径时帧头字节是原样复制的，因此扩展字段不会丢失；
        /// 唯一被改写的是 TotalLength。这正是「先解码校验、再回填」两步都不能省的原因：
        /// 校验保证传进来的是一段合法帧头，回填保证长度字段与真实拼装结果一致。
        /// </remarks>
        public static byte[] Encode(ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload)
        {
            if (header.Length < HeaderSize || header.Length > MaxFrameSize)
                throw new ArgumentException("The network header has an invalid length.", nameof(header));

            // 复用帧头解码做校验，避免这里再写一遍魔数与长度检查（两处实现迟早会漂移）。
            if (!NetworkMessageHeader.TryDecode(header, out _, out var headerError))
                throw new InvalidDataException(headerError?.Message ?? "The network header is invalid.", headerError);

            // 上限判断用「MaxFrameSize - header.Length」而不是「header.Length + payload.Length > MaxFrameSize」，
            // 避免两个大整数相加时的溢出风险。
            if (payload.Length > MaxFrameSize - header.Length)
                throw new ArgumentOutOfRangeException(nameof(payload), $"Frames cannot exceed {MaxFrameSize} bytes.");

            var frame = new byte[header.Length + payload.Length];
            header.CopyTo(frame);
            payload.CopyTo(frame.AsSpan(header.Length));
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8, 4), frame.Length);
            return frame;
        }

        /// <summary>严格解码一个完整帧，任何不一致都抛异常。</summary>
        /// <param name="frame">完整帧字节，长度必须恰好等于帧头声明的总长度。</param>
        /// <param name="maxFrameSize">允许的最大帧长度，默认为 <see cref="MaxFrameSize"/>。</param>
        /// <returns>解码后的协议消息，帧头字节与消息体各自被复制成独立数组。</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxFrameSize"/> 小于帧头长度时抛出。</exception>
        /// <exception cref="InvalidDataException">帧太短、太长、帧头非法，或声明长度与实际长度不一致时抛出。</exception>
        /// <remarks>
        /// 本方法要求「传进来的就是完整一帧」。如果调用方只切片了部分数据，
        /// 会因为 <c>header.TotalLength != frame.Length</c> 而失败——
        /// 这条校验是拆包逻辑正确性的最后一道防线，务必保留。
        /// </remarks>
        public static NetworkProtocolMessage Decode(ReadOnlySpan<byte> frame, int maxFrameSize = MaxFrameSize)
        {
            if (maxFrameSize < HeaderSize)
                throw new ArgumentOutOfRangeException(nameof(maxFrameSize));
            if (frame.Length < HeaderSize)
                throw new InvalidDataException("A protocol frame is shorter than its header.");

            // 先拦上限再解析：否则一个伪造的总长度字段可能让后续逻辑按超大尺寸处理。
            if (frame.Length > maxFrameSize)
                throw new InvalidDataException($"A protocol frame cannot exceed {maxFrameSize} bytes.");

            // 先从固定偏移读出帧头长度，才能对「帧头部分」做切片交给 TryDecode。
            // 这里不能直接切前 32 字节，因为对端可能用了更长的扩展帧头。
            var headerLength = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(6, 2));
            if (headerLength < HeaderSize || headerLength > frame.Length)
                throw new InvalidDataException($"Invalid network header length: {headerLength}.");
            if (!NetworkMessageHeader.TryDecode(frame.Slice(0, headerLength), out var header, out var headerError))
                throw new InvalidDataException(headerError?.Message ?? "The network header is invalid.", headerError);

            // 与帧头声明的总长度交叉校验：任何一个长度字段写错都能在这里被拦下。
            if (header.TotalLength != frame.Length)
                throw new InvalidDataException("The network frame length does not match the header length.");

            // 两段都用 ToArray 复制，而不是返回原 span 的视图：
            // span 不能跨越 await，而这条消息会被投递到事件总线，生命周期远超当前调用栈。
            return new NetworkProtocolMessage(
                frame.Slice(0, headerLength).ToArray(),
                frame.Slice(headerLength).ToArray(),
                header.ProtocolVersion,
                header.MessageId,
                header.Kind,
                header.Flags,
                header.Sequence,
                header.CorrelationId,
                header);
        }

        /// <summary>尝试解码，使用默认帧上限。</summary>
        /// <param name="frame">完整帧字节。</param>
        /// <param name="message">成功时输出协议消息；失败时为 <c>default</c>。</param>
        /// <param name="error">失败原因；成功时为 <c>null</c>。</param>
        /// <returns>解码成功返回 <c>true</c>。</returns>
        public static bool TryDecode(ReadOnlySpan<byte> frame, out NetworkProtocolMessage message, out Exception? error)
            => TryDecode(frame, MaxFrameSize, out message, out error);

        /// <summary>尝试解码，可指定帧上限。</summary>
        /// <param name="frame">完整帧字节。</param>
        /// <param name="maxFrameSize">允许的最大帧长度。</param>
        /// <param name="message">成功时输出协议消息。</param>
        /// <param name="error">失败原因；成功时为 <c>null</c>。</param>
        /// <returns>解码成功返回 <c>true</c>。</returns>
        /// <remarks>
        /// 只捕获 <see cref="ArgumentException"/> 与 <see cref="InvalidDataException"/> 两类——
        /// 即「数据有问题」。其他异常（如 OOM）属于真正的故障，应当原样向上抛，不能被伪装成「帧非法」。
        /// 注意 <see cref="ArgumentOutOfRangeException"/> 派生自 <see cref="ArgumentException"/>，因此也在此列。
        /// </remarks>
        public static bool TryDecode(
            ReadOnlySpan<byte> frame,
            int maxFrameSize,
            out NetworkProtocolMessage message,
            out Exception? error)
        {
            try
            {
                message = Decode(frame, maxFrameSize);
                error = null;
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidDataException)
            {
                message = default;
                error = exception;
                return false;
            }
        }
    }
}
