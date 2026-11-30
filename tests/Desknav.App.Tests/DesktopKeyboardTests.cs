using System.Diagnostics;
using System.Threading.Channels;
using System.Windows.Threading;

using Microsoft.Extensions.DependencyInjection;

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

        try
        {
            var terminalWindow = await ReadFixtureWindow(terminal);
            var otherWindow = await ReadFixtureWindow(other);
            desktop.TerminalWindow = terminalWindow;

            using var host = DesknavRuntime
                .CreateHostBuilder(["Keyboard:UseSharpHook=true"], Dispatcher.CurrentDispatcher)
                .ConfigureServices((_, services) => services.AddSingleton<KeyboardDesktop>(desktop))
                .Build();
            await host.StartAsync(token);
            try
            {
                await host.Services.GetRequiredService<SharpHookKeyboardService>().Ready.WaitAsync(token);

                await Focus(terminalWindow);
                Tap(terminalWindow, KeyCode.VcCapsLock, KeyCode.VcF, KeyCode.VcH);
                Assert.Equal("focus-left", await desktop.Effects.Reader.ReadAsync(token));

                Tap(terminalWindow, KeyCode.VcX);
                await ReadTyping(terminal);
                desktop.FinishFocus.SetResult();

                Tap(terminalWindow, KeyCode.VcCapsLock);
                Assert.Equal(terminalWindow, await desktop.EntryWindows.Reader.ReadAsync(token)); // First Caps.
                Assert.Equal(terminalWindow, await desktop.EntryWindows.Reader.ReadAsync(token));

                await Focus(otherWindow);
                Tap(otherWindow, KeyCode.VcL, KeyCode.VcX);
                await ReadTyping(other);
                Tap(otherWindow, KeyCode.VcCapsLock, KeyCode.VcF, KeyCode.VcH);
                Assert.Equal("focus-left", await desktop.Effects.Reader.ReadAsync(token));

                await Focus(terminalWindow);
                Tap(terminalWindow, KeyCode.VcCapsLock, KeyCode.VcL, KeyCode.VcX);
                Assert.Equal("terminal-l", await desktop.Effects.Reader.ReadAsync(token));
                await ReadTyping(terminal);

                Tap(terminalWindow, KeyCode.VcCapsLock, KeyCode.VcF, KeyCode.VcEscape, KeyCode.VcX);
                await ReadTyping(terminal);
                Assert.False(desktop.Effects.Reader.TryRead(out _));
            }
            finally
            {
                desktop.FinishFocus.TrySetResult();
                await host.StopAsync();
            }

            // The exact same reserved keys should reach the fixture after detach.
            Tap(terminalWindow, KeyCode.VcF, KeyCode.VcX);
            Assert.Equal("down:F", await terminal.StandardOutput.ReadLineAsync(token));
            Assert.Equal("up:F", await terminal.StandardOutput.ReadLineAsync(token));
            await ReadTyping(terminal);
        }
        finally
        {
            await StopAsync(other);
            await StopAsync(terminal);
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

        async Task ReadTyping(Process fixture)
        {
            Assert.Equal("down:X", await fixture.StandardOutput.ReadLineAsync(token));
            Assert.Equal("up:X", await fixture.StandardOutput.ReadLineAsync(token));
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

    private sealed class RecordingKeyboardDesktop : KeyboardDesktop
    {
        internal nint TerminalWindow { get; set; }
        internal Channel<string> Effects { get; } = Channel.CreateUnbounded<string>();
        internal Channel<nint> EntryWindows { get; } = Channel.CreateUnbounded<nint>();
        internal TaskCompletionSource FinishFocus { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override bool AcceptSimulatedInput => true;

        internal override bool IsTerminalWindow(nint window)
        {
            EntryWindows.Writer.TryWrite(window);
            return window == TerminalWindow;
        }

        internal override Task FocusLeft()
        {
            Effects.Writer.TryWrite("focus-left");
            return FinishFocus.Task;
        }

        internal override Task SendTerminalPrefix(char key)
        {
            Effects.Writer.TryWrite($"terminal-{key}");
            return Task.CompletedTask;
        }
    }
}
