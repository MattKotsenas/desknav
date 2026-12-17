using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane.Diagnostics;
using Desknav.ControlPlane;
using System.Threading.Channels;
using System.Windows.Threading;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using SharpHook.Data;
using SharpHook.Simulation;

namespace Desknav.App.Tests;

public sealed partial class DesktopOverlayTests
{
    [DesktopFact]
    public async Task RealHookSwallowsShortcutsWithoutWaitingForTheirEffects()
    {
        Assert.True(Environment.UserInteractive, "Run desktop smoke in a logged-in Windows session.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var terminal = Start("Desknav.UIAutomation.Fixture", reportKeys: true);
        using var other = Start("Desknav.UIAutomation.Fixture", reportKeys: true);
        var desktop = new RecordingKeyboardDesktop();
        var komorebi = new PausedSweepClient();

        try
        {
            var terminalWindow = await ReadFixtureWindow(terminal);
            var otherWindow = await ReadFixtureWindow(other);
            desktop.TerminalWindow = terminalWindow;
            desktop.TeamsWindow = otherWindow;

            using var host = DesknavRuntime
                .CreateHostBuilder([], Dispatcher.CurrentDispatcher)
                .ConfigureServices((_, services) =>
                {
                    services.AddSingleton<KeyboardDesktop>(desktop);
                    services.AddSingleton<KomorebiClient>(komorebi);
                    services.AddSingleton(provider => new WindowModeBorder(
                        new WindowModeBorderTests.RecordingClient(),
                        provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<WindowModeBorder>>(),
                        provider.GetRequiredService<TimeProvider>()));
                })
                .Build();
            await host.StartAsync(token);
            try
            {
                await host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single().Ready.WaitAsync(token);

                await Focus(terminalWindow);
                Tap(terminalWindow, KeyCode.VcCapsLock, KeyCode.VcF, KeyCode.VcH);
                Assert.Equal("focus-left", await komorebi.Effects.Reader.ReadAsync(token));
                Assert.Equal(terminalWindow, await desktop.EntryWindows.Reader.ReadAsync(token));

                Tap(terminalWindow, KeyCode.VcX);
                await ReadTyping(terminal);
                await CheckPointer(terminalWindow);
                komorebi.FinishFocus.SetResult();

                Tap(terminalWindow, KeyCode.VcCapsLock, KeyCode.VcA, KeyCode.VcR);
                await komorebi.ReadingState.Task.WaitAsync(token);
                Assert.Equal(terminalWindow, await desktop.EntryWindows.Reader.ReadAsync(token));
                Tap(terminalWindow, KeyCode.VcX);
                await ReadTyping(terminal);
                Tap(terminalWindow, KeyCode.VcCapsLock, KeyCode.VcF, KeyCode.VcH);
                Assert.Equal("focus-left", await komorebi.Effects.Reader.ReadAsync(token));
                Assert.Equal(terminalWindow, await desktop.EntryWindows.Reader.ReadAsync(token));
                Assert.False(komorebi.Retiled.Task.IsCompleted);
                komorebi.FinishState.SetResult();
                await komorebi.Retiled.Task.WaitAsync(token);

                Tap(terminalWindow, KeyCode.VcCapsLock);
                Assert.Equal(terminalWindow, await desktop.EntryWindows.Reader.ReadAsync(token));

                await Focus(otherWindow);
                Tap(otherWindow, KeyCode.VcL, KeyCode.VcX);
                await ReadTyping(other);
                Tap(otherWindow, KeyCode.VcCapsLock, KeyCode.VcF, KeyCode.VcH);
                Assert.Equal("focus-left", await komorebi.Effects.Reader.ReadAsync(token));
                Tap(otherWindow, KeyCode.VcX);
                await ReadTyping(other);

                await Focus(terminalWindow);
                Tap(terminalWindow, KeyCode.VcCapsLock, KeyCode.VcF, KeyCode.VcEscape, KeyCode.VcX);
                await ReadTyping(terminal);
                Assert.False(komorebi.Effects.Reader.TryRead(out _));

                Tap(terminalWindow, KeyCode.VcCapsLock, KeyCode.VcCapsLock, KeyCode.VcF, KeyCode.VcH);
                Assert.Equal("focus-left", await komorebi.Effects.Reader.ReadAsync(token));
                await Focus(otherWindow);
                Tap(otherWindow, KeyCode.VcJ, KeyCode.VcD, KeyCode.VcK, KeyCode.VcCapsLock, KeyCode.VcX);
                Assert.Equal("focus-down", await komorebi.Effects.Reader.ReadAsync(token));
                Assert.Equal("move-up", await komorebi.Effects.Reader.ReadAsync(token));
                await ReadTyping(other);

                Tap(otherWindow, KeyCode.VcCapsLock, KeyCode.VcC);
                await ReadKeys(other, "down:LeftCtrl", "down:LeftShift", "down:O", "up:O", "up:LeftShift", "up:LeftCtrl");
                await Focus(terminalWindow);
                await CheckPointerStopsWhenShutdownStarts(host, terminalWindow);
            }
            finally
            {
                komorebi.FinishFocus.TrySetResult();
                await host.StopAsync();
            }

            // The exact same reserved keys should reach the fixture after detach.
            Tap(terminalWindow, KeyCode.VcF, KeyCode.VcX);
            Assert.Equal("down:F", await terminal.StandardOutput.ReadLineAsync(token));
            Assert.Equal("up:F", await terminal.StandardOutput.ReadLineAsync(token));
            await ReadTyping(terminal);

            var native = new KeyboardDesktop();
            Assert.Equal(new ForegroundWindow(terminalWindow, DesktopApp.Other), native.ReadForeground());

            // Output uses the same L as the trigger, so verify native Terminal
            // emission with the test hook detached. Only the test hook captures
            // injected input; a live hook ignores it.
            native.SendShortcut(new KeyboardCommand.AppShortcut(terminalWindow,
                new(KeyboardKey.B, ShortcutModifiers.Control), new ShortcutChord(KeyboardKey.L)));
            await ReadKeys(terminal, "down:LeftCtrl", "down:B", "up:B", "up:LeftCtrl", "down:L", "up:L");

            // A shortcut to a non-foreground fixture must emit nothing.
            native.SendShortcut(new KeyboardCommand.AppShortcut(otherWindow, new(KeyboardKey.F8)));
            Tap(terminalWindow, KeyCode.VcX);
            await ReadTyping(terminal);

            using var simulator = EventSimulator.Create("Desknav modifier smoke");
            Assert.Equal(UioHookResult.Success, simulator.SimulateKeyPress(KeyCode.VcLeftShift));
            try
            {
                await ReadKeys(terminal, "down:LeftShift");
                // Plain CodeFlow function keys retain the physical modifier.
                native.SendShortcut(new KeyboardCommand.AppShortcut(terminalWindow, new(KeyboardKey.F8)));
                await ReadKeys(terminal, "down:F8", "up:F8");
            }
            finally
            {
                simulator.SimulateKeyRelease(KeyCode.VcLeftShift);
            }
            await ReadKeys(terminal, "up:LeftShift");
        }
        finally
        {
            await StopAsync(other);
            await StopAsync(terminal);
        }

        async Task CheckPointerStopsWhenShutdownStarts(IHost host, nint window)
        {
            var clicks = new ConcurrentQueue<bool>();
            var firstClick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseClick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            desktop.OnClick = right =>
            {
                clicks.Enqueue(right);
                if (!right)
                {
                    firstClick.TrySetResult();
                    releaseClick.Task.WaitAsync(token).GetAwaiter().GetResult();
                }
            };

            try
            {
                Tap(window, KeyCode.VcCapsLock, KeyCode.VcSpace, KeyCode.VcSemicolon);
                await firstClick.Task.WaitAsync(token);
                Assert.Equal([false], clicks);
                Tap(window, KeyCode.VcQuote);
                var service = host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single();

                // Signal the host but do not call StopAsync until the hook and
                // pointer worker have themselves observed ApplicationStopping.
                host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                releaseClick.SetResult();
                await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.Equal([false], clicks);
            }
            finally
            {
                releaseClick.TrySetResult();
            }
        }

        async Task CheckPointer(nint window)
        {
            var bounds = await ReadDesktopAsync(
                () => System.Windows.Automation.AutomationElement.FromHandle(window).Current.BoundingRectangle,
                token);
            var center = new Point((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
            var original = System.Windows.Forms.Cursor.Position;
            using var simulator = EventSimulator.Create("Desknav pointer smoke");
            KeyCode? heldKey = null;

            try
            {
                System.Windows.Forms.Cursor.Position = center;
                Assert.Equal(center, System.Windows.Forms.Cursor.Position);
                Tap(window, KeyCode.VcCapsLock, KeyCode.VcSpace);
                Assert.Equal(window, await desktop.EntryWindows.Reader.ReadAsync(token));
                Assert.Equal(UioHookResult.Success, simulator.SimulateKeyPress(KeyCode.VcL));
                heldKey = KeyCode.VcL;
                await ObserveAsync(() => System.Windows.Forms.Cursor.Position.X >= center.X + 5,
                    "Held L did not move the pointer while the Komorebi command was blocked.", token);
                Assert.Equal(UioHookResult.Success, simulator.SimulateKeyRelease(KeyCode.VcL));
                heldKey = null;
                await AssertPointerStops();

                System.Windows.Forms.Cursor.Position = center;
                Tap(window, KeyCode.VcComma);
                Assert.Equal("wheel:120", await terminal.StandardOutput.ReadLineAsync(token));
                Tap(window, KeyCode.VcU);
                Assert.Equal("horizontal-wheel:-120", await terminal.StandardOutput.ReadLineAsync(token));
                Tap(window, KeyCode.VcO);
                Assert.Equal("horizontal-wheel:120", await terminal.StandardOutput.ReadLineAsync(token));
                Tap(window, KeyCode.VcSemicolon);
                Assert.Equal("mouse-down:Left", await terminal.StandardOutput.ReadLineAsync(token));
                Assert.Equal("mouse-up:Left", await terminal.StandardOutput.ReadLineAsync(token));
                Tap(window, KeyCode.VcQuote);
                Assert.Equal("mouse-down:Right", await terminal.StandardOutput.ReadLineAsync(token));
                Assert.Equal("mouse-up:Right", await terminal.StandardOutput.ReadLineAsync(token));

                Assert.Equal(UioHookResult.Success, simulator.SimulateKeyPress(KeyCode.VcH));
                heldKey = KeyCode.VcH;
                await ObserveAsync(() => System.Windows.Forms.Cursor.Position.X <= center.X - 5,
                    "Held H did not move the pointer left.", token);
                Tap(window, KeyCode.VcEscape, KeyCode.VcX);
                await ReadTyping(terminal);
                // Escape must stop the pointer even while H remains pressed.
                await AssertPointerStops();
            }
            finally
            {
                if (heldKey is { } key)
                    simulator.SimulateKeyRelease(key);
                System.Windows.Forms.Cursor.Position = original;
            }

            async Task AssertPointerStops()
            {
                // Leave room for an already submitted OS event, then observe
                // for several movement intervals away from a screen edge.
                await Task.Delay(32, token);
                var stopped = System.Windows.Forms.Cursor.Position;
                Assert.InRange(stopped.X, center.X - 100, center.X + 100);
                var observation = Stopwatch.StartNew();
                do
                {
                    await Task.Delay(12, token);
                    Assert.Equal(stopped, System.Windows.Forms.Cursor.Position);
                }
                while (observation.ElapsedMilliseconds < 100);
            }
        }

        async Task<nint> ReadFixtureWindow(Process fixture)
        {
            var ready = await fixture.StandardOutput.ReadLineAsync(token);
            var window = fixture.MainWindowHandle;
            Assert.NotEqual(nint.Zero, window);
            Assert.Equal($"{window.ToInt64()} {fixture.Id}", ready);
            return window;
        }

        async Task Focus(nint window)
        {
            _ = SetForegroundWindow(window);
            await ObserveAsync(
                () => GetForegroundWindow() == window,
                "The hook fixture could not take foreground focus.",
                token);
        }

        Task ReadTyping(Process fixture) => ReadKeys(fixture, "down:X", "up:X");

        async Task ReadKeys(Process fixture, params string[] keys)
        {
            foreach (var key in keys)
                Assert.Equal(key, await fixture.StandardOutput.ReadLineAsync(token));
        }
    }

    [DesktopFact]
    public Task RealHookSelectsAnOnScreenHintAndMovesWithoutClicking() =>
        ExerciseHintRoundAsync(trace: false, nameof(RealHookSelectsAnOnScreenHintAndMovesWithoutClicking));

    [DesktopFact]
    public Task RealHookExportsHintStagesAndKeyEvents() =>
        ExerciseHintRoundAsync(trace: true, nameof(RealHookExportsHintStagesAndKeyEvents));

    private async Task ExerciseHintRoundAsync(bool trace, string testName)
    {
        Assert.True(Environment.UserInteractive, "Run desktop smoke in a logged-in Windows session.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var fixture = Start("Desknav.UIAutomation.Fixture", reportKeys: true);
        await using var receiver = trace ? new DesktopTraceReceiver() : null;
        var spans = new ConcurrentQueue<Activity>();
        using var listener = trace
            ? new ActivityListener
            {
                ShouldListenTo = source => source.Name == DesknavTrace.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = spans.Enqueue,
            }
            : null;
        if (listener is not null)
            ActivitySource.AddActivityListener(listener);

        var pointStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new RecordingKeyboardDesktop
        {
            BeforeHintPoint = () =>
            {
                pointStarted.SetResult();
                releasePoint.Task.WaitAsync(token).GetAwaiter().GetResult();
            },
        };
        var dispatcherReady = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            dispatcherReady.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await dispatcherReady.Task.WaitAsync(token);
        var originalCursor = System.Windows.Forms.Cursor.Position;
        try
        {
            var ready = await fixture.StandardOutput.ReadLineAsync(token);
            var window = fixture.MainWindowHandle;
            Assert.NotEqual(nint.Zero, window);
            Assert.Equal($"{window.ToInt64()} {fixture.Id}", ready);
            _ = SetForegroundWindow(window);
            await ObserveAsync(() => GetForegroundWindow() == window, "The hint fixture could not take focus.", token);

            var fixtureBounds = await ReadDesktopAsync(
                () => System.Windows.Automation.AutomationElement.FromHandle(window).Current.BoundingRectangle,
                token);
            var host = DesknavRuntime
                .CreateHostBuilder(trace ? ["--trace"] : [], dispatcher)
                .ConfigureAppConfiguration((_, configuration) => receiver?.Configure(configuration))
                .ConfigureServices(services => services.AddSingleton<KeyboardDesktop>(desktop))
                .Build();
            using (host)
            {
                await host.StartAsync(token);
                try
                {
                    await host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single().Ready.WaitAsync(token);
                    var publication = host.Services.GetRequiredService<KeyboardHintPublication>();
                    var labelsBeforeOpening = await ReadDesktopAsync(
                        () => VisibleText(Environment.ProcessId, fixtureBounds), token);
                    Assert.Empty(labelsBeforeOpening);
                    Tap(window, KeyCode.VcCapsLock, KeyCode.VcSpace, KeyCode.VcF);
                    await ObserveAsync(
                        () =>
                        {
                            if (host.Services.GetRequiredService<RuntimeOutcome>().Failure is { } failure)
                                throw new InvalidOperationException("Desknav failed before confirming the hint map.", failure);
                            return publication.Read() is not null;
                        },
                        "No confirmed target map was published.",
                        token);
                    var map = Assert.IsType<TargetMap>(publication.Read());
                    var label = map.Targets.First();
                    var shown = await ReadDesktopAsync(() => VisibleText(Environment.ProcessId, fixtureBounds), token);
                    Assert.Contains(label.Label.Value, shown);
                    Assert.Equal(window, GetForegroundWindow());
                    CaptureScreenshot(fixtureBounds, $"{testName}-labels.png");

                    var bounds = label.Target.Bounds;
                    var destination = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                    var start = new Point((int)fixtureBounds.Left + 1, (int)fixtureBounds.Top + 1);
                    Assert.NotEqual(destination, start);
                    System.Windows.Forms.Cursor.Position = start;
                    Assert.Equal(start, System.Windows.Forms.Cursor.Position);

                    Tap(window, label.Label.Value.Select(c => Enum.Parse<KeyCode>($"Vc{char.ToUpperInvariant(c)}")).ToArray());
                    await pointStarted.Task.WaitAsync(token);
                    Assert.Equal(start, System.Windows.Forms.Cursor.Position);
                    Assert.Contains(label.Label.Value,
                        await ReadDesktopAsync(() => VisibleText(Environment.ProcessId, fixtureBounds), token));
                    releasePoint.SetResult();

                    await ObserveAsync(
                        () => System.Windows.Forms.Cursor.Position == destination
                            && VisibleText(Environment.ProcessId, fixtureBounds).Count == 0,
                        "Selection did not move the pointer to the target and hide the overlay.",
                        token);
                    Assert.Equal(window, GetForegroundWindow());
                    Tap(window, KeyCode.VcEscape, KeyCode.VcX);
                    // The fixture also reports mouse buttons, so a click or leaked
                    // shortcut event would arrive before this typing sentinel.
                    Assert.Equal("down:X", await fixture.StandardOutput.ReadLineAsync(token));
                    Assert.Equal("up:X", await fixture.StandardOutput.ReadLineAsync(token));

                    Tap(window, KeyCode.VcCapsLock, KeyCode.VcSpace, KeyCode.VcF);
                    await ObserveAsync(
                        () => VisibleText(Environment.ProcessId, fixtureBounds).Count > 0,
                        "The next hint round did not show labels.",
                        token);
                    Tap(window, KeyCode.VcEscape, KeyCode.VcX);
                    Assert.Equal("down:X", await fixture.StandardOutput.ReadLineAsync(token));
                    Assert.Equal("up:X", await fixture.StandardOutput.ReadLineAsync(token));
                    await ObserveAsync(
                        () => VisibleText(Environment.ProcessId, fixtureBounds).Count == 0,
                        "On-screen target labels remained after Escape.",
                        token);
                }
                finally
                {
                    releasePoint.TrySetResult();
                    await host.StopAsync();
                }
            }

            if (receiver is not null)
            {
                var point = Assert.Single(spans, span => span.OperationName == "desknav.hints.point");
                var selected = spans.Where(span => span.TraceId == point.TraceId).ToArray();
                var activation = Assert.Single(selected, span => span.OperationName == "desknav.activation");
                var round = Assert.Single(selected, span => span.OperationName == "desknav.hints.round");
                Assert.Equal(default, activation.ParentSpanId);
                Assert.Equal(activation.SpanId, round.ParentSpanId);
                Assert.Equal(round.SpanId, point.ParentSpanId);
                Assert.Contains(selected, span => span.OperationName == "desknav.hints.discover"
                    && span.ParentSpanId == round.SpanId
                    && span.GetTagItem("desknav.queue.wait_ms") is double wait && wait >= 0);
                Assert.Contains(selected, span => span.OperationName == "desknav.hints.overlay.prepare");
                Assert.Contains(selected, span => span.OperationName == "desknav.hints.overlay.apply");
                Assert.Contains(spans, span => span.OperationName == "desknav.activation"
                    && span.TraceId != point.TraceId
                    && (string?)span.GetTagItem("desknav.outcome") == "canceled");
                await receiver.AssertReceivedAsync(token);
            }
        }
        finally
        {
            System.Windows.Forms.Cursor.Position = originalCursor;
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            Assert.True(thread.Join(ObservationTimeout), "Overlay dispatcher did not shut down.");
            await StopAsync(fixture);
        }
    }

    private static void Tap(nint window, params KeyCode[] keys)
    {
        Assert.Equal(window, GetForegroundWindow());
        using var simulator = EventSimulator.Create("Desknav desktop smoke");
        foreach (var key in keys)
        {
            Assert.Equal(UioHookResult.Success, simulator.SimulateKeyPress(key));
            Assert.Equal(UioHookResult.Success, simulator.SimulateKeyRelease(key));
        }
    }

    private sealed class PausedSweepClient() : KomorebiClient(TimeProvider.System)
    {
        internal Channel<string> Effects { get; } = Channel.CreateUnbounded<string>();
        internal TaskCompletionSource FinishFocus { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReadingState { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource FinishState { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Retiled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override async Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments)
        {
            switch (arguments[0])
            {
                case "subscribe-pipe":
                case "unsubscribe-pipe":
                    return "";
                case "state":
                    ReadingState.TrySetResult();
                    await FinishState.Task.WaitAsync(cancellationToken);
                    return ""; // Incomplete state: retile without moving focus.
                case "retile":
                    Retiled.TrySetResult();
                    return "";
                case "focus":
                case "move":
                    Effects.Writer.TryWrite(string.Join('-', arguments));
                    await FinishFocus.Task.WaitAsync(cancellationToken);
                    return "";
                default:
                    throw new InvalidOperationException("Unexpected Komorebi command.");
            }
        }
    }

    private sealed class RecordingKeyboardDesktop : KeyboardDesktop
    {
        internal nint TerminalWindow { get; set; }
        internal nint TeamsWindow { get; set; }
        internal Action? BeforeHintPoint { get; init; }
        internal Action<bool>? OnClick { get; set; }
        internal Channel<nint> EntryWindows { get; } = Channel.CreateUnbounded<nint>();

        internal override bool AcceptSimulatedInput => true;

        internal override void ClickPointer(bool right)
        {
            if (OnClick is { } click)
                click(right);
            else
                base.ClickPointer(right);
        }

        internal override void PointAt(PhysicalPoint point)
        {
            BeforeHintPoint?.Invoke();
            base.PointAt(point);
        }

        internal override DesktopApp ClassifyWindow(nint window)
        {
            EntryWindows.Writer.TryWrite(window);
            return window == TerminalWindow ? DesktopApp.CodeFlow
                : window == TeamsWindow ? DesktopApp.Teams
                : DesktopApp.Other;
        }
    }
}
