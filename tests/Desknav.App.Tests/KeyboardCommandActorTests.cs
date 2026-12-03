using System.Collections.Concurrent;

using Akka.Actor;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

using Microsoft.Extensions.Logging.Abstractions;

namespace Desknav.App.Tests;

public sealed class KeyboardCommandActorTests
{
    [Fact]
    public async Task AQueuedCommandCannotStartAfterShutdownBegins()
    {
        using var stopping = new CancellationTokenSource();
        var token = TestContext.Current.CancellationToken;
        var client = new PausedClient();
        var system = ActorSystem.Create("keyboard-stop");
        try
        {
            var actor = system.ActorOf(Props.Create(() => new KeyboardCommandActor(
                new KeyboardDesktop(), new LocalDesktopActions(NullLogger<LocalDesktopActions>.Instance),
                client, new SweepFocusGate(), stopping.Token)));
            actor.Tell(new KeyboardCommand.Komorebi("focus", "left"));
            await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            actor.Tell(new KeyboardCommand.Komorebi("move", "right"));
            stopping.Cancel();
            client.Release.TrySetResult();
            Assert.True(await actor.GracefulStop(TimeSpan.FromSeconds(5)));
            Assert.Equal(["focus"], client.Effects);
        }
        finally
        {
            client.Release.TrySetResult();
            await system.Terminate();
        }
    }

    [Fact]
    public async Task KeyboardCommandDoesNotStartWhileSweepOwnsTemporaryFocus()
    {
        var focusGate = new SweepFocusGate();
        Assert.True(focusGate.TryEnter());
        var client = new PausedClient();
        client.Release.SetResult();
        var system = ActorSystem.Create("keyboard-sweep");
        try
        {
            var actor = system.ActorOf(Props.Create(() => new KeyboardCommandActor(
                new KeyboardDesktop(), new LocalDesktopActions(NullLogger<LocalDesktopActions>.Instance),
                client, focusGate, TestContext.Current.CancellationToken)));
            actor.Tell(new KeyboardCommand.Komorebi("move", "right"));
            Assert.True(await actor.GracefulStop(TimeSpan.FromSeconds(5)));
            Assert.Empty(client.Effects);
        }
        finally
        {
            focusGate.Exit();
            await system.Terminate();
        }
    }

    private sealed class PausedClient() : KomorebiClient(TimeProvider.System)
    {
        internal ConcurrentQueue<string> Effects { get; } = new();
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override async Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments)
        {
            Effects.Enqueue(arguments[0]);
            Started.TrySetResult();
            await Release.Task;
            return "";
        }
    }
}
