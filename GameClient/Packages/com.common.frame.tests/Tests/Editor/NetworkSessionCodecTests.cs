#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Net;
using NUnit.Framework;

namespace Frame.Tests
{
    public sealed class NetworkSessionCodecTests
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

        [Test]
        public async Task SessionSendsAndReceivesBusinessDefinedHeaderAndBody()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new LoopbackTransport();
            var codec = new CustomHeaderBodyCodec();
            var options = new NetworkSessionOptions
            {
                MessageCodec = codec,
                AutoReconnect = false,
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan
            };
            using var session = new NetworkSession(new SingleTransportFactory(transport), events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);

            var header = new byte[] { 10, 20, 30 };
            var body = new byte[] { 40, 50 };
            await session.SendAsync(header, body, timeout.Token);
            var sent = codec.Decode(transport.SentPayloads.Single());
            CollectionAssert.AreEqual(header, sent.HeaderBytes);
            CollectionAssert.AreEqual(body, sent.Body);

            var receivedCompletion = new TaskCompletionSource<NetworkMessageReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = events.Subscribe<NetworkMessageReceived>(message => receivedCompletion.TrySetResult(message));
            transport.EnqueueIncoming(codec.Encode(new byte[] { 60, 70 }, new byte[] { 80, 90 }));
            var received = await AwaitAsync(receivedCompletion.Task, timeout.Token);

            CollectionAssert.AreEqual(new byte[] { 60, 70 }, received.Header);
            CollectionAssert.AreEqual(new byte[] { 80, 90 }, received.Body);
            Assert.AreEqual(0, received.ProtocolVersion);
            Assert.AreEqual(NetworkMessageKind.Normal, received.Kind);
        }

        [Test]
        public async Task SessionFiltersCustomCodecHeartbeats()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new LoopbackTransport();
            var codec = new CustomHeaderBodyCodec();
            var options = new NetworkSessionOptions
            {
                MessageCodec = codec,
                AutoReconnect = false,
                ReceiveTimeout = TimeSpan.FromSeconds(2),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20)
            };
            using var session = new NetworkSession(new SingleTransportFactory(transport), events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);

            var beforeHeartbeat = session.LastReceivedUtc;
            var messageCount = 0;
            var receivedCompletion = new TaskCompletionSource<NetworkMessageReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = events.Subscribe<NetworkMessageReceived>(message =>
            {
                Interlocked.Increment(ref messageCount);
                receivedCompletion.TrySetResult(message);
            });
            transport.EnqueueIncoming(codec.EncodeHeartbeat());
            await WaitUntilAsync(() => transport.SentPayloads.Any(frame => frame.Length == 1 && frame[0] == 0xFF), timeout.Token);
            transport.EnqueueIncoming(codec.Encode(new byte[] { 60, 70 }, new byte[] { 80, 90 }));
            var received = await AwaitAsync(receivedCompletion.Task, timeout.Token);

            Assert.AreEqual(1, Volatile.Read(ref messageCount));
            Assert.AreEqual(NetworkMessageKind.Normal, received.Kind);
            CollectionAssert.AreEqual(new byte[] { 60, 70 }, received.Header);
            CollectionAssert.AreEqual(new byte[] { 80, 90 }, received.Body);
            Assert.Greater(session.LastReceivedUtc, beforeHeartbeat);
        }

        [Test]
        public async Task ConnectTimeoutCancelsTransportAndPublishesDisconnectedState()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new BlockingConnectTransport();
            var options = new NetworkSessionOptions
            {
                AutoReconnect = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(50),
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan
            };
            using var session = new NetworkSession(new SingleTransportFactory(transport), events, options);

            var stopwatch = Stopwatch.StartNew();
            OperationCanceledException? cancellation = null;
            try
            {
                await AwaitAsync(session.ConnectAsync(new Uri("loopback://local"), timeout.Token), timeout.Token);
            }
            catch (OperationCanceledException exception)
            {
                cancellation = exception;
            }
            stopwatch.Stop();
            Assert.IsNotNull(cancellation);
            Assert.Less(stopwatch.Elapsed, TimeSpan.FromSeconds(1));
            Assert.AreEqual(NetworkConnectionState.Disconnected, session.State);
            Assert.AreEqual(1, transport.ConnectCalls);
        }

        private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
        {
            while (!condition())
                await Task.Delay(10, cancellationToken);
        }

        private static async Task AwaitAsync(Task task, CancellationToken cancellationToken)
            => await AsyncUtility.WithCancellation(task, cancellationToken);

        private static async Task<T> AwaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
            => await AsyncUtility.WithCancellation(task, cancellationToken);

        private sealed class CustomHeaderBodyCodec : INetworkMessageCodec
        {
            public int MaxFrameSize => 1024;

            public byte[] Encode(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body)
            {
                if (header.Length > byte.MaxValue || body.Length > MaxFrameSize - header.Length - 1)
                    throw new ArgumentOutOfRangeException();
                var frame = new byte[1 + header.Length + body.Length];
                frame[0] = (byte)header.Length;
                header.CopyTo(frame.AsSpan(1));
                body.CopyTo(frame.AsSpan(1 + header.Length));
                return frame;
            }

            public NetworkProtocolMessage Decode(ReadOnlySpan<byte> frame)
            {
                if (frame.Length == 1 && frame[0] == 0xFF)
                    return new NetworkProtocolMessage(
                        Array.Empty<byte>(), Array.Empty<byte>(), 0, 0, NetworkMessageKind.Heartbeat,
                        NetworkMessageFlags.Heartbeat, 0, 0);
                if (frame.IsEmpty)
                    throw new InvalidDataException("A custom frame cannot be empty.");
                var headerLength = frame[0];
                if (headerLength > frame.Length - 1)
                    throw new InvalidDataException("The custom header length is invalid.");
                return new NetworkProtocolMessage(
                    frame.Slice(1, headerLength).ToArray(),
                    frame.Slice(1 + headerLength).ToArray(),
                    0,
                    0,
                    NetworkMessageKind.Normal,
                    NetworkMessageFlags.None,
                    0,
                    0);
            }

            public byte[] EncodeHeartbeat() => new byte[] { 0xFF };
        }

        private sealed class BlockingConnectTransport : INetworkTransport
        {
            private int _state = (int)NetworkConnectionState.Disconnected;

            public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);
            public Exception? LastError => null;
            public int ConnectCalls { get; private set; }

            public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
            {
                ConnectCalls++;
                await Task.Delay(Timeout.Infinite, cancellationToken);
                Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
            }

            public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
                => Task.CompletedTask;

            public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
                => Task.FromException<byte[]>(new IOException("Not connected."));

            public void Dispose() => Volatile.Write(ref _state, (int)NetworkConnectionState.Disconnected);
        }
    }
}
