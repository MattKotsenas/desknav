using System.IO;
using System.Net.Sockets;
using System.Text;

using Desknav.App.DesktopRules;

using Microsoft.Extensions.Time.Testing;

namespace Desknav.App.Tests;

public sealed class KomorebiClientTests
{
    [Theory]
    [InlineData("State", "state")]
    [InlineData("GlobalState", "global-state")]
    public async Task ReadsTheEntireQueryReplyBeforeReturning(string type, string verb)
    {
        using var peer = new Peer();
        using var guard = Guard();
        var request = peer.Client.RunAsync(guard.Token, verb);
        using (var connection = await peer.AcceptAsync(guard.Token))
        {
            Assert.Equal($"{{\"type\":\"{type}\"}}\n", await ReadRequestAsync(connection, guard.Token));
            const string first = "{\"monitors\":{\n";
            var second = "\"elements\":[]},\"padding\":\"" + new string('x', 8192) + "\"}";
            using var stream = new NetworkStream(connection);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(first), guard.Token);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(second), guard.Token);
            connection.Shutdown(SocketShutdown.Send);

            Assert.Equal(first + second, await request.WaitAsync(guard.Token));
        }
    }

    [Fact]
    public async Task PipeRegistrationCanStartReadingBeforeTheCommandConnectionGetsEof()
    {
        using var peer = new Peer();
        using var guard = Guard();
        var request = peer.Client.RunAsync(guard.Token, "subscribe-pipe", "desknav-test");
        using var connection = await peer.AcceptAsync(guard.Token);
        Assert.Equal("{\"type\":\"AddSubscriberPipe\",\"content\":\"desknav-test\"}\n",
            await ReadRequestAsync(connection, guard.Token));

        // A real Komorebi may be blocked writing the seed until the caller begins reading.
        Assert.Equal(string.Empty, await request.WaitAsync(guard.Token));
    }

    [Fact]
    public async Task InvalidSocketPathFailsOnRequestNotClientCreation()
    {
        using var guard = Guard();
        var client = new KomorebiClient(new FakeTimeProvider(), new string('x', 128));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.RunAsync(guard.Token, "state").WaitAsync(guard.Token));
    }

    [Fact]
    public async Task EmptyQueryReplyIsNotAStateSnapshot()
    {
        using var peer = new Peer();
        using var guard = Guard();
        var request = peer.Client.RunAsync(guard.Token, "state");
        using (var connection = await peer.AcceptAsync(guard.Token))
        {
            Assert.Equal("{\"type\":\"State\"}\n", await ReadRequestAsync(connection, guard.Token));
            connection.Shutdown(SocketShutdown.Send);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => request.WaitAsync(guard.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStalledPeerDoesNotHoldTheCallerOrReplayTheCommand(bool callerCancels)
    {
        using var guard = Guard();
        using var cancellation = new CancellationTokenSource();
        using var peer = new Peer();
        var request = peer.Client.RunAsync(cancellation.Token, "focus", "left");
        using var connection = await peer.AcceptAsync(guard.Token);
        Assert.Equal("{\"type\":\"FocusWindow\",\"content\":\"Left\"}\n",
            await ReadRequestAsync(connection, guard.Token));

        peer.Time.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.False(request.IsCompleted);

        if (callerCancels)
        {
            await cancellation.CancelAsync().WaitAsync(guard.Token);
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(guard.Token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        else
        {
            await Task.Run(() => peer.Time.Advance(TimeSpan.FromMilliseconds(1)), guard.Token).WaitAsync(guard.Token);
            await Assert.ThrowsAsync<TimeoutException>(() => request.WaitAsync(guard.Token));
        }

        Assert.False(peer.HasPendingConnection);
    }

    [Fact]
    public async Task ANewRequestCanConnectAfterTheEndpointComesBack()
    {
        using var peer = new Peer(listen: false);
        using var guard = Guard();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            peer.Client.RunAsync(guard.Token, "manage").WaitAsync(guard.Token));

        peer.Listen();
        var request = peer.Client.RunAsync(guard.Token, "manage");
        using (var connection = await peer.AcceptAsync(guard.Token))
        {
            Assert.Equal("{\"type\":\"ManageFocusedWindow\"}\n", await ReadRequestAsync(connection, guard.Token));
            connection.Shutdown(SocketShutdown.Send);
        }

        Assert.Equal(string.Empty, await request.WaitAsync(guard.Token));
    }

    private static async Task<string> ReadRequestAsync(Socket peer, CancellationToken token)
    {
        using var stream = new NetworkStream(peer);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(token);
    }

    private static CancellationTokenSource Guard()
    {
        var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(12));
        return guard;
    }

    private sealed class Peer : IDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly UnixDomainSocketEndPoint _endpoint;

        internal Peer(bool listen = true)
        {
            var path = Path.Combine(Path.GetTempPath(), $"dn-{Guid.NewGuid():N}.sock");
            _endpoint = new UnixDomainSocketEndPoint(path);
            Client = new KomorebiClient(Time, path);
            if (listen)
                Listen();
        }

        internal FakeTimeProvider Time { get; } = new();
        internal KomorebiClient Client { get; }
        internal bool HasPendingConnection => _listener.Poll(0, SelectMode.SelectRead);

        internal void Listen()
        {
            _listener.Bind(_endpoint);
            _listener.Listen();
        }

        internal ValueTask<Socket> AcceptAsync(CancellationToken token) => _listener.AcceptAsync(token);

        public void Dispose()
        {
            _listener.Dispose();
            File.Delete(_endpoint.ToString());
        }
    }
}
