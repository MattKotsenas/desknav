using Desknav.App.DesktopRules;

using Microsoft.Extensions.Logging.Abstractions;

namespace Desknav.App.Tests;

public sealed class WindowReacquisitionTests
{
    private const string CompleteState = """
        {"monitors":{"focused":0,"elements":[{"workspaces":{"focused":0,"elements":[{
          "layer":"Tiling",
          "containers":{"focused":0,"elements":[{"windows":{"focused":0,"elements":[{"hwnd":10}]}}]},
          "monocle_container":null,"floating_windows":{"focused":0,"elements":[]}
        }]}}]}}
        """;

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("""{"monitors":{"focused":0,"elements":[{"workspaces":{"focused":0,"elements":[{}]}}]}}""")]
    public async Task UnusableStateRetilesWithoutChangingFocus(string state)
    {
        var sweep = new Scenario(Window(20)) { State = state };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "retile"], sweep.Effects);
        Assert.Equal(10, sweep.Foreground);
    }

    [Fact]
    public async Task FailedStateCommandRetilesWithoutChangingFocus()
    {
        var sweep = new Scenario(Window(20)) { FailCommand = "state" };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "retile"], sweep.Effects);
        Assert.Equal(10, sweep.Foreground);
    }

    [Fact]
    public async Task ManagesOnlyUntrackedTileableWindowsAndRestoresFocusBeforeRetiling()
    {
        var sweep = new Scenario(
            Window(10),
            Window(20) with { Visible = false },
            Window(21) with { Cloaked = true },
            Window(22) with { Title = " " },
            Window(23) with { Child = true },
            Window(24) with { ToolWindow = true },
            Window(25) with { NoActivate = true },
            Window(26) with { Width = 199 },
            Window(27) with { Height = 149 },
            Window(28) with { ProcessName = "Komorebi" },
            Window(29) with { ProcessName = "KOMOREBI-BAR" },
            Window(30) with { Title = "Program Manager" },
            Window(31) with { Width = 200, Height = 150 },
            Window(32));

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "focus:31", "manage:31", "focus:32", "manage:32", "focus:10", "retile"],
            sweep.Effects);
        Assert.Equal(10, sweep.Foreground);
    }

    [Fact]
    public async Task ARefusedForegroundRequestIsSkippedAndRetileStillRuns()
    {
        var sweep = new Scenario(Window(20), Window(21))
        {
            AllowFocus = handle => handle != 20,
        };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "focus:20", "focus:21", "manage:21", "focus:10", "retile"], sweep.Effects);
    }

    [Fact]
    public async Task AValidSweepWithoutCandidatesStillRetiles()
    {
        var sweep = new Scenario(Window(10));

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "retile"], sweep.Effects);
    }

    [Fact]
    public async Task KeyboardEffectsCanDispatchDuringStateReadAndRetileButNotWhileTheSweepOwnsFocus()
    {
        var keyboardEffects = new List<string>();
        var settleTargets = new List<nint>();
        var sweep = new Scenario(Window(20));
        sweep.AllowFocus = handle =>
        {
            if (handle == 10)
                TryDispatchKeyboardEffect("restore");
            return true;
        };
        sweep.OnCommand = TryDispatchKeyboardEffect;
        sweep.OnSettle = () =>
        {
            settleTargets.Add(sweep.Foreground);
            TryDispatchKeyboardEffect("settle");
        };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Contains(20, settleTargets);
        Assert.Equal(["state", "focus:20", "manage:20", "focus:10", "retile"], sweep.Effects);
        Assert.Equal(["state:10", "retile:10"], keyboardEffects);

        void TryDispatchKeyboardEffect(string stage)
        {
            if (!sweep.FocusGate.TryEnter())
                return;

            try
            {
                keyboardEffects.Add($"{stage}:{sweep.Foreground}");
            }
            finally
            {
                sweep.FocusGate.Exit();
            }
        }
    }

    [Fact]
    public async Task AnAlreadyAdmittedKeyboardEffectPreventsSweepFocusChanges()
    {
        var sweep = new Scenario(Window(20));
        Assert.True(sweep.FocusGate.TryEnter());
        try
        {
            await sweep.RunAsync(TestContext.Current.CancellationToken);
            Assert.False(sweep.FocusGate.TryEnter());
        }
        finally
        {
            sweep.FocusGate.Exit();
        }

        Assert.Equal(["state", "retile"], sweep.Effects);
        Assert.Equal(10, sweep.Foreground);
    }

    [Fact]
    public async Task FocusChangeWhileReadingStatePreventsTheFirstFocusRequest()
    {
        var sweep = new Scenario(Window(20));
        sweep.OnCommand = command =>
        {
            if (command == "state")
                sweep.Foreground = 99;
        };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "retile"], sweep.Effects);
        Assert.Equal(99, sweep.Foreground);
    }

    [Fact]
    public async Task FocusChangeBeforeManageStopsTheSweepWithoutRestoringOverIt()
    {
        var sweep = new Scenario(Window(20), Window(21));
        sweep.OnSettle = () => sweep.Foreground = 99;

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "focus:20", "retile"], sweep.Effects);
        Assert.Equal(99, sweep.Foreground);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestThatHasNotTakenEffectYetStillGetsAChanceToSettle(bool becomesForeground)
    {
        var sweep = new Scenario(Window(20)) { DeferFocus = true };
        sweep.OnSettle = () =>
        {
            if (becomesForeground)
                sweep.Foreground = 20;
        };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(becomesForeground
            ? ["state", "focus:20", "manage:20", "focus:10", "retile"]
            : ["state", "focus:20", "retile"], sweep.Effects);
    }

    [Fact]
    public async Task FocusChangeDuringManagePreventsTheNextFocusRequestAndRestore()
    {
        var sweep = new Scenario(Window(20), Window(21));
        sweep.OnCommand = command =>
        {
            if (command == "manage")
                sweep.Foreground = 99;
        };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "focus:20", "manage:20", "retile"], sweep.Effects);
        Assert.Equal(99, sweep.Foreground);
    }

    [Fact]
    public async Task ARecycledHandleIsNotManagedEvenIfItIsStillForeground()
    {
        var sweep = new Scenario(Window(20), Window(21));
        sweep.OnSettle = () => sweep.Windows[20] = new(20, 201, 301);

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "focus:20", "retile"], sweep.Effects);
        Assert.Equal(20, sweep.Foreground);
    }

    [Fact]
    public async Task AManageFailureRestoresFocusAndRetilesWithoutTryingMoreWindows()
    {
        var sweep = new Scenario(Window(20), Window(21)) { FailCommand = "manage" };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "focus:20", "manage:20", "focus:10", "retile"], sweep.Effects);
        Assert.Equal(10, sweep.Foreground);
    }

    [Fact]
    public async Task AClosedOriginalWindowIsNotRestored()
    {
        var sweep = new Scenario(Window(20));
        sweep.OnCommand = command =>
        {
            if (command == "manage")
                sweep.Windows.Remove(10);
        };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["state", "focus:20", "manage:20", "retile"], sweep.Effects);
        Assert.Equal(20, sweep.Foreground);
    }

    [Fact]
    public async Task CancellationDuringSettleRestoresOwnedFocusWithoutManagingOrRetiling()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var sweep = new Scenario(Window(20)) { OnSettle = stop.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep.RunAsync(stop.Token));

        Assert.Equal(["state", "focus:20", "focus:10"], sweep.Effects);
        Assert.Equal(10, sweep.Foreground);
        Assert.True(sweep.FocusGate.TryEnter());
        sweep.FocusGate.Exit();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrdinaryCommandsStayExcludedUntilDeferredRestorationSettles(bool restored)
    {
        var sweep = new Scenario(Window(20))
        {
            FailCommand = "manage",
            AllowFocus = handle => handle != 10,
        };
        var restoredWhileExcluded = false;
        sweep.OnSettle = () =>
        {
            if (sweep.Effects.LastOrDefault() == "focus:10")
            {
                Assert.Equal(20, sweep.Foreground);
                Assert.False(sweep.FocusGate.TryEnter());
                if (restored)
                    sweep.Foreground = 10;
                restoredWhileExcluded = true;
            }
        };

        await sweep.RunAsync(TestContext.Current.CancellationToken);

        Assert.True(restoredWhileExcluded);
        Assert.Equal(restored ? 10 : 20, sweep.Foreground);
        Assert.Equal(["state", "focus:20", "manage:20", "focus:10", "retile"], sweep.Effects);
        Assert.True(sweep.FocusGate.TryEnter());
        sweep.FocusGate.Exit();
    }

    private static SweepWindow Window(nint handle) =>
        new(new(handle, 1, 1), "An application", "demo", 800, 600,
            Visible: true, Cloaked: false, Child: false, ToolWindow: false, NoActivate: false);

    private sealed class Scenario : IWindowSweepSurface
    {
        private readonly SweepWindow[] _snapshot;

        internal Scenario(params SweepWindow[] snapshot)
        {
            _snapshot = snapshot;
            foreach (var window in snapshot)
                Windows[window.Identity.Handle] = window.Identity;
        }

        internal SweepFocusGate FocusGate { get; } = new();
        internal List<string> Effects { get; } = [];
        internal Dictionary<nint, SweepWindowIdentity> Windows { get; } =
            new() { [10] = new(10, 1, 1), [99] = new(99, 2, 2) };
        internal nint Foreground { get; set; } = 10;
        internal string State { get; init; } = CompleteState;
        internal string? FailCommand { get; init; }
        internal Func<nint, bool> AllowFocus { get; set; } = _ => true;
        internal bool DeferFocus { get; init; }
        internal Action? OnSettle { get; set; }
        internal Action<string>? OnCommand { get; set; }

        public IReadOnlyList<SweepWindow> Enumerate() => _snapshot;

        public SweepWindowIdentity? GetIdentity(nint handle) =>
            Windows.TryGetValue(handle, out var identity) ? identity : null;

        public SweepWindowIdentity? GetForeground() => GetIdentity(Foreground);

        public void RequestForeground(nint handle)
        {
            Effects.Add($"focus:{handle}");
            if (!DeferFocus && AllowFocus(handle))
                Foreground = handle;
        }

        internal Task RunAsync(CancellationToken token) =>
            new WindowReacquisition((cancellation, arguments) => RunCommandAsync(arguments, cancellation),
                NullLogger<WindowReacquisition>.Instance, this, SettleAsync, FocusGate)
                .RunAsync(token);

        private Task<string> RunCommandAsync(string[] arguments, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var command = Assert.Single(arguments);
            Effects.Add(command == "manage" ? $"manage:{Foreground}" : command);
            OnCommand?.Invoke(command);
            return command == FailCommand
                ? Task.FromException<string>(new InvalidOperationException($"Failed to run {command}."))
                : Task.FromResult(command == "state" ? State : "");
        }

        private Task SettleAsync(CancellationToken token)
        {
            OnSettle?.Invoke();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
