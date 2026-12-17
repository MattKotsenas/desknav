using System.IO;
using System.Diagnostics;

using Akka.Actor;

using Microsoft.Extensions.Time.Testing;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

namespace Desknav.App.Tests;

public sealed class RexNavigationTests
{
    private static readonly SweepWindowIdentity Rex = new(1, 2, 3);
    private const string Clients = """
        {"clients":[{"connection_state":"connected","info":{"kind":"app"},"principal":{"kind":"windows_peer","pid":3},"client_id":"app:rex"}]}
        """;

    [Fact]
    public async Task ActionCachesClientIdPerProcessAndRequeriesForANewProcess()
    {
        var desktop = new Desktop();
        var transport = new FakeTransport(request => request == "list"
            ? desktop.Foreground.ProcessId == 3
                ? Clients
                : """{"clients":[{"connection_state":"connected","info":{"kind":"app"},"principal":{"kind":"windows_peer","pid":9},"client_id":"app:rex-2"}]}"""
            : "");
        using var rex = new RexDispatch(desktop, transport);
        var token = TestContext.Current.CancellationToken;

        Assert.True(await rex.TryRunAsync(new KeyboardCommand.RexAction(Rex.Handle, "pane.split.right"), token));
        Assert.True(await rex.TryRunAsync(new KeyboardCommand.RexAction(Rex.Handle, "client.tab.next"), token));

        var restarted = new SweepWindowIdentity(10, 11, 9);
        desktop.Foreground = restarted;
        Assert.True(await rex.TryRunAsync(new KeyboardCommand.RexAction(restarted.Handle, "pane.zoom"), token));

        Assert.Equal(
            ["list", "do app:rex pane.split.right", "do app:rex client.tab.next", "list", "do app:rex-2 pane.zoom"],
            transport.Requests);
    }

    [Fact]
    public async Task FocusChangeDuringClientLookupSkipsAction()
    {
        var desktop = new Desktop();
        var transport = new FakeTransport(request =>
        {
            if (request == "list")
                desktop.Foreground = new(4, 5, 6);
            return Clients;
        });
        using var rex = new RexDispatch(desktop, transport);

        Assert.False(await rex.TryRunAsync(
            new KeyboardCommand.RexAction(Rex.Handle, "pane.split.right"), TestContext.Current.CancellationToken));
        Assert.Equal("list", Assert.Single(transport.Requests));
    }

    [Fact]
    public async Task ActionFailureResetsTransportAndCacheWithoutReplaying()
    {
        var desktop = new Desktop();
        var doAttempts = 0;
        var transport = new FakeTransport(request =>
        {
            if (request == "list")
                return Clients;
            if (++doAttempts == 1)
                throw new RexDispatch.RexCommandException("pipe broken");
            return "";
        });
        using var rex = new RexDispatch(desktop, transport);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<RexDispatch.RexCommandException>(() =>
            rex.TryRunAsync(new KeyboardCommand.RexAction(Rex.Handle, "pane.split.right"), token));
        Assert.Equal(1, transport.Resets);

        Assert.True(await rex.TryRunAsync(new KeyboardCommand.RexAction(Rex.Handle, "client.tab.next"), token));
        Assert.Equal(
            ["list", "do app:rex pane.split.right", "list", "do app:rex client.tab.next"],
            transport.Requests);
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"clients":{}}""", true)]
    [InlineData("""{"clients":[{"connection_state":"connected","info":{"kind":"app"},"principal":{"kind":"windows_peer","pid":3},"client_id":null},{"connection_state":"connected","info":{"kind":"app"},"principal":{"kind":"windows_peer","pid":3},"client_id":"app:rex"}]}""", false)]
    public async Task UnusableClientListNeverDispatchesAnAction(string unusable, bool malformed)
    {
        var transport = new FakeTransport(_ => unusable);
        using var rex = new RexDispatch(new Desktop(), transport);
        var action = new KeyboardCommand.RexAction(Rex.Handle, "pane.split.right");
        var token = TestContext.Current.CancellationToken;

        if (malformed)
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => rex.TryRunAsync(action, token));
        else
            Assert.False(await rex.TryRunAsync(action, token));

        Assert.Equal("list", Assert.Single(transport.Requests));
    }

    [Fact]
    public async Task WorkerCrashRestartsOnlyTheWorkerWithoutReplayingTheShortcut()
    {
        var state = new WorkerObservations();
        var system = ActorSystem.Create("rex-restart");
        try
        {
            var supervisor = system.ActorOf(Props.Create(() => new RexNavigationSupervisor(
                Props.Create(() => new FaultingWorker(state)))));
            var crash = new KeyboardCommand.RexAction(Rex.Handle, "pane.split.right");
            var next = new KeyboardCommand.RexAction(Rex.Handle, "client.tab.next");

            supervisor.Tell(crash);
            var crashedWorker = await state.Crashed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            supervisor.Tell(next);
            var (worker, action) = await state.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.NotEqual(crashedWorker, worker);
            Assert.Equal(next, action);
            Assert.Equal([crash, next], state.Attempts);
        }
        finally
        {
            await system.Terminate();
        }
    }

    [Fact]
    public async Task RepeatedCrashesStopTheWorkerButNotItsSupervisor()
    {
        var state = new WorkerObservations();
        var system = ActorSystem.Create("rex-restart-limit");
        var token = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            var supervisor = system.ActorOf(Props.Create(() => new RexNavigationSupervisor(
                Props.Create(() => new FaultingWorker(state)))));
            var crash = new KeyboardCommand.RexAction(Rex.Handle, "pane.split.right");
            supervisor.Tell(crash);
            var worker = await state.Worker.Task.WaitAsync(timeout, token);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = system.ActorOf(Props.Create(() => new Watcher(worker, stopped)));

            for (var i = 0; i < 3; i++)
                supervisor.Tell(crash);

            await stopped.Task.WaitAsync(timeout, token);
            Assert.Equal([crash, crash, crash, crash], state.Attempts);
            var identity = await supervisor.Ask<ActorIdentity>(new Identify("still running"), timeout, token);
            Assert.Equal(supervisor, identity.Subject);
        }
        finally
        {
            await system.Terminate();
        }
    }

    [Fact]
    public async Task TransportCancellationUnblocksAHungChildProcess()
    {
        var time = new FakeTimeProvider();
        using var transport = new RexProcessTransport(time, () => new ProcessStartInfo("cmd.exe", "/c set /p line= && echo OK ready&& findstr ^")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        var token = TestContext.Current.CancellationToken;
        Assert.Equal("ready", await transport.SendAsync("ping", token));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), time);
        var pending = transport.SendAsync("hang", deadline.Token);
        time.Advance(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(3), token));
    }

    [Fact]
    public async Task TransportRecyclesIdleChildProcessBeforeSending()
    {
        var time = new FakeTimeProvider();
        var starts = 0;
        using var transport = new RexProcessTransport(time, () =>
        {
            var id = ++starts;
            return new ProcessStartInfo("cmd.exe", $"/c for /l %i in (1,1,5) do @set /p line= && @echo OK {id}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
        });
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("1", await transport.SendAsync("list", token));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("1", await transport.SendAsync("list", token));

        time.Advance(RexProcessTransport.MaxIdle + TimeSpan.FromSeconds(1));
        Assert.Equal("2", await transport.SendAsync("list", token));
        Assert.Equal(2, starts);
    }

    [Fact]
    public void ResolveExecutablePrefersBinRexExeAndFallsBackToLegacyRexCom()
    {
        var root = Path.Combine("C:", "Local");
        var modern = Path.Combine(root, "Superlogical", "Rex", "bin", "rex.exe");
        var legacy = Path.Combine(root, "Superlogical", "Rex", "rex.com");

        Assert.Equal(modern, RexProcessTransport.ResolveExecutable(root, p => p == modern || p == legacy));
        Assert.Equal(legacy, RexProcessTransport.ResolveExecutable(root, p => p == legacy));
        Assert.Equal(modern, RexProcessTransport.ResolveExecutable(root, _ => false));
    }

    [Fact]
    public void ClassifyImageNameRecognizesModernAndLegacyRexExecutables()
    {
        Assert.Equal(DesktopApp.Rex, KeyboardDesktop.ClassifyImageName("rex.exe"));
        Assert.Equal(DesktopApp.Rex, KeyboardDesktop.ClassifyImageName("rexapp.exe"));
        Assert.Equal(DesktopApp.Rex, KeyboardDesktop.ClassifyImageName("RexApp.EXE"));
        Assert.Equal(DesktopApp.Rex, KeyboardDesktop.ClassifyImageName("rex.exe.old-1797535436281332100"));
        Assert.Equal(DesktopApp.Rex, KeyboardDesktop.ClassifyImageName("rexapp.exe.old-1797535436281332100"));
        Assert.Equal(DesktopApp.Edge, KeyboardDesktop.ClassifyImageName("msedge.exe"));
    }

    private sealed class FakeTransport(Func<string, string> handle) : IRexTransport
    {
        internal List<string> Requests { get; } = [];
        internal int Resets { get; private set; }

        public Task<string> SendAsync(string request, CancellationToken stopping)
        {
            Requests.Add(request);
            return Task.FromResult(handle(request));
        }

        public void Reset() => Resets++;

        public void Dispose()
        {
        }
    }

    private sealed class Watcher : ReceiveActor
    {
        public Watcher(IActorRef actor, TaskCompletionSource stopped)
        {
            Context.Watch(actor);
            Receive<Terminated>(_ => stopped.SetResult());
        }
    }

    private sealed class WorkerObservations
    {
        internal TaskCompletionSource<IActorRef> Worker { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Guid> Crashed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<(Guid, KeyboardCommand.RexAction)> Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<KeyboardCommand.RexAction> Attempts { get; } = [];
    }

    private sealed class FaultingWorker : ReceiveActor
    {
        public FaultingWorker(WorkerObservations state)
        {
            var instance = Guid.NewGuid();
            Receive<KeyboardCommand.RexAction>(action =>
            {
                state.Worker.TrySetResult(Self);
                state.Attempts.Add(action);
                if (action.Action == "pane.split.right")
                {
                    state.Crashed.TrySetResult(instance);
                    throw new InvalidOperationException("Test worker crash after dispatch.");
                }

                state.Completed.SetResult((instance, action));
            });
        }
    }

    private sealed class Desktop : IWindowSweepSurface
    {
        internal SweepWindowIdentity Foreground { get; set; } = Rex;
        public IReadOnlyList<SweepWindow> Enumerate() => throw new NotSupportedException();
        public SweepWindowIdentity? GetForeground() => Foreground;
        public SweepWindowIdentity? GetIdentity(nint handle) => throw new NotSupportedException();
        public void RequestForeground(nint handle) => throw new NotSupportedException();
    }
}
