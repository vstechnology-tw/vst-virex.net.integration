using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Virex.NET.Client;
using Virex.NET.Contracts;

namespace Virex.NET.Contracts.Tests;

public sealed class SubscriptionCloseTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public Task CloseJoinsBlockedRead() => CloseJoinsRead();

    [Fact]
    public Task CloseDuringCanReadJoinsRead() => CloseJoinsRead(duringCanRead: true);

    [Fact]
    public Task CloseAfterAckJoinsBlockedRead() => CloseJoinsRead(unsubscribe: true);

    [Fact]
    public Task CloseAfterAckDuringCanReadJoinsRead() => CloseJoinsRead(unsubscribe: true, duringCanRead: true);

    [Fact]
    public Task CancellationJoinsBlockedRead() => CloseJoinsRead(cancel: true);

    [Fact]
    public Task CancellationAfterAckDuringCanReadJoinsRead() =>
        CloseJoinsRead(unsubscribe: true, duringCanRead: true, cancel: true);

    [Fact]
    public Task RealReadFailureReachesCompletionAndClose() => CloseJoinsRead(duringCanRead: true, unreadable: true);

    [Fact]
    public Task CloseRacingPeerResetJoinsRead() => RacePeerReset(cancel: false);

    [Fact]
    public Task CancellationRacingPeerResetJoinsRead() => RacePeerReset(cancel: true);

    [Fact]
    public async Task PeerResetBeforeCloseFaultsCompletionAndClose()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var reader = new VirexTcpEventClient(new VirexClientOptions { TcpPort = ((IPEndPoint)listener.LocalEndpoint).Port });
        using var lifetime = new CancellationTokenSource(Limit);
        var opening = reader.SubscribeAsync(["custom.Alpha"], _ => Assert.Fail("Unexpected event"), cancellationToken: lifetime.Token);
        using var peer = await listener.AcceptTcpClientAsync(lifetime.Token);
        await AcknowledgeAsync(new StreamReader(peer.GetStream()), new StreamWriter(peer.GetStream()) { AutoFlush = true });
        using var subscription = await opening.WaitAsync(Limit);
        peer.Client.LingerState = new LingerOption(true, 0);
        peer.Client.Close();
        var error = await Assert.ThrowsAsync<IOException>(() => subscription.Completion.WaitAsync(Limit));
        Assert.Equal(SocketError.ConnectionReset, Assert.IsType<SocketException>(error.InnerException).SocketErrorCode);
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => subscription.CloseAsync().WaitAsync(Limit)));
    }

    private static async Task RacePeerReset(bool cancel)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var reader = new VirexTcpEventClient(new VirexClientOptions { TcpPort = ((IPEndPoint)listener.LocalEndpoint).Port });
        for (var index = 0; index < 300; index++)
        {
            using var lifetime = new CancellationTokenSource();
            var opening = reader.SubscribeAsync(["custom.Alpha"], _ => Assert.Fail("Unexpected event"), cancellationToken: lifetime.Token);
            var accepting = listener.AcceptTcpClientAsync();
            if (await Task.WhenAny(opening, accepting) == opening) await opening;
            using var peer = await accepting.WaitAsync(Limit);
            var input = new StreamReader(peer.GetStream());
            var output = new StreamWriter(peer.GetStream()) { AutoFlush = true };
            await AcknowledgeAsync(input, output);
            using var subscription = await opening.WaitAsync(Limit);
            peer.Client.LingerState = new LingerOption(true, 0);
            using var start = new Barrier(2);
            var remote = Task.Run(() =>
            {
                Assert.True(start.SignalAndWait(Limit));
                peer.Client.Close();
            });
            Assert.True(start.SignalAndWait(Limit));
            Thread.SpinWait(index % 60 * 20);
            if (cancel) lifetime.Cancel();
            var close = subscription.CloseAsync();
            await remote.WaitAsync(Limit);
            try { await subscription.Completion.WaitAsync(Limit); }
            catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
            {
                Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => close.WaitAsync(Limit)));
                continue;
            }
            await close.WaitAsync(Limit);
        }
    }

    private static async Task AcknowledgeAsync(StreamReader input, StreamWriter output)
    {
        var request = ProtocolJson.Deserialize<EventSubscriptionRequest>((await input.ReadLineAsync().WaitAsync(Limit))!)!;
        await output.WriteLineAsync(ProtocolJson.Serialize(new EventSubscriptionResponse
        {
            RequestId = request.RequestId, Accepted = true, AppId = "app", InstanceId = "instance",
            ConnectionGeneration = "generation", Names = request.Names
        }));
    }

    private static async Task CloseJoinsRead(bool unsubscribe = false, bool duringCanRead = false,
        bool cancel = false, bool unreadable = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var reader = new VirexTcpEventClient(new VirexClientOptions { TcpPort = ((IPEndPoint)listener.LocalEndpoint).Port });
        using var lifetime = new CancellationTokenSource(Limit);
        var opening = reader.SubscribeAsync(["custom.Alpha"], _ => Assert.Fail("Unexpected event"), cancellationToken: lifetime.Token);
        using var peer = await listener.AcceptTcpClientAsync(lifetime.Token);
        using var input = new StreamReader(peer.GetStream());
        using var output = new StreamWriter(peer.GetStream()) { AutoFlush = true };
        await AcknowledgeAsync(input, output);
        using var subscription = await opening.WaitAsync(Limit);
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var client = (TcpClient)typeof(VirexEventSubscription).GetField("_client", fields)!.GetValue(subscription)!;
        using var original = client.GetStream();
        using var stream = new GatedStream(client.Client, duringCanRead);
        typeof(TcpClient).GetField("_dataStream", fields)!.SetValue(client, stream);
        typeof(VirexEventSubscription).GetField("_stream", fields)!.SetValue(subscription, stream);
        if (unsubscribe)
        {
            var barrier = subscription.UnsubscribeAsync(["custom.Alpha"]);
            await AcknowledgeAsync(input, output);
            await barrier.WaitAsync(Limit);
        }
        else
        {
            await output.WriteLineAsync("{}");
        }

        await stream.Entered.Task.WaitAsync(Limit);
        if (unreadable) stream.DisableReads();
        if (cancel) lifetime.Cancel();
        var close = subscription.CloseAsync();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
                Assert.Same(close, subscription.CloseAsync())))).WaitAsync(Limit);
        }
        finally { stream.Release.TrySetResult(); }
        if (unreadable)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => subscription.Completion.WaitAsync(Limit));
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => close.WaitAsync(Limit)));
            return;
        }
        await close.WaitAsync(Limit);
        await subscription.Completion.WaitAsync(Limit);
        Assert.Null(await input.ReadLineAsync().WaitAsync(Limit));
    }

    private sealed class GatedStream(Socket socket, bool duringCanRead) : NetworkStream(socket, ownsSocket: true)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void DisableReads() => Readable = false;

        public override bool CanRead
        {
            get
            {
                if (duringCanRead)
                {
                    Entered.TrySetResult();
                    Release.Task.WaitAsync(Limit).GetAwaiter().GetResult();
                }
                return base.CanRead;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var pending = base.ReadAsync(buffer, offset, count, CancellationToken.None);
            if (!duringCanRead) Entered.TrySetResult();
            return pending;
        }
    }
}
