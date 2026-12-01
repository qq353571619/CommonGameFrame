#nullable enable

using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Scripting;

namespace Frame.Net
{
    /// <summary>
    /// Protobuf 序列化桥接层：通过反射调用 Google.Protobuf，从而让网络包**不必**直接引用该库。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么用反射而不是直接引用 <c>Google.Protobuf</c>：
    /// 网络包是基础设施，很多项目（尤其是纯 UI 或工具链）并不需要 Protobuf。
    /// 若在这里编译期依赖它，这些项目就被迫引入一个几百 KB 的运行时依赖，
    /// 还会在 IL2CPP 裁剪时带进一堆用不到的代码。
    /// 用反射后，只有在真正调用 Protobuf 相关 API 时才会要求运行时存在该库。
    /// </para>
    /// <para>
    /// 代价：反射调用的性能损失，以及 IL2CPP 下的裁剪风险。
    /// 前者通过 <see cref="Lazy{T}"/> 与 <see cref="ConcurrentDictionary{TKey, TValue}"/> 缓存一次解析、
    /// 之后反复复用来抵消；后者通过 <see cref="PreserveAttribute"/> 与「不裁剪生成代码」的常规约定来规避。
    /// </para>
    /// <para>
    /// 线程安全：全部静态缓存的初始化路径都是线程安全的（Lazy 默认用 ExecutionAndPublication，
    /// 字典用 <c>GetOrAdd</c>），因此可以在多个线程上并发序列化不同消息。
    /// 生成出来的 Protobuf 消息本身通常是不可变的，多个线程读同一个实例也安全。
    /// </para>
    /// </remarks>
    [Preserve]
    public static class ProtobufMessageSerializer
    {
        /// <summary>
        /// 缓存 <c>Google.Protobuf.IMessage</c> 类型。
        /// 为 <c>null</c> 表示运行时不包含 Google.Protobuf。
        /// </summary>
        /// <remarks>
        /// 用 <see cref="Lazy{T}"/> 而不是静态字段直接赋值：类型解析会走一次程序集加载，
        /// 放在静态构造函数里会在「第一次访问本类任何成员」时就触发，
        /// 哪怕这次访问跟 Protobuf 毫无关系。惰性解析把成本推迟到真正需要时。
        /// </remarks>
        private static readonly Lazy<Type?> MessageType = new(ResolveMessageType);

        /// <summary>缓存 <c>MessageExtensions.ToByteArray(IMessage)</c> 方法。</summary>
        private static readonly Lazy<MethodInfo?> ToByteArrayMethod = new(ResolveToByteArrayMethod);

        /// <summary>按消息类型缓存「Parser 实例 + ParseFrom 方法」，避免每次反序列化都重新反射。</summary>
        /// <remarks>
        /// 这条缓存的收益很大：反序列化是收包热路径，
        /// 若不缓存，每条消息都要做一次 <c>GetProperty</c> + <c>GetMethod</c>，
        /// 在高频同步场景下会直接成为瓶颈。
        /// </remarks>
        private static readonly ConcurrentDictionary<Type, ParserAccessor> ParserAccessors = new();

        /// <summary>把 Protobuf 消息序列化成字节数组。</summary>
        /// <typeparam name="T">消息类型，必须是生成的 Protobuf 消息类。</typeparam>
        /// <param name="message">待序列化的消息实例。</param>
        /// <returns>序列化后的字节数组。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> 为 <c>null</c> 时抛出。</exception>
        /// <exception cref="ArgumentException"><paramref name="message"/> 不是 Protobuf 消息时抛出。</exception>
        /// <exception cref="InvalidOperationException">运行时不包含 Google.Protobuf，或返回了不支持的类型时抛出。</exception>
        public static byte[] Serialize<T>(T message) where T : class
        {
            if (message == null)
                throw new ArgumentNullException(nameof(message));
            var messageType = GetRequiredMessageType();

            // 用 IsInstanceOfType 而不是要求 T 直接实现 IMessage：
            // 泛型参数经常写成具体消息类型或更宽的基类，运行时判断比编译期约束更灵活，
            // 也能挡住「传了一个普通 POCO 进来」这种误用。
            if (!messageType.IsInstanceOfType(message))
                throw new ArgumentException("The message does not implement Google.Protobuf.IMessage.", nameof(message));

            var method = ToByteArrayMethod.Value ?? throw CreateMissingRuntimeException();
            var result = Invoke(method, null, message);

            // 标准路径：ToByteArray 返回 byte[]，直接交付。
            if (result is byte[] bytes)
                return bytes;

            // 兼容路径：某些版本的 API 返回 ByteString（不可变字节串）。
            // 这里不硬编码 ByteString 类型（否则又变成编译期依赖），而是反射找它的 ToByteArray()。
            var byteStringToArray = result?.GetType().GetMethod("ToByteArray", Type.EmptyTypes);
            if (byteStringToArray != null)
                return (byte[])(Invoke(byteStringToArray, result) ?? Array.Empty<byte>());
            throw new InvalidOperationException("Google.Protobuf returned an unsupported byte-string representation.");
        }

        /// <summary>把字节数组反序列化成 Protobuf 消息。</summary>
        /// <typeparam name="T">目标消息类型。</typeparam>
        /// <param name="payload">序列化后的字节。</param>
        /// <returns>反序列化得到的消息实例。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="payload"/> 为 <c>null</c> 时抛出。</exception>
        public static T Deserialize<T>(byte[] payload) where T : class
        {
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));
            return Deserialize<T>(payload.AsSpan());
        }

        /// <summary>把字节跨度反序列化成 Protobuf 消息。</summary>
        /// <typeparam name="T">目标消息类型。</typeparam>
        /// <param name="payload">序列化后的字节。</param>
        /// <returns>反序列化得到的消息实例。</returns>
        /// <exception cref="ArgumentException"><typeparamref name="T"/> 是抽象类或接口时抛出。</exception>
        /// <exception cref="InvalidOperationException">缺少 Google.Protobuf，或该类型没有 <c>Parser.ParseFrom(byte[])</c> 时抛出。</exception>
        /// <remarks>
        /// 反射无法调用「泛型静态成员」，所以这里必须接收具体的运行时类型。
        /// 抽象类与接口都不可能有 <c>Parser</c> 静态属性，因此提前拒绝并给出明确错误，
        /// 而不是等反射返回 null 后抛一个含糊的空引用。
        /// </remarks>
        public static T Deserialize<T>(ReadOnlySpan<byte> payload) where T : class
        {
            _ = GetRequiredMessageType();
            if (typeof(T).IsAbstract || typeof(T).IsInterface)
                throw new ArgumentException("A concrete generated Protobuf message type is required.", nameof(T));

            // 缓存未命中时才做反射解析；命中后只剩一次字典查找。
            var accessor = ParserAccessors.GetOrAdd(typeof(T), ResolveParserAccessor);
            var method = accessor.ParseFrom
                ?? throw new InvalidOperationException($"The generated Protobuf message '{typeof(T).FullName}' has no Parser.ParseFrom(byte[]) method.");

            // ParseFrom 的签名只接受 byte[]，而 span 无法直接传进去，只能复制一次。
            // 这份复制无法避免：除非改用 ReadOnlySequence 版 API，但那就又要反射另一套重载了。
            var payloadArray = payload.ToArray();
            return (T)(Invoke(method, accessor.Parser, payloadArray)
                ?? throw new InvalidOperationException("The Protobuf parser returned null."));
        }

        /// <summary>用指定帧头发送一条 Protobuf 消息。</summary>
        /// <typeparam name="T">消息类型。</typeparam>
        /// <param name="session">目标会话。</param>
        /// <param name="message">消息实例。</param>
        /// <param name="header">帧头，可携带消息 Id、序号与关联 Id。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>发送完成的任务。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="session"/> 为 <c>null</c> 时抛出。</exception>
        /// <remarks>
        /// 注意这里的调用顺序是「先序列化、再发送」：
        /// 序列化异常会同步抛在调用方线程（而不是变成失败的任务），
        /// 因为那属于「代码/数据错误」，尽早暴露比让它混进网络错误更利于排查。
        /// </remarks>
        public static Task SendProtobufAsync<T>(
            this NetworkSession session,
            T message,
            NetworkMessageHeader header,
            CancellationToken cancellationToken = default) where T : class
        {
            if (session == null)
                throw new ArgumentNullException(nameof(session));
            return session.SendAsync(header, Serialize(message), cancellationToken);
        }

        /// <summary>按消息 Id 发送一条 Protobuf 消息（使用内置帧头）。</summary>
        /// <typeparam name="T">消息类型。</typeparam>
        /// <param name="session">目标会话。</param>
        /// <param name="message">消息实例。</param>
        /// <param name="messageId">消息 Id。</param>
        /// <param name="cancellationToken">发送取消令牌。</param>
        /// <returns>发送完成的任务。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="session"/> 为 <c>null</c> 时抛出。</exception>
        public static Task SendProtobufAsync<T>(
            this NetworkSession session,
            T message,
            int messageId,
            CancellationToken cancellationToken = default) where T : class
        {
            if (session == null)
                throw new ArgumentNullException(nameof(session));
            return session.SendAsync(messageId, Serialize(message), cancellationToken);
        }

        /// <summary>把收到的消息体反序列化成 Protobuf 消息。</summary>
        /// <typeparam name="T">目标消息类型。</typeparam>
        /// <param name="message">收到的网络消息事件。</param>
        /// <returns>反序列化得到的消息实例。</returns>
        /// <remarks>
        /// 作为扩展方法挂在 <see cref="NetworkMessageReceived"/> 上，
        /// 让订阅方可以写 <c>evt.DeserializeProtobufBody&lt;MyMsg&gt;()</c>，
        /// 比手写 <c>ProtobufMessageSerializer.Deserialize&lt;MyMsg&gt;(evt.Body)</c> 更简洁。
        /// </remarks>
        public static T DeserializeProtobufBody<T>(this NetworkMessageReceived message) where T : class
            => Deserialize<T>(message.Body);

        /// <summary>取得 Protobuf 的消息基类型，缺失时抛出带指引的异常。</summary>
        /// <returns><c>Google.Protobuf.IMessage</c> 类型。</returns>
        /// <exception cref="InvalidOperationException">运行时不包含 Google.Protobuf 时抛出。</exception>
        private static Type GetRequiredMessageType()
            => MessageType.Value ?? throw CreateMissingRuntimeException();

        /// <summary>解析 <c>Google.Protobuf.IMessage</c> 类型。</summary>
        /// <returns>类型对象；未加载该程序集时返回 <c>null</c>。</returns>
        /// <remarks>
        /// <c>throwOnError: false</c> 让「程序集不存在」退化为返回 null，而不是抛异常——
        /// 这是刻意的：本类的设计目标就是「没装 Protobuf 也能正常使用其他功能」。
        /// 外层再 try/catch 一次是防御程序集存在但加载失败（例如版本冲突、依赖缺失）的情况，
        /// 那种情况下 <c>Type.GetType</c> 可能抛 <see cref="System.IO.FileLoadException"/> 之类的异常。
        /// </remarks>
        private static Type? ResolveMessageType()
        {
            try { return Type.GetType("Google.Protobuf.IMessage, Google.Protobuf", throwOnError: false); }
            catch { return null; }
        }

        /// <summary>解析 <c>MessageExtensions.ToByteArray</c> 静态扩展方法。</summary>
        /// <returns>方法信息；Protobuf 不可用时返回 <c>null</c>。</returns>
        /// <remarks>
        /// ToByteArray 是扩展方法，编译后就是 <c>MessageExtensions</c> 上的静态方法，
        /// 所以这里按「静态公开方法 + 单个 IMessage 参数」来定位。
        /// 指定参数类型是必需的：同名重载可能不止一个，不指定会抛 AmbiguousMatchException。
        /// </remarks>
        private static MethodInfo? ResolveToByteArrayMethod()
        {
            var messageType = MessageType.Value;
            if (messageType == null)
                return null;
            var extensionsType = Type.GetType("Google.Protobuf.MessageExtensions, Google.Protobuf", throwOnError: false);
            return extensionsType?.GetMethod(
                "ToByteArray",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: new[] { messageType },
                modifiers: null);
        }

        /// <summary>为具体消息类型解析出 Parser 实例与 ParseFrom 方法。</summary>
        /// <param name="messageType">生成的 Protobuf 消息类型。</param>
        /// <returns>解析结果；任一环节失败时对应字段为 <c>null</c>，由调用方给出明确错误。</returns>
        /// <remarks>
        /// 生成的每个消息类都有一个静态 <c>Parser</c> 属性，其类型上的 <c>ParseFrom(byte[])</c>
        /// 负责反序列化。这种方式不依赖 <c>IMessage</c> 上的静态方法（C# 的反射无法调用泛型静态成员）。
        /// </remarks>
        private static ParserAccessor ResolveParserAccessor(Type messageType)
        {
            var parserProperty = messageType.GetProperty("Parser", BindingFlags.Public | BindingFlags.Static);
            var parser = parserProperty?.GetValue(null);

            // 只接受 byte[] 重载：ReadOnlySpan/Stream 重载都无法通过反射安全调用
            // （ref struct 不能装箱，传参会直接失败）。
            var parseFrom = parser?.GetType().GetMethod("ParseFrom", new[] { typeof(byte[]) });
            return new ParserAccessor(parser, parseFrom);
        }

        /// <summary>反射调用，并把内部异常还原成原始异常。</summary>
        /// <param name="method">目标方法。</param>
        /// <param name="target">调用目标；静态方法传 <c>null</c>。</param>
        /// <param name="arguments">参数列表。</param>
        /// <returns>方法返回值。</returns>
        /// <remarks>
        /// <see cref="MethodInfo.Invoke(object, object[])"/> 会把目标方法抛出的异常包进
        /// <see cref="TargetInvocationException"/>。若不拆包，调用方看到的是
        /// 「反射调用失败」，真正的原因（例如「必填字段缺失」）被埋在内层，日志里完全看不出所以然。
        /// 用 <see cref="ExceptionDispatchInfo"/> 重新抛出可以保留原始堆栈，这比 <c>throw inner</c> 更好。
        /// </remarks>
        private static object? Invoke(MethodInfo method, object? target, params object?[] arguments)
        {
            try
            {
                return method.Invoke(target, arguments);
            }
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();

                // 这行不可达（上面一定抛了），但编译器要求有返回值路径。
                throw;
            }
        }

        /// <summary>构造「运行时缺少 Google.Protobuf」的异常，并附带解决办法。</summary>
        /// <returns>可直接抛出的异常实例。</returns>
        /// <remarks>
        /// 错误信息里直接写明「需要在业务程序集里加 Google.Protobuf 运行时」，
        /// 是因为这个错误几乎总是同一个原因，现场就能解决，不必再查文档。
        /// </remarks>
        private static InvalidOperationException CreateMissingRuntimeException()
            => new("Google.Protobuf is not loaded. Add the Google.Protobuf runtime to the business assembly before using Protobuf messages.");
    }

    /// <summary>某个消息类型的反射访问器：Parser 实例与其 ParseFrom 方法。</summary>
    /// <remarks>
    /// 做成结构体而不是类：它会作为字典的值被大量缓存，
    /// 用结构体可以避免每个类型一次额外的堆分配，也避免字典里的引用间接跳转。
    /// </remarks>
    internal readonly struct ParserAccessor
    {
        /// <summary>创建访问器。</summary>
        /// <param name="parser">Parser 实例，可为 <c>null</c>（该类型没有静态 Parser）。</param>
        /// <param name="parseFrom">ParseFrom(byte[]) 方法，可为 <c>null</c>。</param>
        public ParserAccessor(object? parser, MethodInfo? parseFrom)
        {
            Parser = parser;
            ParseFrom = parseFrom;
        }

        /// <summary>Parser 实例，作为反射调用的 target。</summary>
        public object? Parser { get; }

        /// <summary>ParseFrom(byte[]) 方法。</summary>
        public MethodInfo? ParseFrom { get; }
    }

    /// <summary>
    /// 针对单一消息类型的轻量编解码器，用于把 Protobuf 序列化接进自定义 Codec 里。
    /// </summary>
    /// <typeparam name="T">消息类型。</typeparam>
    /// <remarks>
    /// 它不实现 <see cref="INetworkMessageCodec"/>，因为 Codec 的入参是裸字节与帧头；
    /// 本类的定位是「消息体级别的编解码」，通常在业务内部使用：
    /// 收到 <see cref="NetworkMessageReceived"/> 后取 <c>Body</c> 交给 <see cref="Decode"/>，
    /// 发送前先用 <see cref="Encode"/> 得到字节再交回 Session。
    /// 这样类型的绑定在编译期就是确定的，比手工调泛型方法更不容易写错。
    /// </remarks>
    public sealed class ProtobufMessageBodyCodec<T> where T : class
    {
        /// <summary>把消息序列化成字节。</summary>
        /// <param name="message">消息实例。</param>
        /// <returns>序列化后的字节。</returns>
        public byte[] Encode(T message) => ProtobufMessageSerializer.Serialize(message);

        /// <summary>把字节反序列化成消息。</summary>
        /// <param name="body">消息体字节。</param>
        /// <returns>反序列化得到的消息实例。</returns>
        public T Decode(ReadOnlySpan<byte> body) => ProtobufMessageSerializer.Deserialize<T>(body);
    }
}
