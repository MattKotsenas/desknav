using System.Diagnostics;
using System.Windows.Threading;

using Akka.Actor;
using Akka.Hosting;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
            _ = await ReadTeamsFixtureWindow(first, token);
            _ = await ReadTeamsFixtureWindow(second, token);
            var chatWindow = await ReadTeamsFixtureWindow(chat, token);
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

            await FocusTeamsFixture(chatWindow, token);
            using var host = DesknavRuntime
                .CreateHostBuilder([], Dispatcher.CurrentDispatcher)
                .ConfigureServices((_, services) =>
                {
                    services.AddSingleton<KeyboardDesktop>(new TeamsKeyboard(chatWindow));
                    services.AddSingleton<TeamsCallSurface>(surface);
                })
                .Build();
            await host.StartAsync(token);
            try
            {
                await host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single().Ready.WaitAsync(token);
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
    }

    [DesktopFact]
    public async Task TeamsJoinShortcutInvokesTheUniquePrejoinFromAnotherApp()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var prejoin = Start("Desknav.UIAutomation.Fixture", "prejoin", reportKeys: true);
        using var editor = Start("Desknav.UIAutomation.Fixture", reportKeys: true);

        try
        {
            var prejoinWindow = await ReadTeamsFixtureWindow(prejoin, token);
            var editorWindow = await ReadTeamsFixtureWindow(editor, token);
            await FocusTeamsFixture(editorWindow, token);

            // These changes happen after reading the first prejoin window.
            // Neither an extra button nor a repurposed button gives permission to join.
            await AssertRefusesChangedRole(editorWindow, "add-join-role", "join-role-added", "remove-join-role", "join-role-removed");
            await AssertRefusesChangedRole(editorWindow, "change-join-role", "join-role-changed", "restore-join-role", "join-role-restored");

            using var host = DesknavRuntime
                .CreateHostBuilder([], Dispatcher.CurrentDispatcher)
                .ConfigureServices((_, services) =>
                {
                    services.AddSingleton<KeyboardDesktop>(new TeamsKeyboard(prejoinWindow));
                    services.AddSingleton<TeamsCallSurface>(new FixtureCalls(prejoin));
                })
                .Build();
            await host.StartAsync(token);
            try
            {
                await host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single().Ready.WaitAsync(token);
                Tap(editorWindow, KeyCode.VcCapsLock, KeyCode.VcA, KeyCode.VcJ);
                Assert.Equal("joined-prejoin", await prejoin.StandardOutput.ReadLineAsync(token));
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            await StopAsync(editor);
            await StopAsync(prejoin);
        }

        async Task AssertRefusesChangedRole(nint editorWindow, string change, string changed, string undo, string undone)
        {
            var changing = new FixtureCalls(prejoin)
            {
                AfterEnumeration = () =>
                {
                    prejoin.StandardInput.WriteLine(change);
                    Assert.Equal(changed,
                        prejoin.StandardOutput.ReadLineAsync(token).AsTask().GetAwaiter().GetResult());
                },
            };
            var decision = await ReadDesktopAsync(() => changing.InvokeJoinOrSelectCalendar(editorWindow, token), token);
            Assert.IsType<TeamsJoinDecision.Refuse>(decision);
            await prejoin.StandardInput.WriteLineAsync(undo.AsMemory(), token);
            Assert.Equal(undone, await prejoin.StandardOutput.ReadLineAsync(token));
        }
    }

    [DesktopFact]
    public async Task TeamsJoinDelegatesMultipleCalendarRowsToTheFocusedCalendar()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var calendar = Start("Desknav.UIAutomation.Fixture", "calendar", reportKeys: true);

        try
        {
            var calendarWindow = await ReadTeamsFixtureWindow(calendar, token);
            await FocusTeamsFixture(calendarWindow, token);
            var surface = new FixtureCalls(calendar);
            var target = Assert.IsType<TeamsJoinDecision.UseCalendarSelection>(
                await ReadDesktopAsync(() => surface.InvokeJoinOrSelectCalendar(calendarWindow, token), token)).Window;
            Assert.True(await ReadDesktopAsync(() => TeamsCallSurface.IsSameCalendar(target, token), token));
            using var host = DesknavRuntime
                .CreateHostBuilder([], Dispatcher.CurrentDispatcher)
                .ConfigureServices((_, services) =>
                    services.AddSingleton<TeamsCallSurface>(surface))
                .Build();
            await host.StartAsync(token);
            try
            {
                await host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single().Ready.WaitAsync(token);
                // Exercise native output with the production hook's policy
                // of ignoring injected keystrokes, not the scripted input seam.
                host.Services.GetRequiredService<IRequiredActor<RuntimeGuardian>>().ActorRef
                    .Tell(new KeyboardCommand.JoinTeamsCall(calendarWindow));
                foreach (var expected in new[] { "down:LeftCtrl", "down:J", "up:J", "up:LeftCtrl" })
                    Assert.Equal(expected, await calendar.StandardOutput.ReadLineAsync(token));

                await calendar.StandardInput.WriteLineAsync("call-title:Chat | Fixture Teams".AsMemory(), token);
                Assert.Equal("call-title-updated", await calendar.StandardOutput.ReadLineAsync(token));
                Assert.Equal(calendarWindow, calendar.MainWindowHandle);
                await FocusTeamsFixture(calendarWindow, token);
                await TeamsCallActor.JoinCalendarSelection(new KeyboardDesktop(), target, calendarWindow, TimeProvider.System, token);
                Tap(calendarWindow, KeyCode.VcY);
                Assert.Equal("down:Y", await calendar.StandardOutput.ReadLineAsync(token));
                Assert.Equal("up:Y", await calendar.StandardOutput.ReadLineAsync(token));

                // Model the budget expiring during the final foreground read.
                var late = new LateForeground(calendarWindow);
                Assert.False(late.SendShortcut(new KeyboardCommand.AppShortcut(calendarWindow,
                    new(KeyboardKey.J, ShortcutModifiers.Control)), () => !late.BudgetExpired, token));
                Assert.True(late.BudgetExpired);
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            await StopAsync(calendar);
        }
    }

    private static Task FocusTeamsFixture(nint window, CancellationToken token)
    {
        _ = SetForegroundWindow(window);
        return ObserveAsync(() => GetForegroundWindow() == window, "The Teams fixture did not take focus.", token);
    }

    private static async Task<nint> ReadTeamsFixtureWindow(Process fixture, CancellationToken token)
    {
        var ready = await fixture.StandardOutput.ReadLineAsync(token);
        var window = fixture.MainWindowHandle;
        Assert.NotEqual(nint.Zero, window);
        Assert.Equal($"{window.ToInt64()} {fixture.Id}", ready);
        return window;
    }

    private sealed class TeamsKeyboard(nint chatWindow) : KeyboardDesktop
    {
        internal override bool AcceptSimulatedInput => true;

        internal override DesktopApp ClassifyWindow(nint window) =>
            window == chatWindow ? DesktopApp.Teams : DesktopApp.Other;
    }

    private sealed class LateForeground(nint window) : KeyboardDesktop
    {
        internal bool BudgetExpired { get; private set; }

        internal override nint ForegroundHandle()
        {
            BudgetExpired = true;
            return window;
        }
    }

    private sealed class FixtureCalls(params Process[] fixtures) : TeamsCallSurface
    {
        internal Action? AfterEnumeration { get; init; }

        internal override IEnumerable<int> TeamsProcessIds()
        {
            foreach (var fixture in fixtures.Where(static fixture => !fixture.HasExited))
                yield return fixture.Id;
            AfterEnumeration?.Invoke();
        }
    }
}
