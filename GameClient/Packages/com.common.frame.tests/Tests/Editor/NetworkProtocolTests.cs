#nullable enable

using System;
using System.Buffers.Binary;
using System.IO;
using Frame.Net;
using NUnit.Framework;

namespace Frame.Tests
{
    public sealed class NetworkProtocolTests
    {
        [Test]
        public void BuiltInHeaderRoundTripsMetadataAndUsesBigEndianFields()
        {
            var header = new NetworkMessageHeader(
                7,
                42,
                NetworkMessageFlags.Request | NetworkMessageFlags.Heartbeat,
                sequence: 123,
                correlationId: 456);
            var encoded = header.Encode();

            Assert.AreEqual(NetworkMessageHeader.Size, encoded.Length);
            Assert.AreEqual(0x46, encoded[0]);
            Assert.AreEqual(0x47, encoded[1]);
            Assert.AreEqual(0x4E, encoded[2]);
            Assert.AreEqual(0x46, encoded[3]);
            Assert.AreEqual(7, BinaryPrimitives.ReadUInt16BigEndian(encoded.AsSpan(4, 2)));
            Assert.IsTrue(NetworkMessageHeader.TryDecode(encoded, out var decoded, out var error));
            Assert.IsNull(error);
            Assert.AreEqual(header, decoded);

            var frame = NetworkProtocol.Encode(header, new byte[] { 1, 2, 3 });
            var message = NetworkProtocol.Decode(frame);
            Assert.AreEqual(7, message.ProtocolVersion);
            Assert.AreEqual(42, message.MessageId);
            Assert.AreEqual(NetworkMessageKind.Heartbeat, message.Kind);
            Assert.AreEqual(123, message.Sequence);
            Assert.AreEqual(456, message.CorrelationId);
            Assert.AreEqual(frame.Length, message.Header!.Value.TotalLength);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, message.Body);
        }

        [Test]
        public void RawHeaderEncodingPreservesExtensionsAndRewritesTotalLength()
        {
            var header = new byte[NetworkProtocol.HeaderSize + 4];
            new NetworkMessageHeader(3, 9, NetworkMessageFlags.None, 5, 6).WriteTo(header);
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6, 2), (ushort)header.Length);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8, 4), header.Length);
            header[NetworkProtocol.HeaderSize] = 0xAA;
            header[NetworkProtocol.HeaderSize + 1] = 0xBB;
            header[NetworkProtocol.HeaderSize + 2] = 0xCC;
            header[NetworkProtocol.HeaderSize + 3] = 0xDD;

            var frame = NetworkProtocol.Encode(header, new byte[] { 8, 7 });
            var message = NetworkProtocol.Decode(frame);

            Assert.AreEqual(frame.Length, BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(8, 4)));
            var expectedHeader = (byte[])header.Clone();
            BinaryPrimitives.WriteInt32BigEndian(expectedHeader.AsSpan(8, 4), frame.Length);
            CollectionAssert.AreEqual(expectedHeader, message.HeaderBytes);
            CollectionAssert.AreEqual(new byte[] { 8, 7 }, message.Body);
        }

        [Test]
        public void DecodeRejectsInvalidMagicVersionHeaderLengthAndTotalLength()
        {
            var valid = NetworkProtocol.Encode(2, 3, NetworkMessageKind.Normal, new byte[] { 4 });

            var badMagic = (byte[])valid.Clone();
            badMagic[0] ^= 0xFF;
            Assert.IsFalse(NetworkProtocol.TryDecode(badMagic, out _, out var magicError));
            Assert.That(magicError, Is.TypeOf<InvalidDataException>());

            var badVersion = (byte[])valid.Clone();
            BinaryPrimitives.WriteUInt16BigEndian(badVersion.AsSpan(4, 2), 0);
            Assert.IsFalse(NetworkProtocol.TryDecode(badVersion, out _, out var versionError));
            Assert.That(versionError, Is.TypeOf<InvalidDataException>());

            var badHeaderLength = (byte[])valid.Clone();
            BinaryPrimitives.WriteUInt16BigEndian(badHeaderLength.AsSpan(6, 2), (ushort)(NetworkProtocol.HeaderSize - 1));
            Assert.IsFalse(NetworkProtocol.TryDecode(badHeaderLength, out _, out var headerError));
            Assert.That(headerError, Is.TypeOf<InvalidDataException>());

            var badTotalLength = (byte[])valid.Clone();
            BinaryPrimitives.WriteInt32BigEndian(badTotalLength.AsSpan(8, 4), valid.Length + 1);
            Assert.IsFalse(NetworkProtocol.TryDecode(badTotalLength, out _, out var lengthError));
            Assert.That(lengthError, Is.TypeOf<InvalidDataException>());
        }

        [Test]
        public void BuiltInCodecUsesConfiguredVersionAndHeartbeatId()
        {
            var codec = new BuiltInNetworkMessageCodec(protocolVersion: 9, heartbeatMessageId: 77);
            var normal = codec.Decode(codec.Encode(ReadOnlySpan<byte>.Empty, new byte[] { 1 }));
            var heartbeat = codec.Decode(codec.EncodeHeartbeat());

            Assert.AreEqual(9, normal.ProtocolVersion);
            Assert.AreEqual(NetworkMessageKind.Normal, normal.Kind);
            Assert.AreEqual(9, heartbeat.ProtocolVersion);
            Assert.AreEqual(77, heartbeat.MessageId);
            Assert.AreEqual(NetworkMessageKind.Heartbeat, heartbeat.Kind);
        }

        [Test]
        public void ProtobufAdapterRejectsNullMessagesAndNullSessions()
        {
            Assert.Throws<ArgumentNullException>(() => ProtobufMessageSerializer.Serialize<object>(null!));
            Assert.Throws<ArgumentNullException>(() => ProtobufMessageSerializer.Deserialize<object>((byte[])null!));
            Assert.Throws<ArgumentNullException>(() => ProtobufMessageSerializer.SendProtobufAsync<object>(
                null!, new object(), new NetworkMessageHeader(1, 0, NetworkMessageFlags.None)));
        }

        [Test]
        public void CompositeFactorySelectsTransportByEndpointScheme()
        {
            var factory = new CompositeTransportFactory();
            using var tcp = factory.Create(new Uri("tcp://127.0.0.1:1"));
            using var udp = factory.Create(new Uri("udp://127.0.0.1:1"));
            using var webSocket = factory.Create(new Uri("ws://127.0.0.1:1"));
            using var loopback = factory.Create(new Uri("loopback://local"));

            Assert.That(tcp, Is.TypeOf<TcpTransport>());
            Assert.That(udp, Is.TypeOf<UdpTransport>());
            Assert.That(webSocket, Is.TypeOf<WebSocketTransport>());
            Assert.That(loopback, Is.TypeOf<LoopbackTransport>());
            Assert.Throws<InvalidOperationException>(() => factory.Create());
            Assert.Throws<ArgumentException>(() => factory.Create(new Uri("http://127.0.0.1/")));
        }
    }
}
