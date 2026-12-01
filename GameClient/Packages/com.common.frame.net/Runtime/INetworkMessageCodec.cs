#nullable enable

using System;

namespace Frame.Net
{
    /// <summary>
    /// 消息编解码器抽象：负责把「业务载荷」包装成可发送的完整帧，以及把收到的帧还原成结构化消息。
    /// </summary>
    /// <remarks>
    /// 传输层（Transport）只认 <c>byte[]</c>，完全不关心帧内部的字节布局。
    /// 因此协议升级、加压缩、加签名、换序列化方案都只需替换 Codec，不必改动任何 Transport 实现。
    /// </remarks>
    /// <remarks>
    /// 实现必须是无状态的：同一个实例会被发送链路与接收链路并发调用。
    /// 不要在实现里缓存「当前正在解码的缓冲区」或「上一条消息的序号」之类的成员，
    /// 否则并发收发时会出现帧错位，而且问题只在压力测试下复现，排查成本极高。
    /// </remarks>
    public interface INetworkMessageCodec
    {
        /// <summary>单帧允许的最大字节数（含帧头）。</summary>
        /// <remarks>
        /// 上层会在分配内存之前先用它做一次拦截。
        /// 这样即使对端发来一个被篡改的超大长度字段，也不会引发大块内存分配。
        /// </remarks>
        int MaxFrameSize { get; }

        /// <summary>把帧头与消息体拼装成一个完整帧。</summary>
        /// <param name="header">帧头字节。约定为空表示「使用默认帧头」，非空则必须是一段合法的帧头。</param>
        /// <param name="body">消息体，即序列化后的业务数据。</param>
        /// <returns>可直接交给 Transport 发送的完整帧，长度不得超过 <see cref="MaxFrameSize"/>。</returns>
        byte[] Encode(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body);

        /// <summary>把收到的完整帧还原成结构化消息。</summary>
        /// <param name="frame">Transport 交上来的完整帧，其长度已由上层按 <see cref="MaxFrameSize"/> 校验过。</param>
        /// <returns>包含帧头字节、消息体与各类元数据（版本、消息 Id、序号、关联 Id）的消息对象。</returns>
        /// <exception cref="System.IO.InvalidDataException">帧头魔数错误、长度自相矛盾或版本非法时抛出。</exception>
        NetworkProtocolMessage Decode(ReadOnlySpan<byte> frame);

        /// <summary>构造一个心跳帧。</summary>
        /// <remarks>
        /// 心跳属于协议层语义而非业务消息，所以单独开一个口子，
        /// 让自定义 Codec 也能决定心跳长什么样（例如带上时间戳或签名）。
        /// 注意心跳帧只在传输层之间流动，不会作为业务事件抛给上层。
        /// </remarks>
        byte[] EncodeHeartbeat();
    }

    /// <summary>
    /// 框架内置的编解码器，直接复用 <see cref="NetworkProtocol"/> 的 32 字节大端帧头。
    /// </summary>
    /// <remarks>
    /// 这是绝大多数情况下的默认选择：帧格式由框架定义、跨语言（服务端可用任意语言实现）、
    /// 且带魔数与长度自校验，便于抓包排查。
    /// 只有在需要与既有协议兼容，或要做私有加密时，才需要自己实现 <see cref="INetworkMessageCodec"/>。
    /// </remarks>
    public sealed class BuiltInNetworkMessageCodec : INetworkMessageCodec
    {
        /// <summary>帧头里写入的协议版本号。由构造参数决定，之后不再变化，因此可安全并发读。</summary>
        private readonly int _protocolVersion;

        /// <summary>心跳帧使用的消息 Id。通常为 0，业务侧若要区分心跳消息类型可指定非零值。</summary>
        private readonly int _heartbeatMessageId;

        /// <summary>创建内置编解码器。</summary>
        /// <param name="protocolVersion">协议版本号，必须落在 <c>1..65535</c>。</param>
        /// <param name="heartbeatMessageId">心跳帧使用的消息 Id。</param>
        /// <exception cref="ArgumentOutOfRangeException">协议版本不在 UInt16 范围内时抛出。</exception>
        public BuiltInNetworkMessageCodec(int protocolVersion = 1, int heartbeatMessageId = 0)
        {
            // 这里刻意构造一个帧头又立刻丢弃，目的是借用帧头构造函数做参数校验。
            // 好处是把「版本号非法」的失败时机从「第一次发包」提前到「装配 Session」，
            // 配置写错时能在启动阶段就暴露，而不是等到进游戏才发现连不上。
            _ = new NetworkMessageHeader(protocolVersion, heartbeatMessageId, NetworkMessageFlags.Heartbeat);
            _protocolVersion = protocolVersion;
            _heartbeatMessageId = heartbeatMessageId;
        }

        /// <summary>内置协议的帧上限，固定为 <see cref="NetworkProtocol.MaxFrameSize"/>（1 MB）。</summary>
        public int MaxFrameSize => NetworkProtocol.MaxFrameSize;

        /// <summary>拼装帧。</summary>
        /// <param name="header">业务自定义帧头；为空则按「普通消息 + 消息 Id 0」生成默认帧头。</param>
        /// <param name="body">消息体。</param>
        /// <returns>完整帧。</returns>
        /// <remarks>
        /// 空帧头这条分支意味着消息 Id 恒为 0，接收方无法仅凭帧头区分业务类型，
        /// 因此需要按消息类型分发时，必须显式构造 <see cref="NetworkMessageHeader"/> 再调用重载。
        /// </remarks>
        public byte[] Encode(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body)
            => header.IsEmpty
                ? NetworkProtocol.Encode(_protocolVersion, 0, NetworkMessageKind.Normal, body)
                : NetworkProtocol.Encode(header, body);

        /// <summary>解析帧。</summary>
        /// <param name="frame">完整帧。</param>
        /// <returns>拆分后的协议消息。</returns>
        /// <remarks>
        /// 这里显式传入 <see cref="MaxFrameSize"/>，而不是依赖 <see cref="NetworkProtocol.Decode"/> 的默认参数，
        /// 是为了让内置 Codec 的长度口径与其对外暴露的 <see cref="MaxFrameSize"/> 严格一致。
        /// </remarks>
        public NetworkProtocolMessage Decode(ReadOnlySpan<byte> frame)
            => NetworkProtocol.Decode(frame, MaxFrameSize);

        /// <summary>构造心跳帧。</summary>
        /// <returns>一个消息体为空、带 Heartbeat 标志位的帧。</returns>
        public byte[] EncodeHeartbeat()
            => NetworkProtocol.EncodeHeartbeat(_protocolVersion, _heartbeatMessageId);
    }
}
