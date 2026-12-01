#nullable enable

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Net;
using NUnit.Framework;

namespace Frame.Tests
{
    public sealed class UdpTransportTests
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

        [Test]
        public async Task UdpRoundTripsDatagramsIncludingEmptyPayloads()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var server = CreateServer();
            using var transport = new UdpTransport();
            await transport.ConnectAsync(GetEndpoint(server), timeout.Token);

            var outbound = new byte[] { 1, 2, 3, 4 };
            await transport.SendAsync(outbound, timeout.Token);
            var incoming = await AwaitAsync(server.ReceiveAsync(), timeout.Token);
            CollectionAssert.AreEqual(outbound, incoming.Buffer);

            var reply = new byte[] { 9, 8, 7 };
            await server.SendAsync(reply, reply.Length, incoming.RemoteEndPoint);
            CollectionAssert.AreEqual(reply, await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));

            await server.SendAsync(Array.Empty<byte>(), 0, incoming.RemoteEndPoint);
            var empty = await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token);
            Assert.IsEmpty(empty);
        }

        [Test]
        public async Task UdpQueueOverflowDropsNewDatagramsWithoutDisconnecting()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var server = CreateServer();
            using var transport = new UdpTransport(maxReceiveMessages: 1, maxReceiveBytes: 4);
            await transport.ConnectAsync(GetEndpoint(server), timeout.Token);

            await transport.SendAsync(new byte[] { 1, 2, 3, 4 }, timeout.Token);
            var incoming = await AwaitAsync(server.ReceiveAsync(), timeout.Token);
            await server.SendAsync(new byte[] { 1, 2, 3, 4 }, 4, incoming.RemoteEndPoint);
            await WaitUntilAsync(() => transport.ReceiveQueueCount == 1, timeout.Token);
            await server.SendAsync(new byte[] { 5, 6, 7, 8 }, 4, incoming.RemoteEndPoint);
            await WaitUntilAsync(() => transport.DroppedReceiveMessages == 1, timeout.Token);

            Assert.AreEqual(NetworkConnectionState.Connected, transport.State);
            Assert.AreEqual(1, transport.ReceiveQueueCount);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 },
                await AwaitAsync(transport.ReceiveAsync(timeout.Token), timeout.Token));
        }

        [Test]
        public async Task UdpRejectsOversizedDatagramsAndDisposeWakesReceiver()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var server = CreateServer();
            using var transport = new UdpTransport(maxDatagramSize: 8);
            await transport.ConnectAsync(GetEndpoint(server), timeout.Token);

            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => transport.SendAsync(new byte[9], timeout.Token));
            var pendingReceive = transport.ReceiveAsync(timeout.Token);
            transport.Dispose();

            Assert.CatchAsync<IOException>(async () => await AwaitAsync(pendingReceive, timeout.Token));
            Assert.AreEqual(NetworkConnectionState.Disconnected, transport.State);
        }

        [Test]
        public void UdpRejectsNonUdpEndpoints()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            using var transport = new UdpTransport();

            Assert.ThrowsAsync<ArgumentException>(() => transport.ConnectAsync(new Uri("tcp://127.0.0.1:1"), timeout.Token));
            Assert.AreEqual(NetworkConnectionState.Disconnected, transport.State);
        }

        private static UdpClient CreateServer()
        {
            var client = new UdpClient(AddressFamily.InterNetwork);
            client.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return client;
        }

        private static IPEndPoint GetLocalEndpoint(UdpClient client) => (IPEndPoint)client.Client.LocalEndPoint!;

        private static Uri GetEndpoint(UdpClient client)
            => new($"udp://{GetLocalEndpoint(client).Address}:{GetLocalEndpoint(client).Port}");

        private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
        {
            while (!condition())
                await Task.Delay(10, cancellationToken);
        }

        private static async Task AwaitAsync(Task task, CancellationToken cancellationToken)
            => await AsyncUtility.WithCancellation(task, cancellationToken);

        private static async Task<T> AwaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
            => await AsyncUtility.WithCancellation(task, cancellationToken);
    }
}
