using Akka.Actor;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

namespace Desknav.App.Tests;

public sealed class RexNavigationTests
{
    private static readonly SweepWindowIdentity Rex = new(1, 2, 3);
    private const string Clients = """
        {"clients":[{"connection_state":"connected","info":{"kind":"app"},"principal":{"kind":"windows_peer","pid":3},"client_id":"app:rex"}]}
        """;

    [Theory]
    [InlineData("none", true)]
    [InlineData("focus changed", false)]
    [InlineData("second window", false)]
    public async Task ActionRequiresAnUnambiguousForegroundAfterClientLookup(string change, bool dispatch)
    {
        var desktop = new Desktop();
        var requests = new List<string[]>();
        var rex = new RexDispatch(desktop, (_, args) => Run(args));

        Assert.Equal(dispatch, await rex.TryRunAsync(
            new KeyboardCommand.RexAction(Rex.Handle, "pane.split.right"), TestContext.Current.CancellationToken));

        if (dispatch)
            Assert.Collection(requests,
                lookup => Assert.Equal(["client", "ls", "--json"], lookup),
                effect => Assert.Equal(["-C", "app:rex", "do", "pane.split.right"], effect));
        else
            Assert.Equal(["client", "ls", "--json"], Assert.Single(requests));

        Task<string> Run(string[] args)
        {
            requests.Add(args);
            if (change == "focus changed")
                desktop.Foreground = new(4, 5, 6);
            if (change == "second window")
                desktop.Windows.Add(Window(Rex with { Handle = 4 }));
            return Task.FromResult(Clients);
        }
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"clients":{}}""", true)]
    [InlineData("""{"clients":[{"connection_state":"connected","info":{"kind":"app"},"principal":{"kind":"windows_peer","pid":3},"client_id":null},{"connection_state":"connected","info":{"kind":"app"},"principal":{"kind":"windows_peer","pid":3},"client_id":"app:rex"}]}""", false)]
    public async Task UnusableClientListNeverDispatchesAnAction(string unusable, bool malformed)
    {
        var requests = new List<string[]>();
        var rex = new RexDispatch(new Desktop(), (_, args) =>
        {
            requests.Add(args);
            return Task.FromResult(unusable);
        });
        var action = new KeyboardCommand.RexAction(Rex.Handle, "pane.split.right");
        var token = TestContext.Current.CancellationToken;

        if (malformed)
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => rex.TryRunAsync(action, token));
        else
            Assert.False(await rex.TryRunAsync(action, token));

        Assert.Equal(["client", "ls", "--json"], Assert.Single(requests));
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

    private static SweepWindow Window(SweepWindowIdentity identity) =>
        new(identity, "", "", 100, 100, true, false, false, false, false);

    private sealed class Desktop : IWindowSweepSurface
    {
        internal SweepWindowIdentity Foreground { get; set; } = Rex;
        internal List<SweepWindow> Windows { get; } = [Window(Rex)];
        public IReadOnlyList<SweepWindow> Enumerate() => Windows;
        public SweepWindowIdentity? GetForeground() => Foreground;
        public SweepWindowIdentity? GetIdentity(nint handle) => throw new NotSupportedException();
        public void RequestForeground(nint handle) => throw new NotSupportedException();
    }
}
