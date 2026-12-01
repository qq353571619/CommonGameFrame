#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Net;
using NUnit.Framework;

namespace Frame.Tests
{
    public sealed class NetworkTransportTests
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

        [Test]
        public async Task LoopbackRoundTripsAndDisconnectWakesReceiver()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var transport = new LoopbackTransport();
            await transport.ConnectAsync(new Uri("loopback://local"), timeout.Token);

            var sent = new byte[] { 1, 2, 3, 4 };
            await transport.SendAsync(sent, timeout.Token);
            sent[0] = 99;
            transport.EnqueueIncoming(new byte[] { 5, 6, 7 });

            CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, transport.SentPayloads.Single());
            CollectionAssert.AreEqual(new byte[] { 5, 6, 7 }, await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));

            var pendingReceive = transport.ReceiveAsync(timeout.Token);
            transport.Disconnect();

            Assert.CatchAsync<IOException>(async () => await AwaitAsync(pendingReceive, timeout.Token));
            Assert.AreEqual(NetworkConnectionState.Disconnected, transport.State);
        }

        [Test]
        public async Task LoopbackDisconnectDrainsQueuedFramesBeforeReportingClosure()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var transport = new LoopbackTransport();
            await transport.ConnectAsync(new Uri("loopback://local"), timeout.Token);
            transport.EnqueueIncoming(new byte[] { 1, 2, 3 });

            transport.Disconnect();

            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));
            Assert.CatchAsync<IOException>(async () => await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));
        }

        [Test]
        public async Task LoopbackSentPayloadsAreSnapshotsDuringConcurrentSends()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var transport = new LoopbackTransport();
            await transport.ConnectAsync(new Uri("loopback://local"), timeout.Token);
            await transport.SendAsync(new byte[] { 0 }, timeout.Token);
            var snapshot = transport.SentPayloads;

            await AwaitAsync(Task.WhenAll(Enumerable.Range(1, 64)
                .Select(value => transport.SendAsync(new[] { (byte)value }, timeout.Token))), timeout.Token);

            Assert.AreEqual(1, snapshot.Count);
            Assert.AreEqual(65, transport.SentPayloads.Count);
        }

        [Test]
        public async Task LoopbackEnforcesFrameQueueAndHistoryBounds()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var transport = new LoopbackTransport(
                maxReceiveMessages: 1,
                maxReceiveBytes: 4,
                maxSentPayloads: 2,
                maxSentBytes: 4);
            await transport.ConnectAsync(new Uri("loopback://local"), timeout.Token);

            await transport.SendAsync(new byte[] { 1, 2 }, timeout.Token);
            await transport.SendAsync(new byte[] { 3, 4 }, timeout.Token);
            await transport.SendAsync(new byte[] { 5, 6 }, timeout.Token);
            Assert.AreEqual(2, transport.SentPayloads.Count);
            CollectionAssert.AreEqual(new byte[] { 3, 4 }, transport.SentPayloads.First());
            CollectionAssert.AreEqual(new byte[] { 5, 6 }, transport.SentPayloads.Last());

            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => transport.SendAsync(
                new byte[LoopbackTransport.MaxFrameSize + 1], timeout.Token));
            Assert.Throws<ArgumentOutOfRangeException>(() => transport.EnqueueIncoming(
                new byte[LoopbackTransport.MaxFrameSize + 1]));

            transport.EnqueueIncoming(new byte[] { 7, 8, 9, 10 });
            Assert.Throws<InvalidOperationException>(() => transport.EnqueueIncoming(new byte[] { 11 }));
            CollectionAssert.AreEqual(new byte[] { 7, 8, 9, 10 },
                await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));

            transport.Disconnect();
            Assert.IsEmpty(transport.SentPayloads);
        }

        [Test]
        public async Task TcpLengthFramingRoundTripsPartialReadsAndEmptyFrames()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            var listener = CreateListener();
            try
            {
                using var transport = new TcpTransport();
                await transport.ConnectAsync(GetEndpoint(listener), timeout.Token);
                using var server = await AwaitAsync(listener.AcceptTcpClientAsync(), timeout.Token);
                await using var stream = server.GetStream();

                var payload = Enumerable.Range(0, 2048).Select(value => (byte)value).ToArray();
                var header = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
                await stream.WriteAsync(header.AsMemory(0, 2), timeout.Token);
                await Task.Delay(10, timeout.Token);
                await stream.WriteAsync(header.AsMemory(2), timeout.Token);
                await stream.WriteAsync(payload.AsMemory(0, 1000), timeout.Token);
                await Task.Delay(10, timeout.Token);
                await stream.WriteAsync(payload.AsMemory(1000), timeout.Token);

                CollectionAssert.AreEqual(payload, await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));

                var outbound = new byte[] { 9, 8, 7, 6 };
                await transport.SendAsync(outbound, timeout.Token);
                var receivedHeader = new byte[4];
                await ReadExactlyAsync(stream, receivedHeader, timeout.Token);
                Assert.AreEqual(outbound.Length, BinaryPrimitives.ReadInt32LittleEndian(receivedHeader));
                var received = new byte[outbound.Length];
                await ReadExactlyAsync(stream, received, timeout.Token);
                CollectionAssert.AreEqual(outbound, received);

                await transport.SendAsync(ReadOnlyMemory<byte>.Empty, timeout.Token);
                await ReadExactlyAsync(stream, receivedHeader, timeout.Token);
                Assert.AreEqual(0, BinaryPrimitives.ReadInt32LittleEndian(receivedHeader));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public async Task TcpOversizedFramePreservesOriginalErrorAndWakesReceive()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            var listener = CreateListener();
            try
            {
                using var transport = new TcpTransport();
                await transport.ConnectAsync(GetEndpoint(listener), timeout.Token);
                using var server = await AwaitAsync(listener.AcceptTcpClientAsync(), timeout.Token);
                await using var stream = server.GetStream();
                var pendingReceive = transport.ReceiveAsync(timeout.Token);
                var header = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(header, TcpTransport.MaxFrameSize + 1);
                await stream.WriteAsync(header, timeout.Token);

                var exception = Assert.ThrowsAsync<InvalidDataException>(
                    async () => await AwaitAsync(pendingReceive, timeout.Token));
                await WaitUntilAsync(() => transport.State == NetworkConnectionState.Disconnected, timeout.Token);
                Assert.That(transport.LastError, Is.SameAs(exception));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public async Task TcpNegativeFrameLengthFailsWithoutAllocatingAPayload()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            var listener = CreateListener();
            try
            {
                using var transport = new TcpTransport();
                await transport.ConnectAsync(GetEndpoint(listener), timeout.Token);
                using var server = await AwaitAsync(listener.AcceptTcpClientAsync(), timeout.Token);
                await using var stream = server.GetStream();
                var pendingReceive = transport.ReceiveAsync(timeout.Token);
                var header = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(header, -1);
                await stream.WriteAsync(header, timeout.Token);

                var exception = Assert.ThrowsAsync<InvalidDataException>(
                    async () => await AwaitAsync(pendingReceive, timeout.Token));
                await WaitUntilAsync(() => transport.State == NetworkConnectionState.Disconnected, timeout.Token);
                Assert.That(transport.LastError, Is.SameAs(exception));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public async Task TcpSocketFailureIsNotSwallowed()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            var listener = CreateListener();
            try
            {
                using var transport = new TcpTransport();
                await transport.ConnectAsync(GetEndpoint(listener), timeout.Token);
                using var server = await AwaitAsync(listener.AcceptTcpClientAsync(), timeout.Token);
                var pendingReceive = transport.ReceiveAsync(timeout.Token);
                server.Client.LingerState = new LingerOption(true, 0);
                server.Close();

                var exception = Assert.CatchAsync<IOException>(
                    async () => await AwaitAsync(pendingReceive, timeout.Token));
                await WaitUntilAsync(() => transport.State == NetworkConnectionState.Disconnected, timeout.Token);
                Assert.That(transport.LastError, Is.SameAs(exception));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public void TcpConnectAfterDisposeDoesNotChangeState()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var transport = new TcpTransport();
            transport.Dispose();

            Assert.ThrowsAsync<ObjectDisposedException>(() => transport.ConnectAsync(
                new Uri("tcp://127.0.0.1:1"), timeout.Token));
            Assert.AreEqual(NetworkConnectionState.Disconnected, transport.State);
        }

        [TestCase(1, 8)]
        [TestCase(4, 8)]
        public async Task TcpReceiveQueueAppliesMessageAndByteBackpressure(int maxMessages, long maxBytes)
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            var listener = CreateListener();
            try
            {
                using var transport = new TcpTransport(maxMessages, maxBytes);
                await transport.ConnectAsync(GetEndpoint(listener), timeout.Token);
                using var server = await AwaitAsync(listener.AcceptTcpClientAsync(), timeout.Token);
                await using var stream = server.GetStream();

                await WriteFrameAsync(stream, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, timeout.Token);
                await WaitUntilAsync(() => transport.ReceiveQueueCount == 1 && transport.ReceiveQueueBytes == 8, timeout.Token);

                await WriteFrameAsync(stream, new byte[] { 11, 12, 13, 14, 15, 16, 17, 18 }, timeout.Token);
                await Task.Delay(100, timeout.Token);
                Assert.AreEqual(1, transport.ReceiveQueueCount, "The read loop must wait for queue capacity.");

                CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 },
                    await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));
                CollectionAssert.AreEqual(new byte[] { 11, 12, 13, 14, 15, 16, 17, 18 },
                    await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public async Task FactorySessionReconnectsButExplicitDisconnectDoesNot()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            var factory = new TrackingFactory(_ => new LoopbackTransport());
            var options = new NetworkSessionOptions
            {
                AutoReconnect = true,
                MaxReconnectAttempts = 2,
                ReconnectDelay = TimeSpan.FromMilliseconds(10),
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan
            };
            using var session = new NetworkSession(factory, events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);
            var first = (LoopbackTransport)factory.Snapshot()[0];
            first.Disconnect();

            await WaitUntilAsync(() => factory.Count >= 2 && session.State == NetworkConnectionState.Connected, timeout.Token);
            Assert.That(factory.Snapshot()[1], Is.Not.SameAs(first));

            session.Disconnect();
            await Task.Delay(100, timeout.Token);
            Assert.AreEqual(2, factory.Count);
            Assert.AreEqual(NetworkConnectionState.Disconnected, session.State);
            await AwaitAsync(session.ReceiveLoopTask, timeout.Token);
        }

        [Test]
        public async Task FactorySessionPublishesFinalDisconnectAfterReconnectLimit()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            var factory = new TrackingFactory(index => index == 0 ? new LoopbackTransport() : new RejectingTransport());
            var options = new NetworkSessionOptions
            {
                AutoReconnect = true,
                MaxReconnectAttempts = 2,
                ReconnectDelay = TimeSpan.FromMilliseconds(10),
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan
            };
            var errors = new ConcurrentQueue<NetworkError>();
            var states = new ConcurrentQueue<NetworkConnectionState>();
            using var errorSubscription = events.Subscribe<NetworkError>(error => errors.Enqueue(error));
            using var stateSubscription = events.Subscribe<NetworkStateChanged>(state => states.Enqueue(state.State));
            using var session = new NetworkSession(factory, events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);
            ((LoopbackTransport)factory.Snapshot()[0]).Disconnect();

            await WaitUntilAsync(() => factory.Count == 3
                && session.State == NetworkConnectionState.Disconnected
                && states.LastOrDefault() == NetworkConnectionState.Disconnected, timeout.Token);
            Assert.GreaterOrEqual(errors.Count, 3);
            StringAssert.Contains("Reconnect attempt 2 failed", errors.Last().Message);
            Assert.AreEqual(NetworkConnectionState.Disconnected, states.Last());
            var receiveTask = session.ReceiveLoopTask;
            await AwaitAsync(receiveTask, timeout.Token);
            Assert.AreEqual(TaskStatus.RanToCompletion, receiveTask.Status);
        }

        [Test]
        public async Task ReceiveTimeoutPublishesErrorAndCompletesReceiveTaskNormally()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new LoopbackTransport();
            var completion = new TaskCompletionSource<NetworkError>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = events.Subscribe<NetworkError>(error => completion.TrySetResult(error));
            var options = new NetworkSessionOptions
            {
                AutoReconnect = false,
                ReceiveTimeout = TimeSpan.FromMilliseconds(100),
                HeartbeatInterval = Timeout.InfiniteTimeSpan
            };
            using var session = new NetworkSession(new SingleTransportFactory(transport), events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);

            var error = await AwaitAsync(completion.Task, timeout.Token);
            Assert.That(error.Exception, Is.TypeOf<TimeoutException>());
            await WaitUntilAsync(() => session.State == NetworkConnectionState.Disconnected, timeout.Token);
            var receiveTask = session.ReceiveLoopTask;
            await AwaitAsync(receiveTask, timeout.Token);
            Assert.AreEqual(TaskStatus.RanToCompletion, receiveTask.Status);
            Assert.ThrowsAsync<InvalidOperationException>(async () => await session.SendAsync(new byte[] { 1 }, timeout.Token));

            session.Dispose();
            Assert.ThrowsAsync<ObjectDisposedException>(async () => await session.SendAsync(new byte[] { 1 }, timeout.Token));
        }

        [Test]
        public async Task BlockedHeartbeatDoesNotSuppressReceiveTimeout()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new ControlledTransport(blockConnect: false);
            var completion = new TaskCompletionSource<NetworkError>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = events.Subscribe<NetworkError>(error => completion.TrySetResult(error));
            var options = new NetworkSessionOptions
            {
                AutoReconnect = false,
                ReceiveTimeout = TimeSpan.FromMilliseconds(100),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20)
            };
            using var session = new NetworkSession(new SingleTransportFactory(transport), events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);

            var error = await AwaitAsync(completion.Task, timeout.Token);
            Assert.That(error.Exception, Is.TypeOf<TimeoutException>());
            await WaitUntilAsync(() => session.State == NetworkConnectionState.Disconnected, timeout.Token);
            await AwaitAsync(session.ReceiveLoopTask, timeout.Token);
        }

        [Test]
        public async Task LegacyConstructorStillRejectsASecondConnect()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new LoopbackTransport();
            using var session = new NetworkSession(transport, events);
            var endpoint = new Uri("loopback://local");

            await session.ConnectAsync(endpoint, timeout.Token);
            Assert.ThrowsAsync<InvalidOperationException>(() => session.ConnectAsync(endpoint, timeout.Token));
            Assert.AreEqual(NetworkConnectionState.Connected, session.State);
        }

        [Test]
        public async Task ConnectRejectsConcurrentAttempts()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new ControlledTransport(blockConnect: true);
            var options = new NetworkSessionOptions
            {
                AutoReconnect = false,
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan
            };
            using var session = new NetworkSession(new SingleTransportFactory(transport), events, options);
            var endpoint = new Uri("loopback://local");

            var firstConnect = session.ConnectAsync(endpoint, timeout.Token);
            await AwaitAsync(transport.ConnectStarted.Task, timeout.Token);
            var receiveTask = session.ReceiveLoopTask;
            Assert.That(receiveTask.IsCompleted, Is.False, "The current receive task must be observable while connecting.");
            Assert.ThrowsAsync<InvalidOperationException>(() => session.ConnectAsync(endpoint, timeout.Token));

            transport.ReleaseConnect();
            await AwaitAsync(firstConnect, timeout.Token);
            Assert.AreEqual(NetworkConnectionState.Connected, session.State);
            Assert.That(session.ReceiveLoopTask, Is.SameAs(receiveTask));

            session.Disconnect();
            await AwaitAsync(receiveTask, timeout.Token);
            Assert.AreEqual(TaskStatus.RanToCompletion, receiveTask.Status);
        }

        [Test]
        public async Task DisconnectCancelsBlockedSendAndCompletesReceiveNormally()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new ControlledTransport(blockConnect: false);
            var options = new NetworkSessionOptions
            {
                AutoReconnect = false,
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan
            };
            using var session = new NetworkSession(new SingleTransportFactory(transport), events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);
            var receiveTask = session.ReceiveLoopTask;
            var sendTask = session.SendAsync(new byte[] { 1, 2, 3 }, timeout.Token);

            session.Disconnect();

            var completed = await AwaitAsync(Task.WhenAny(sendTask, Task.Delay(500)), timeout.Token);
            Assert.That(completed, Is.SameAs(sendTask), "Disconnect must cancel an in-flight send promptly.");
            Assert.CatchAsync<OperationCanceledException>(async () => await sendTask);
            await AwaitAsync(receiveTask, timeout.Token);
            Assert.AreEqual(TaskStatus.RanToCompletion, receiveTask.Status);
        }

        [Test]
        public async Task SessionRejectsProtocolVersionMismatch()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new LoopbackTransport();
            var errorCompletion = new TaskCompletionSource<NetworkError>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var errorSubscription = events.Subscribe<NetworkError>(error => errorCompletion.TrySetResult(error));
            var options = new NetworkSessionOptions
            {
                ProtocolVersion = 3,
                AutoReconnect = false,
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan
            };
            using var session = new NetworkSession(new SingleTransportFactory(transport), events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);

            transport.EnqueueIncoming(NetworkProtocol.Encode(2, 1, NetworkMessageKind.Normal, new byte[] { 9 }));

            var error = await AwaitAsync(errorCompletion.Task, timeout.Token);
            Assert.That(error.Exception, Is.TypeOf<InvalidDataException>());
            await WaitUntilAsync(() => session.State == NetworkConnectionState.Disconnected, timeout.Token);
            await AwaitAsync(session.ReceiveLoopTask, timeout.Token);
        }

        [Test]
        public async Task ReceiveTimeoutReconnectsThroughFactory()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            var factory = new TrackingFactory(_ => new LoopbackTransport());
            var errorCompletion = new TaskCompletionSource<NetworkError>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var errorSubscription = events.Subscribe<NetworkError>(error => errorCompletion.TrySetResult(error));
            var options = new NetworkSessionOptions
            {
                AutoReconnect = true,
                MaxReconnectAttempts = 1,
                ReconnectDelay = TimeSpan.FromMilliseconds(10),
                ReceiveTimeout = TimeSpan.FromMilliseconds(100),
                HeartbeatInterval = Timeout.InfiniteTimeSpan
            };
            using var session = new NetworkSession(factory, events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);

            var error = await AwaitAsync(errorCompletion.Task, timeout.Token);
            Assert.That(error.Exception, Is.TypeOf<TimeoutException>());
            await WaitUntilAsync(() => factory.Count == 2 && session.State == NetworkConnectionState.Connected, timeout.Token);
        }

        [Test]
        public void ProtocolRoundTripsVersionsMessageIdsAndKindsWithStrictSizes()
        {
            var payload = new byte[] { 0, 255, 17, 34, 51 };
            var frame = NetworkProtocol.Encode(3, 42, NetworkMessageKind.Normal, payload);
            var message = NetworkProtocol.Decode(frame);

            Assert.AreEqual(3, message.ProtocolVersion);
            Assert.AreEqual(42, message.MessageId);
            Assert.AreEqual(NetworkMessageKind.Normal, message.Kind);
            CollectionAssert.AreEqual(payload, message.Payload);

            var heartbeat = NetworkProtocol.Decode(NetworkProtocol.EncodeHeartbeat(3, 7));
            Assert.AreEqual(NetworkMessageKind.Heartbeat, heartbeat.Kind);
            Assert.AreEqual(7, heartbeat.MessageId);
            Assert.IsEmpty(heartbeat.Payload);

            Assert.Throws<ArgumentOutOfRangeException>(() => NetworkProtocol.Encode(
                3, 0, NetworkMessageKind.Normal, new byte[NetworkProtocol.MaxFrameSize - NetworkProtocol.HeaderSize + 1]));
            Assert.IsFalse(NetworkProtocol.TryDecode(frame.AsSpan(0, NetworkProtocol.HeaderSize - 1), out _, out var truncatedError));
            Assert.That(truncatedError, Is.TypeOf<InvalidDataException>());

            var corrupt = (byte[])frame.Clone();
            BinaryPrimitives.WriteInt32BigEndian(corrupt.AsSpan(8, 4), frame.Length + 1);
            Assert.IsFalse(NetworkProtocol.TryDecode(corrupt, out _, out var lengthError));
            Assert.That(lengthError, Is.TypeOf<InvalidDataException>());
        }

        [Test]
        public async Task SessionFiltersHeartbeatsAndPreservesOpaquePayloadMetadata()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var transport = new LoopbackTransport();
            var received = new TaskCompletionSource<NetworkMessageReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
            var messageCount = 0;
            using var subscription = events.Subscribe<NetworkMessageReceived>(message =>
            {
                Interlocked.Increment(ref messageCount);
                received.TrySetResult(message);
            });
            var options = new NetworkSessionOptions
            {
                ProtocolVersion = 3,
                AutoReconnect = false,
                HeartbeatInterval = TimeSpan.FromMilliseconds(30),
                ReceiveTimeout = TimeSpan.FromSeconds(2)
            };
            using var session = new NetworkSession(new SingleTransportFactory(transport), events, options);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);
            var opaquePayload = new byte[] { 0, 255, 1, 2, 3 };
            await session.SendAsync(77, opaquePayload, timeout.Token);
            await WaitUntilAsync(() => transport.SentPayloads.Any(IsNormalFrame), timeout.Token);

            transport.EnqueueIncoming(NetworkProtocol.Encode(3, 78, NetworkMessageKind.Normal, opaquePayload));
            var message = await AwaitAsync(received.Task, timeout.Token);
            Assert.AreEqual(3, message.ProtocolVersion);
            Assert.AreEqual(78, message.MessageId);
            Assert.AreEqual(NetworkMessageKind.Normal, message.Kind);
            CollectionAssert.AreEqual(opaquePayload, message.Payload);

            var beforeHeartbeat = session.LastReceivedUtc;
            transport.EnqueueIncoming(NetworkProtocol.EncodeHeartbeat(3, 99));
            await WaitUntilAsync(() => session.LastReceivedUtc > beforeHeartbeat, timeout.Token);
            await Task.Delay(50, timeout.Token);
            Assert.AreEqual(1, Volatile.Read(ref messageCount), "Heartbeats must not be published as business messages.");
            await WaitUntilAsync(() => transport.SentPayloads.Any(IsHeartbeatFrame), timeout.Token);
        }

        [Test]
        public async Task NetworkModuleRegistersOfflineLoopbackDefaults()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var events = new EventBus();
            using var services = new ServiceContainer();
            services.RegisterInstance<IEventBus>(events);
            new NetworkModule().ConfigureServices(services);

            Assert.That(services.Resolve<INetworkTransportFactory>(), Is.TypeOf<LoopbackTransportFactory>());
            Assert.AreEqual(NetworkSessionOptions.DefaultProtocolVersion, services.Resolve<NetworkSessionOptions>().ProtocolVersion);
            using var session = services.Resolve<NetworkSession>();
            Assert.AreEqual(NetworkConnectionState.Disconnected, session.State);
            await session.ConnectAsync(new Uri("loopback://local"), timeout.Token);
            Assert.AreEqual(NetworkConnectionState.Connected, session.State);
        }

        private static TcpListener CreateListener()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return listener;
        }

        private static Uri GetEndpoint(TcpListener listener)
            => new($"tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");

        private static async Task WriteFrameAsync(NetworkStream stream, byte[] payload, CancellationToken cancellationToken)
        {
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            await stream.WriteAsync(header, cancellationToken);
            await stream.WriteAsync(payload, cancellationToken);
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

        private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
        {
            while (!condition())
                await Task.Delay(10, cancellationToken);
        }

        private static async Task AwaitAsync(Task task, CancellationToken cancellationToken)
            => await AsyncUtility.WithCancellation(task, cancellationToken);

        private static async Task<T> AwaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
            => await AsyncUtility.WithCancellation(task, cancellationToken);

        private static bool IsNormalFrame(byte[] frame)
            => NetworkProtocol.TryDecode(frame, out var message, out _)
                && message.Kind == NetworkMessageKind.Normal && message.MessageId == 77;

        private static bool IsHeartbeatFrame(byte[] frame)
            => NetworkProtocol.TryDecode(frame, out var message, out _)
                && message.Kind == NetworkMessageKind.Heartbeat;

        private sealed class ControlledTransport : INetworkTransport
        {
            private readonly bool _blockConnect;
            private readonly TaskCompletionSource<bool> _releaseConnect =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _state = (int)NetworkConnectionState.Disconnected;

            public ControlledTransport(bool blockConnect) => _blockConnect = blockConnect;

            public NetworkConnectionState State => (NetworkConnectionState)Volatile.Read(ref _state);
            public Exception? LastError => null;
            public TaskCompletionSource<bool> ConnectStarted { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_blockConnect)
                {
                    ConnectStarted.TrySetResult(true);
                    using (cancellationToken.Register(() => _releaseConnect.TrySetCanceled(cancellationToken)))
                        await _releaseConnect.Task.ConfigureAwait(false);
                }

                Volatile.Write(ref _state, (int)NetworkConnectionState.Connected);
            }

            public void ReleaseConnect() => _releaseConnect.TrySetResult(true);

            public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
                => WaitForCancellationAsync(cancellationToken);

            public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
                => WaitForReceiveCancellationAsync(cancellationToken);

            public void Dispose() => Volatile.Write(ref _state, (int)NetworkConnectionState.Disconnected);

            private static async Task WaitForCancellationAsync(CancellationToken cancellationToken)
                => await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);

            private static async Task<byte[]> WaitForReceiveCancellationAsync(CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return Array.Empty<byte>();
            }
        }

        private sealed class TrackingFactory : INetworkTransportFactory
        {
            private readonly object _gate = new();
            private readonly Func<int, INetworkTransport> _create;
            private readonly List<INetworkTransport> _transports = new();

            public TrackingFactory(Func<int, INetworkTransport> create) => _create = create;

            public int Count
            {
                get { lock (_gate) return _transports.Count; }
            }

            public IReadOnlyList<INetworkTransport> Snapshot()
            {
                lock (_gate)
                    return _transports.ToArray();
            }

            public INetworkTransport Create()
            {
                INetworkTransport transport;
                lock (_gate)
                {
                    transport = _create(_transports.Count);
                    _transports.Add(transport);
                }
                return transport;
            }
        }

        private sealed class RejectingTransport : INetworkTransport
        {
            public NetworkConnectionState State => NetworkConnectionState.Disconnected;
            public Exception? LastError { get; private set; }

            public Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
            {
                var exception = new InvalidOperationException("The test endpoint is offline.");
                LastError = exception;
                return Task.FromException(exception);
            }

            public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
                => throw new InvalidOperationException("Not connected.");

            public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
                => throw new IOException("Not connected.");

            public void Dispose() { }
        }
    }
}
