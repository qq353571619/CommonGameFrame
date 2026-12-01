#nullable enable

using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Net;
using NUnit.Framework;

namespace Frame.Tests
{
    public sealed class WebSocketTransportTests
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);
        private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

        [Test]
        public async Task WebSocketRoundTripsBinaryMessagesAndReassemblesFragments()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            var listener = CreateListener();
            var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseServer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverTask = RunServerAsync(listener, received, releaseServer.Task, timeout.Token);
            try
            {
                using var transport = new WebSocketTransport();
                await transport.ConnectAsync(GetEndpoint(listener), timeout.Token);
                var outbound = Encoding.UTF8.GetBytes("websocket-outbound");
                await transport.SendAsync(outbound, timeout.Token);

                CollectionAssert.AreEqual(outbound, await AwaitAsync(received.Task, timeout.Token));
                var reply = Encoding.UTF8.GetBytes("fragmented-reply");
                CollectionAssert.AreEqual(reply, await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));
            }
            finally
            {
                releaseServer.TrySetResult(true);
                listener.Stop();
                await AwaitAsync(serverTask, timeout.Token);
            }
        }

        [Test]
        public void WebSocketRejectsNonWebSocketEndpoints()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var transport = new WebSocketTransport();

            Assert.ThrowsAsync<ArgumentException>(() => transport.ConnectAsync(new Uri("http://127.0.0.1/"), timeout.Token));
            Assert.AreEqual(NetworkConnectionState.Disconnected, transport.State);
        }

        private static async Task RunServerAsync(
            TcpListener listener,
            TaskCompletionSource<byte[]> received,
            Task releaseServer,
            CancellationToken cancellationToken)
        {
            using var client = await AwaitAsync(listener.AcceptTcpClientAsync(), cancellationToken);
            await using var stream = client.GetStream();
            var headers = await ReadHttpHeadersAsync(stream, cancellationToken);
            var key = GetHeader(headers, "Sec-WebSocket-Key");
            if (string.IsNullOrEmpty(key))
                throw new InvalidDataException("The WebSocket handshake did not include a key.");

            using var sha1 = SHA1.Create();
            var accept = Convert.ToBase64String(sha1.ComputeHash(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
            var response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
            await stream.WriteAsync(response, cancellationToken);

            var outbound = await ReadClientMessageAsync(stream, cancellationToken);
            received.TrySetResult(outbound);
            var reply = Encoding.UTF8.GetBytes("fragmented-reply");
            var split = reply.Length / 2;
            await WriteServerFrameAsync(stream, reply.AsMemory(0, split), endOfMessage: false, cancellationToken);
            await WriteServerFrameAsync(stream, reply.AsMemory(split), endOfMessage: true, cancellationToken, opcode: 0x00);
            await AwaitAsync(releaseServer, cancellationToken);
        }

        private static async Task<string> ReadHttpHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[4096];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
                if (read == 0)
                    throw new EndOfStreamException("The client closed during the WebSocket handshake.");
                length += read;
                var text = Encoding.ASCII.GetString(buffer, 0, length);
                var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd >= 0)
                    return text.Substring(0, headerEnd);
            }
            throw new InvalidDataException("The WebSocket handshake headers are too large.");
        }

        private static string? GetHeader(string headers, string name)
        {
            using var reader = new StringReader(headers);
            while (reader.ReadLine() is { } line)
            {
                var separator = line.IndexOf(':');
                if (separator <= 0)
                    continue;
                if (string.Equals(line.Substring(0, separator).Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(separator + 1).Trim();
            }
            return null;
        }

        private static async Task<byte[]> ReadClientMessageAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            using var message = new MemoryStream();
            while (true)
            {
                var first = await ReadByteAsync(stream, cancellationToken);
                var second = await ReadByteAsync(stream, cancellationToken);
                var endOfMessage = (first & 0x80) != 0;
                var opcode = first & 0x0F;
                var masked = (second & 0x80) != 0;
                var length = second & 0x7F;
                if (opcode == 0x8)
                    throw new EndOfStreamException("The client closed the WebSocket connection.");
                if (opcode == 0x9)
                    continue;
                if (opcode != 0x2 && opcode != 0x0)
                    throw new InvalidDataException("The client sent a non-binary WebSocket message.");
                if (!masked)
                    throw new InvalidDataException("Client WebSocket frames must be masked.");

                if (length == 126)
                {
                    var extended = new byte[2];
                    await ReadExactlyAsync(stream, extended, cancellationToken);
                    length = BinaryPrimitives.ReadUInt16BigEndian(extended);
                }
                else if (length == 127)
                {
                    var extended = new byte[8];
                    await ReadExactlyAsync(stream, extended, cancellationToken);
                    var length64 = BinaryPrimitives.ReadUInt64BigEndian(extended);
                    if (length64 > 1024 * 1024)
                        throw new InvalidDataException("The client WebSocket frame is too large.");
                    length = (int)length64;
                }

                var mask = new byte[4];
                await ReadExactlyAsync(stream, mask, cancellationToken);
                var payload = new byte[length];
                await ReadExactlyAsync(stream, payload, cancellationToken);
                for (var index = 0; index < payload.Length; index++)
                    payload[index] ^= mask[index % 4];
                message.Write(payload, 0, payload.Length);
                if (endOfMessage)
                    return message.ToArray();
            }
        }

        private static async Task WriteServerFrameAsync(
            NetworkStream stream,
            ReadOnlyMemory<byte> payload,
            bool endOfMessage,
            CancellationToken cancellationToken,
            byte opcode = 0x02)
        {
            var first = (byte)((endOfMessage ? 0x80 : 0) | opcode);
            var headerLength = payload.Length < 126 ? 2 : payload.Length <= ushort.MaxValue ? 4 : 10;
            var frame = new byte[headerLength + payload.Length];
            frame[0] = first;
            if (payload.Length < 126)
            {
                frame[1] = (byte)payload.Length;
            }
            else if (payload.Length <= ushort.MaxValue)
            {
                frame[1] = 126;
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)payload.Length);
            }
            else
            {
                frame[1] = 127;
                BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2, 8), (ulong)payload.Length);
            }
            payload.CopyTo(frame.AsMemory(headerLength));
            await stream.WriteAsync(frame, cancellationToken);
        }

        private static async Task<byte> ReadByteAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[1];
            await ReadExactlyAsync(stream, buffer, cancellationToken);
            return buffer[0];
        }

        private static async Task ReadExactlyAsync(NetworkStream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
                if (read == 0)
                    throw new EndOfStreamException();
                offset += read;
            }
        }

        private static TcpListener CreateListener()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return listener;
        }

        private static Uri GetEndpoint(TcpListener listener)
            => new($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");

        private static async Task AwaitAsync(Task task, CancellationToken cancellationToken)
            => await AsyncUtility.WithCancellation(task, cancellationToken);

        private static async Task<T> AwaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
            => await AsyncUtility.WithCancellation(task, cancellationToken);
    }
}
