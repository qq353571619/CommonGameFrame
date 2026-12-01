#nullable enable

using System;
using System.Buffers.Binary;
using System.IO;

namespace Frame.Net
{
    [Flags]
    public enum NetworkMessageFlags : ushort
    {
        None = 0,
        Heartbeat = 1 << 0,
        Request = 1 << 1,
        Response = 1 << 2,
        Error = 1 << 3,
        Compressed = 1 << 4,
        Encrypted = 1 << 5
    }

    public enum NetworkMessageKind : byte
    {
        Normal = 0,
        Heartbeat = 1
    }

    public readonly struct NetworkMessageHeader : IEquatable<NetworkMessageHeader>
    {
        public const int Size = 32;
        public const uint MagicValue = 0x46474E46;

        public NetworkMessageHeader(
            int protocolVersion,
            int messageId,
            NetworkMessageFlags flags,
            uint sequence = 0,
            long correlationId = 0)
        {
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

        public int ProtocolVersion { get; }
        public int MessageId { get; }
        public NetworkMessageFlags Flags { get; }
        public uint Sequence { get; }
        public long CorrelationId { get; }
        public int HeaderLength { get; }
        public int TotalLength { get; }
        public NetworkMessageKind Kind => (Flags & NetworkMessageFlags.Heartbeat) != 0
            ? NetworkMessageKind.Heartbeat
            : NetworkMessageKind.Normal;

        public byte[] Encode()
        {
            if (HeaderLength != Size)
                throw new InvalidOperationException("Only the built-in header can be re-encoded without its extension bytes.");
            var header = new byte[Size];
            WriteTo(header);
            return header;
        }

        public void WriteTo(Span<byte> destination)
        {
            if (destination.Length < Size)
                throw new ArgumentException("The destination is shorter than the network header.", nameof(destination));
            if (HeaderLength != Size)
                throw new InvalidOperationException("Only the built-in header can be written without its extension bytes.");

            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(0, 4), MagicValue);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(4, 2), (ushort)ProtocolVersion);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(6, 2), (ushort)HeaderLength);
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), (uint)TotalLength);
            BinaryPrimitives.WriteInt32BigEndian(destination.Slice(12, 4), MessageId);
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(16, 4), Sequence);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(20, 2), (ushort)Flags);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(22, 2), 0);
            BinaryPrimitives.WriteInt64BigEndian(destination.Slice(24, 8), CorrelationId);
        }

        public static bool TryDecode(ReadOnlySpan<byte> header, out NetworkMessageHeader message, out Exception? error)
        {
            if (header.Length < Size)
            {
                message = default;
                error = new InvalidDataException("A network header is shorter than the built-in header.");
                return false;
            }

            var magic = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(0, 4));
            if (magic != MagicValue)
            {
                message = default;
                error = new InvalidDataException($"Invalid network header magic: 0x{magic:X8}.");
                return false;
            }

            var protocolVersion = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(4, 2));
            if (protocolVersion == 0)
            {
                message = default;
                error = new InvalidDataException("Network protocol version must be positive.");
                return false;
            }

            var headerLength = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(6, 2));
            if (headerLength != header.Length)
            {
                message = default;
                error = new InvalidDataException("The network header length does not match the supplied header.");
                return false;
            }

            var totalLength = BinaryPrimitives.ReadInt32BigEndian(header.Slice(8, 4));
            if (totalLength < headerLength)
            {
                message = default;
                error = new InvalidDataException("The network frame length is shorter than its header.");
                return false;
            }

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

        public bool Equals(NetworkMessageHeader other)
            => ProtocolVersion == other.ProtocolVersion
                && MessageId == other.MessageId
                && Flags == other.Flags
                && Sequence == other.Sequence
                && CorrelationId == other.CorrelationId
                && HeaderLength == other.HeaderLength
                && TotalLength == other.TotalLength;

        public override bool Equals(object? obj) => obj is NetworkMessageHeader other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(
            ProtocolVersion, MessageId, Flags, Sequence, CorrelationId, HeaderLength, TotalLength);
    }

    public readonly struct NetworkProtocolMessage
    {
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
            Header = parsedHeader;
            TotalLength = HeaderBytes.Length + Payload.Length;
        }

        public byte[] HeaderBytes { get; }
        public byte[] Payload { get; }
        public byte[] Body => Payload;
        public int ProtocolVersion { get; }
        public int MessageId { get; }
        public NetworkMessageKind Kind { get; }
        public NetworkMessageFlags Flags { get; }
        public uint Sequence { get; }
        public long CorrelationId { get; }
        public NetworkMessageHeader? Header { get; }
        public int TotalLength { get; }
    }

    public static class NetworkProtocol
    {
        public const int MaxFrameSize = 1024 * 1024;
        public const int HeaderSize = NetworkMessageHeader.Size;
        public const int MaxPayloadSize = MaxFrameSize - HeaderSize;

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

        public static byte[] EncodeHeartbeat(int protocolVersion, int messageId = 0)
            => Encode(protocolVersion, messageId, NetworkMessageKind.Heartbeat);

        public static byte[] Encode(NetworkMessageHeader header, ReadOnlySpan<byte> payload = default)
        {
            if (payload.Length > MaxPayloadSize)
                throw new ArgumentOutOfRangeException(nameof(payload), $"Frames cannot exceed {MaxFrameSize} bytes.");

            var frame = new byte[HeaderSize + payload.Length];
            header.WriteTo(frame);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8, 4), frame.Length);
            payload.CopyTo(frame.AsSpan(HeaderSize));
            return frame;
        }

        public static byte[] Encode(ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload)
        {
            if (header.Length < HeaderSize || header.Length > MaxFrameSize)
                throw new ArgumentException("The network header has an invalid length.", nameof(header));
            if (!NetworkMessageHeader.TryDecode(header, out _, out var headerError))
                throw new InvalidDataException(headerError?.Message ?? "The network header is invalid.", headerError);
            if (payload.Length > MaxFrameSize - header.Length)
                throw new ArgumentOutOfRangeException(nameof(payload), $"Frames cannot exceed {MaxFrameSize} bytes.");

            var frame = new byte[header.Length + payload.Length];
            header.CopyTo(frame);
            payload.CopyTo(frame.AsSpan(header.Length));
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8, 4), frame.Length);
            return frame;
        }

        public static NetworkProtocolMessage Decode(ReadOnlySpan<byte> frame, int maxFrameSize = MaxFrameSize)
        {
            if (maxFrameSize < HeaderSize)
                throw new ArgumentOutOfRangeException(nameof(maxFrameSize));
            if (frame.Length < HeaderSize)
                throw new InvalidDataException("A protocol frame is shorter than its header.");
            if (frame.Length > maxFrameSize)
                throw new InvalidDataException($"A protocol frame cannot exceed {maxFrameSize} bytes.");

            var headerLength = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(6, 2));
            if (headerLength < HeaderSize || headerLength > frame.Length)
                throw new InvalidDataException($"Invalid network header length: {headerLength}.");
            if (!NetworkMessageHeader.TryDecode(frame.Slice(0, headerLength), out var header, out var headerError))
                throw new InvalidDataException(headerError?.Message ?? "The network header is invalid.", headerError);
            if (header.TotalLength != frame.Length)
                throw new InvalidDataException("The network frame length does not match the header length.");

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

        public static bool TryDecode(ReadOnlySpan<byte> frame, out NetworkProtocolMessage message, out Exception? error)
            => TryDecode(frame, MaxFrameSize, out message, out error);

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
