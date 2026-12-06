using System.Threading.Channels;

using Akka.Actor;
using Akka.Event;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

namespace Desknav.App.Tests;

public sealed class TeamsCallActorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownRejectsNewTeamsCommands(bool join)
    {
        using var stopping = new CancellationTokenSource();
        var system = ActorSystem.Create("teams-admission");
        var log = ObserveLog(system);
        var effects = 0;
        Func<Task<string>> invoke = () =>
        {
            Interlocked.Increment(ref effects);
            return Task.FromResult("invoked");
        };
        try
        {
            var actor = system.ActorOf(Props.Create(() => new TeamsCallActor(
                _ => invoke(), (_, _) => invoke(), TimeProvider.System, stopping.Token)));
            stopping.Cancel();

            KeyboardCommand command = join ? new KeyboardCommand.JoinTeamsCall(42) : new KeyboardCommand.LeaveTeamsCall();
            actor.Tell(command);

            var action = join ? "join" : "hang-up";
            var outcome = await ReadOutcome(log, action);
            Assert.Equal(0, Volatile.Read(ref effects));
            Assert.Contains("application is stopping", outcome);
        }
        finally
        {
            await system.Terminate();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunningAttemptObservesApplicationOrActorStop(bool applicationStop)
    {
        using var stopping = new CancellationTokenSource();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInvoke = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = ActorSystem.Create("teams-running");
        var log = ObserveLog(system);
        Func<nint, CancellationToken, Task<string>> invoke = (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            started.SetResult(token);
            return releaseInvoke.Task;
        };
        try
        {
            var actor = system.ActorOf(Props.Create(() => new TeamsCallActor(
                _ => Task.FromResult("unexpected hang-up"), invoke, TimeProvider.System, stopping.Token)));
            actor.Tell(new KeyboardCommand.JoinTeamsCall(42));
            var token = await started.Task.WaitAsync(timeout.Token);
            Assert.False(token.IsCancellationRequested);

            if (applicationStop)
                stopping.Cancel();
            else
                Assert.True(await actor.GracefulStop(TimeSpan.FromSeconds(10)));

            Assert.True(token.IsCancellationRequested);

            // An admitted UIA invocation returns its own outcome after shutdown starts.
            releaseInvoke.SetResult("invoked");
            if (applicationStop)
                Assert.Equal("Teams join: invoked.", await ReadOutcome(log, "join"));
        }
        finally
        {
            releaseInvoke.TrySetResult("released");
            await system.Terminate();
        }
    }

    private static ChannelReader<Info> ObserveLog(ActorSystem system)
    {
        var events = Channel.CreateUnbounded<Info>();
        var listener = system.ActorOf(Props.Create(() => new LogListener(events.Writer)));
        system.EventStream.Subscribe(listener, typeof(Info));
        return events.Reader;
    }

    private static async Task<string> ReadOutcome(ChannelReader<Info> events, string action)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var entry = await events.ReadAsync(timeout.Token);
            var message = entry.Message.ToString() ?? "";
            if (message.StartsWith($"Teams {action}:", StringComparison.Ordinal))
                return message;
        }
    }

    private sealed class LogListener : ReceiveActor
    {
        public LogListener(ChannelWriter<Info> events) =>
            Receive<Info>(entry => events.TryWrite(entry));
    }
}
