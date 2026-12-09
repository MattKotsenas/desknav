using System.IO;
using System.IO.Pipes;
using System.Threading.Channels;
using Desknav.App.DesktopRules;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Desknav.App.DesktopRules.KomorebiNotificationJson;

namespace Desknav.App.Tests;

public sealed class KomorebiEventReaderTests
{
    [Fact]
    public async Task DeliversSupportedFramesWithTheirOwnStateAndResetsBetweenPipeSessions()
    {
        using var stop = CreateTestDeadline();
        var client = new PipeClient();
        var observations = Channel.CreateUnbounded<(EventMessage Event, KomorebiState? State)?>();
        var run = CreateReader(client).RunAsync(
            (message, state, token) => observations.Writer.WriteAsync((message, state), token).AsTask(),
            () => observations.Writer.TryWrite(null),
            stop.Token);

        try
        {
            var firstName = await NextCommandAsync(client, "subscribe-pipe", stop.Token);
            Assert.False(observations.Reader.TryRead(out _));
            await using (var first = await ConnectAsync(firstName, stop.Token))
            {
                const string emptyState = """{"monitors":{"focused":0,"elements":[]}}""";
                await WriteFramesAsync(first, stop.Token,
                    "{broken",
                    """{"event":{"type":"\uDEAD"}}""",
                    """{"event":"\uDEAD","state":{"monitors":{"focused":0,"elements":[]}}}""",
                    """{"event":{},"state":{"monitors":{"focused":0,"elements":[]}}}""",
                    """{"event":{"type":3},"state":{"monitors":{"focused":0,"elements":[]}}}""",
                    $$"""{"event":{"type":"AddSubscriberPipe","content":"{{firstName}}"},"state":{{FocusedState}}}""",
                    Frame("Hide", "ObjectHide", 41, emptyState),
                    Frame("Show", "ObjectShow", 42, emptyState),
                    Frame("FocusChange", "SystemForeground", 42,
                        """{"monitors":{"focused":0,"elements":[]},"is_paused":"false"}"""),
                    Frame("FocusChange", "SystemForeground", 42, FocusedState),
                    """{"event":{"type":"FocusChange"},"state":{"monitors":{"focused":0,"elements":[]}}}""",
                    """{"event":{"type":"FocusChange","content":null},"state":{"monitors":{"focused":0,"elements":[]}}}""",
                    """{"event":{"type":"Show","content":[]},"state":{"monitors":{"focused":0,"elements":[]}}}""",
                    """{"event":{"type":"Show","content":["ObjectShow",{"hwnd":0}]},"state":{"monitors":{"focused":0,"elements":[]}}}""",
                    """{"event":{"content":["ObjectShow",{"hwnd":44}],"type":"Show"}}""",
                    """{"event":{"type":"TogglePause"},"state":{"is_paused":true,"monitors":{"focused":0,"elements":[]}}}""",
                    """{"event":"TogglePause","state":{"is_paused":false,"monitors":{"focused":0,"elements":[]}}}""",
                    """{"event":{"type":"Destroy","content":["ObjectDestroy",{"hwnd":42}]}}""",
                    $$"""{"event":{"type":"MoveContainerToMonitorNumber","content":1},"state":{{FocusedState}}}""");

                var subscribed = await NextNotificationAsync();
                Assert.IsType<AddSubscriberPipe>(subscribed.Event);
                Assert.Equal((nint)42, subscribed.State?.FocusedHandle);

                var show = await NextNotificationAsync();
                var window = Assert.IsType<Show>(show.Event).Window;
                Assert.Equal(new KomorebiWindow(42, "ms-teams.exe", "Meeting"), window);
                Assert.Empty(Assert.IsType<KomorebiState>(show.State).TrackedHandles);

                var focus = await NextNotificationAsync();
                Assert.Equal(window, Assert.IsType<FocusChange>(focus.Event).Window);
                var state = Assert.IsType<KomorebiState>(focus.State);
                Assert.Equal((nint)42, state.FocusedHandle);
                Assert.True(state.TrackedHandles.SetEquals([(nint)42]));

                var typeLast = await NextNotificationAsync();
                Assert.Equal((nint)44, Assert.IsType<Show>(typeLast.Event).Window.Handle);
                Assert.Null(typeLast.State);

                var paused = await NextNotificationAsync();
                Assert.IsType<TogglePause>(paused.Event);
                Assert.True(paused.State?.IsPaused);

                var resumed = await NextNotificationAsync();
                Assert.IsType<TogglePause>(resumed.Event);
                Assert.False(resumed.State?.IsPaused);

                var destroy = await NextNotificationAsync();
                Assert.Equal((nint)42, Assert.IsType<Destroy>(destroy.Event).Window.Handle);
                Assert.Null(destroy.State);

                var moved = await NextNotificationAsync();
                Assert.Equal(1, Assert.IsType<MoveToMonitor>(moved.Event).MonitorIndex);
                Assert.Equal((nint)42, moved.State?.FocusedHandle);
            }

            Assert.Null(await observations.Reader.ReadAsync(stop.Token));
            Assert.Equal(firstName, await NextCommandAsync(client, "unsubscribe-pipe", stop.Token));
            var secondName = await NextCommandAsync(client, "subscribe-pipe", stop.Token);
            Assert.NotEqual(firstName, secondName);

            await using var second = await ConnectAsync(secondName, stop.Token);
            await WriteFramesAsync(second, stop.Token,
                """{"event":{"type":"FutureEvent","content":{"unknown":"format"}},"state":{"monitors":{"focused":0,"elements":[]}}}""",
                Frame("Show", "ObjectShow", 43, null));
            var seed = await NextNotificationAsync();
            Assert.IsType<EventMessage>(seed.Event);
            Assert.NotNull(seed.State);

            var next = await NextNotificationAsync();
            Assert.Equal((nint)43, Assert.IsType<Show>(next.Event).Window.Handle);
            Assert.Null(next.State);

            Assert.False(client.Commands.Reader.TryPeek(out _));
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Null(await observations.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(secondName, await NextCommandAsync(client, "unsubscribe-pipe", TestContext.Current.CancellationToken));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        async Task<(EventMessage Event, KomorebiState? State)> NextNotificationAsync() =>
            Assert.NotNull(await observations.Reader.ReadAsync(stop.Token));
    }

    [Fact]
    public async Task FailedSubscribeIsCleanedUpAndStoppingWhileWaitingUnsubscribesTheRetry()
    {
        using var stop = CreateTestDeadline();
        var client = new PipeClient(failFirstSubscribe: true);
        var run = CreateReader(client).RunAsync(
            (_, _, _) => throw new InvalidOperationException("No pipe writer connected."),
            () => { },
            stop.Token);

        try
        {
            var firstName = await NextCommandAsync(client, "subscribe-pipe", stop.Token);
            Assert.Equal(firstName, await NextCommandAsync(client, "unsubscribe-pipe", stop.Token));
            var retryName = await NextCommandAsync(client, "subscribe-pipe", stop.Token);
            Assert.NotEqual(firstName, retryName);

            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(retryName, await NextCommandAsync(client, "unsubscribe-pipe", TestContext.Current.CancellationToken));
            Assert.False(client.Commands.Reader.TryPeek(out _));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task MissingPipeConnectionTimesOutAndRetriesOnTheInjectedClock()
    {
        using var stop = CreateTestDeadline();
        var client = new PipeClient();
        var time = new ObservableClock();
        var reader = new KomorebiEventReader(client, NullLogger<KomorebiEventReader>.Instance, time);
        var run = reader.RunAsync(
            (_, _, _) => throw new InvalidOperationException("No pipe writer connected."),
            () => { },
            stop.Token);

        try
        {
            var firstName = await NextCommandAsync(client, "subscribe-pipe", stop.Token);
            var connectionTimedOut = await time.GetTimerSignalAsync(TimeSpan.FromSeconds(5), stop.Token);
            time.Advance(TimeSpan.FromMilliseconds(4999));
            Assert.False(connectionTimedOut.IsCompleted);
            Assert.False(client.Commands.Reader.TryPeek(out _));

            time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(firstName, await NextCommandAsync(client, "unsubscribe-pipe", stop.Token));
            var retryElapsed = await time.GetTimerSignalAsync(TimeSpan.FromMilliseconds(250), stop.Token);
            time.Advance(TimeSpan.FromMilliseconds(249));
            Assert.False(retryElapsed.IsCompleted);
            Assert.False(client.Commands.Reader.TryPeek(out _));

            time.Advance(TimeSpan.FromMilliseconds(1));
            var secondName = await NextCommandAsync(client, "subscribe-pipe", stop.Token);
            Assert.NotEqual(firstName, secondName);
            stop.Cancel();
            Assert.Equal(secondName, await NextCommandAsync(client, "unsubscribe-pipe", TestContext.Current.CancellationToken));
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    private sealed class ObservableClock : FakeTimeProvider
    {
        private readonly Channel<(TimeSpan Delay, Task Fired)> _timers =
            Channel.CreateUnbounded<(TimeSpan Delay, Task Fired)>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timer = base.CreateTimer(value =>
            {
                fired.TrySetResult();
                callback(value);
            }, state, dueTime, period);
            _timers.Writer.TryWrite((dueTime, fired.Task));
            return timer;
        }

        // Synchronize with timer registration without waiting for wall-clock time.
        public async Task<Task> GetTimerSignalAsync(TimeSpan delay, CancellationToken token)
        {
            while (true)
            {
                var timer = await _timers.Reader.ReadAsync(token);
                if (timer.Delay == delay)
                    return timer.Fired;
            }
        }
    }

    private static KomorebiEventReader CreateReader(KomorebiClient client) =>
        new(client, NullLogger<KomorebiEventReader>.Instance, TimeProvider.System);

    private static CancellationTokenSource CreateTestDeadline()
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        return stop;
    }

    private static async Task<string> NextCommandAsync(PipeClient client, string expected, CancellationToken token)
    {
        var command = await client.Commands.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(expected, command.Verb);
        return command.PipeName;
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string name, CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(token);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    private static async Task WriteFramesAsync(Stream pipe, CancellationToken token, params string[] frames)
    {
        await using var writer = new StreamWriter(pipe, leaveOpen: true);
        foreach (var frame in frames)
        {
            await writer.WriteLineAsync(frame.AsMemory(), token);
        }

        await writer.FlushAsync(token);
    }

    private static string Frame(string kind, string reason, long handle, string? state) =>
        FormattableString.Invariant($$"""
            {"event":{"type":"{{kind}}","content":["{{reason}}",{"hwnd":{{handle}},"exe":"ms-teams.exe","title":"Meeting"}]},"state":{{state ?? "null"}}}
            """);

    private const string FocusedState = """{"monitors":{"focused":0,"elements":[{"workspaces":{"focused":0,"elements":[{"layer":"Floating","containers":{"focused":0,"elements":[]},"floating_windows":{"focused":0,"elements":[{"hwnd":42,"exe":"ms-teams.exe","title":"Meeting"}]}}]}}]}}""";

    private sealed class PipeClient(bool failFirstSubscribe = false) : KomorebiClient(TimeProvider.System)
    {
        private bool _failFirstSubscribe = failFirstSubscribe;

        public Channel<(string Verb, string PipeName)> Commands { get; } = Channel.CreateUnbounded<(string, string)>();

        internal override Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Writer.TryWrite((arguments[0], arguments[1]));
            if (arguments[0] == "subscribe-pipe" && _failFirstSubscribe)
            {
                _failFirstSubscribe = false;
                throw new InvalidOperationException("The command may have reached Komorebi.");
            }

            return Task.FromResult(string.Empty);
        }
    }
}
