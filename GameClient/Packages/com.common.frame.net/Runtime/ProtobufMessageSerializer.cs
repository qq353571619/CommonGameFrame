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
    [Preserve]
    public static class ProtobufMessageSerializer
    {
        private static readonly Lazy<Type?> MessageType = new(ResolveMessageType);
        private static readonly Lazy<MethodInfo?> ToByteArrayMethod = new(ResolveToByteArrayMethod);
        private static readonly ConcurrentDictionary<Type, ParserAccessor> ParserAccessors = new();

        public static byte[] Serialize<T>(T message) where T : class
        {
            if (message == null)
                throw new ArgumentNullException(nameof(message));
            var messageType = GetRequiredMessageType();
            if (!messageType.IsInstanceOfType(message))
                throw new ArgumentException("The message does not implement Google.Protobuf.IMessage.", nameof(message));

            var method = ToByteArrayMethod.Value ?? throw CreateMissingRuntimeException();
            var result = Invoke(method, null, message);
            if (result is byte[] bytes)
                return bytes;

            var byteStringToArray = result?.GetType().GetMethod("ToByteArray", Type.EmptyTypes);
            if (byteStringToArray != null)
                return (byte[])(Invoke(byteStringToArray, result) ?? Array.Empty<byte>());
            throw new InvalidOperationException("Google.Protobuf returned an unsupported byte-string representation.");
        }

        public static T Deserialize<T>(byte[] payload) where T : class
        {
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));
            return Deserialize<T>(payload.AsSpan());
        }

        public static T Deserialize<T>(ReadOnlySpan<byte> payload) where T : class
        {
            _ = GetRequiredMessageType();
            if (typeof(T).IsAbstract || typeof(T).IsInterface)
                throw new ArgumentException("A concrete generated Protobuf message type is required.", nameof(T));
            var accessor = ParserAccessors.GetOrAdd(typeof(T), ResolveParserAccessor);
            var method = accessor.ParseFrom
                ?? throw new InvalidOperationException($"The generated Protobuf message '{typeof(T).FullName}' has no Parser.ParseFrom(byte[]) method.");
            var payloadArray = payload.ToArray();
            return (T)(Invoke(method, accessor.Parser, payloadArray)
                ?? throw new InvalidOperationException("The Protobuf parser returned null."));
        }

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

        public static T DeserializeProtobufBody<T>(this NetworkMessageReceived message) where T : class
            => Deserialize<T>(message.Body);

        private static Type GetRequiredMessageType()
            => MessageType.Value ?? throw CreateMissingRuntimeException();

        private static Type? ResolveMessageType()
        {
            try { return Type.GetType("Google.Protobuf.IMessage, Google.Protobuf", throwOnError: false); }
            catch { return null; }
        }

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

        private static ParserAccessor ResolveParserAccessor(Type messageType)
        {
            var parserProperty = messageType.GetProperty("Parser", BindingFlags.Public | BindingFlags.Static);
            var parser = parserProperty?.GetValue(null);
            var parseFrom = parser?.GetType().GetMethod("ParseFrom", new[] { typeof(byte[]) });
            return new ParserAccessor(parser, parseFrom);
        }

        private static object? Invoke(MethodInfo method, object? target, params object?[] arguments)
        {
            try
            {
                return method.Invoke(target, arguments);
            }
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }

        private static InvalidOperationException CreateMissingRuntimeException()
            => new("Google.Protobuf is not loaded. Add the Google.Protobuf runtime to the business assembly before using Protobuf messages.");
    }

    internal readonly struct ParserAccessor
    {
        public ParserAccessor(object? parser, MethodInfo? parseFrom)
        {
            Parser = parser;
            ParseFrom = parseFrom;
        }

        public object? Parser { get; }
        public MethodInfo? ParseFrom { get; }
    }

    public sealed class ProtobufMessageBodyCodec<T> where T : class
    {
        public byte[] Encode(T message) => ProtobufMessageSerializer.Serialize(message);

        public T Decode(ReadOnlySpan<byte> body) => ProtobufMessageSerializer.Deserialize<T>(body);
    }
}
