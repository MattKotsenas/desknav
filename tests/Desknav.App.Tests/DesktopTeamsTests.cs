using System.Diagnostics;
using System.Windows.Threading;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

using Microsoft.Extensions.DependencyInjection;

using SharpHook.Data;

namespace Desknav.App.Tests;

public sealed partial class DesktopOverlayTests
{
    [DesktopFact]
    public async Task TeamsHangUpInvokesTheBackgroundCallWithoutTypingAtIt()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var first = Start("Desknav.UIAutomation.Fixture", "call:First call", reportKeys: true);
        using var second = Start("Desknav.UIAutomation.Fixture", "call:Second call", reportKeys: true);
        using var chat = Start("Desknav.UIAutomation.Fixture", reportKeys: true);

        try
        {
            _ = await ReadWindow(first);
            _ = await ReadWindow(second);
            var chatWindow = await ReadWindow(chat);
            var surface = new FixtureCalls(first, second);
            var ambiguous = await ReadDesktopAsync(() => surface.TryHangUp(token), token);
            Assert.Equal(HangUpResult.Ambiguous, ambiguous);
            Assert.Equal((0, 0), await ReadCallStatus(first));
            Assert.Equal((0, 0), await ReadCallStatus(second));

            await second.StandardInput.WriteLineAsync("call-title:First call".AsMemory(), token);
            Assert.Equal("call-title-updated", await second.StandardOutput.ReadLineAsync(token));
            var grouped = await ReadDesktopAsync(() => surface.TryHangUp(token), token);
            Assert.Equal(HangUpResult.Invoked, grouped);
            var firstBaseline = await ReadCallStatus(first);
            var secondBaseline = await ReadCallStatus(second);
            Assert.Equal(1, firstBaseline.HangUps + secondBaseline.HangUps);
            Assert.Equal(0, firstBaseline.Menus + secondBaseline.Menus);
            await StopAsync(second);

            _ = SetForegroundWindow(chatWindow);
            await ObserveAsync(() => GetForegroundWindow() == chatWindow, "The chat fixture did not take focus.", token);
            using var host = DesknavRuntime
                .CreateHostBuilder(["Keyboard:UseSharpHook=true"], Dispatcher.CurrentDispatcher)
                .ConfigureServices((_, services) =>
                {
                    services.AddSingleton<KeyboardDesktop>(new TeamsKeyboard(chatWindow));
                    services.AddSingleton<TeamsCallSurface>(surface);
                })
                .Build();
            await host.StartAsync(token);
            try
            {
                await host.Services.GetRequiredService<SharpHookKeyboardService>().Ready.WaitAsync(token);
                Tap(chatWindow, KeyCode.VcCapsLock, KeyCode.VcX, KeyCode.VcY);
                Assert.Equal("down:Y", await chat.StandardOutput.ReadLineAsync(token));
                Assert.Equal("up:Y", await chat.StandardOutput.ReadLineAsync(token));
                // The adjacent control has an ID with the same prefix. Only
                // invocation of the exact button emits this message.
                Assert.Equal("hang-up", await first.StandardOutput.ReadLineAsync(token));
                Assert.Equal((firstBaseline.HangUps + 1, 0), await ReadCallStatus(first));
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            await StopAsync(chat);
            await StopAsync(second);
            await StopAsync(first);
        }

        async Task<(int HangUps, int Menus)> ReadCallStatus(Process fixture)
        {
            await fixture.StandardInput.WriteLineAsync("call-status".AsMemory(), token);
            string? response;
            do
            {
                response = await fixture.StandardOutput.ReadLineAsync(token);
            }
            while (response is "hang-up" or "call-menu");

            Assert.NotNull(response);
            var fields = response.Split(':');
            Assert.Equal("call-status", fields[0]);
            Assert.Equal(3, fields.Length);
            return (int.Parse(fields[1], System.Globalization.CultureInfo.InvariantCulture),
                int.Parse(fields[2], System.Globalization.CultureInfo.InvariantCulture));
        }

        async Task<nint> ReadWindow(Process fixture)
        {
            var ready = await fixture.StandardOutput.ReadLineAsync(token);
            var window = fixture.MainWindowHandle;
            Assert.NotEqual(nint.Zero, window);
            Assert.Equal($"{window.ToInt64()} {fixture.Id}", ready);
            return window;
        }
    }

    private sealed class TeamsKeyboard(nint chatWindow) : KeyboardDesktop
    {
        internal override bool AcceptSimulatedInput => true;

        internal override DesktopApp ClassifyWindow(nint window) =>
            window == chatWindow ? DesktopApp.Teams : DesktopApp.Other;
    }

    private sealed class FixtureCalls(params Process[] fixtures) : TeamsCallSurface
    {
        internal override IEnumerable<int> TeamsProcessIds() =>
            fixtures.Where(static fixture => !fixture.HasExited).Select(static fixture => fixture.Id);
    }
}
