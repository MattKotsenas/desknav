using System.Collections.Concurrent;
using Desknav.App.DesktopRules;
using Desknav.ControlPlane;
using Microsoft.Extensions.Logging.Abstractions;

namespace Desknav.App.Tests;

public sealed class TeamsWindowPlacementTests
{
    private static readonly KomorebiWindow Teams = new(42, "MS-TEAMS.EXE", "Meeting");
    private static readonly KomorebiWindow OtherTeams = Teams with { Handle = 43 };
    private static readonly PhysicalRect External = new(-1920, 0, 1920, 1080);

    [Fact]
    public async Task SeedsExistingWindowsAndRequiresShowBeforeFocusOncePerHandleLifetime()
    {
        var client = new RecordingClient();
        var desktop = new TestDesktop { Foreground = Teams.Handle };
        await using var rule = Create(client, desktop);
        var alreadyOpen = new KomorebiEvent("AddSubscriberPipe", null, Snapshot(OtherTeams.Handle));
        Assert.Null(Observe(rule, alreadyOpen));
        Assert.Null(Observe(rule, new("Show", OtherTeams, null)));
        Assert.Null(Observe(rule, new("FocusChange", OtherTeams, Snapshot(OtherTeams.Handle))));
        Assert.Null(Observe(rule, Focus()));

        Assert.Null(Observe(rule, new("Show", Teams, null)));
        Assert.Empty(client.Commands);
        await Complete(Observe(rule, Focus()));
        Assert.Null(Observe(rule, new("Show", Teams, null)));
        Assert.Null(Observe(rule, Focus()));
        Assert.Equal(["promote"], client.Commands);

        Assert.Null(Observe(rule, new("Destroy", Teams with { Executable = "" }, null)));
        Assert.Null(Observe(rule, new("Show", Teams, null)));
        await Complete(Observe(rule, Focus()));
        Assert.Equal(["promote", "promote"], client.Commands);
    }

    [Theory]
    [InlineData(10_000, true)]
    [InlineData(10_001, false)]
    public async Task PlacementExpiresTenSecondsAfterFirstShow(int elapsedMs, bool shouldPlace)
    {
        var client = new RecordingClient();
        var desktop = new TestDesktop { Foreground = Teams.Handle };
        var clock = new TestClock();
        await using var rule = Create(client, desktop, clock);
        SeedAndShow(rule);
        clock.Advance(TimeSpan.FromMilliseconds(elapsedMs));
        Assert.Null(Observe(rule, new("Show", Teams, null)));
        Assert.Empty(client.Commands);

        var placement = Observe(rule, Focus());
        if (shouldPlace)
            await Complete(placement);
        else
            Assert.Null(placement);

        Assert.Equal(shouldPlace ? ["promote"] : Array.Empty<string>(), client.Commands);
    }

    [Theory]
    [InlineData("missing-state")]
    [InlineData("unfocused-in-state")]
    [InlineData("unfocused-in-windows")]
    [InlineData("floating-team")]
    public async Task UnsafeFirstFocusConsumesTheAttempt(string refusal)
    {
        var client = new RecordingClient();
        var foreground = refusal == "unfocused-in-windows" ? OtherTeams.Handle : Teams.Handle;
        var desktop = new TestDesktop { Foreground = foreground };
        await using var rule = Create(client, desktop);
        SeedAndShow(rule);

        var observed = refusal switch
        {
            "missing-state" => Focus() with { State = null },
            "unfocused-in-state" => Focus() with { State = Snapshot(OtherTeams.Handle) },
            "floating-team" => Focus() with { State = KomorebiState.Parse(SnapshotJson(Teams.Handle, floating: true)) },
            _ => Focus(docked: true),
        };
        var refused = Observe(rule, observed);
        if (refused is not null)
            await Complete(refused);
        Assert.Empty(client.Commands);

        desktop.Foreground = Teams.Handle;
        Assert.Null(Observe(rule, Focus()));
        Assert.Empty(client.Commands);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("detached")]
    [InlineData("different-bounds")]
    [InlineData("duplicate-bounds")]
    public async Task UnusableMonitorIndexOnePromotesInPlace(string scenario)
    {
        var client = new RecordingClient();
        var desktop = new TestDesktop
        {
            Foreground = Teams.Handle,
            LiveBounds = scenario switch
            {
                "different-bounds" => new PhysicalRect(External.Left, 0, 1600, 900),
                "missing" or "duplicate-bounds" => External,
                _ => null,
            },
        };
        await using var rule = Create(client, desktop);
        SeedAndShow(rule);

        var state = Snapshot(Teams.Handle, docked: scenario != "missing", duplicate: scenario == "duplicate-bounds");
        await Complete(Observe(rule, new("FocusChange", Teams, state)));
        Assert.Equal(["promote"], client.Commands);
    }

    [Theory]
    [InlineData("success", true)]
    [InlineData("physical-move-followed-notification", true)]
    [InlineData("command-failed", false)]
    [InlineData("foreground-changed", false)]
    [InlineData("floated-after-move", false)]
    [InlineData("wrong-managed-window", false)]
    [InlineData("different-live-monitor", false)]
    [InlineData("disconnect", false)]
    [InlineData("destroy", false)]
    public async Task MovesOnlyToLiveIndexOneAndPromotesOnlyAfterSafeCompletion(string outcome, bool promotes)
    {
        using var deadline = TestDeadline();
        var client = new RecordingClient(holdMove: true);
        var desktop = new TestDesktop
        {
            Foreground = Teams.Handle,
            LiveBounds = External,
            WindowMonitor = External,
            MonitorReadBeforeMove = outcome == "physical-move-followed-notification"
                ? new PhysicalRect(0, 0, 1920, 1080)
                : null,
        };
        await using var rule = Create(client, desktop);
        SeedAndShow(rule);

        var placement = Assert.IsAssignableFrom<Task>(Observe(rule, Focus(docked: true)));
        await client.MoveStarted.Task.WaitAsync(deadline.Token);
        Assert.Equal(["move-to-monitor 1"], client.Commands);

        if (outcome == "foreground-changed")
            desktop.Foreground = OtherTeams.Handle;
        if (outcome == "floated-after-move")
            client.CurrentState = SnapshotJson(Teams.Handle, docked: true, floating: true);
        if (outcome == "different-live-monitor")
            desktop.WindowMonitor = new PhysicalRect(0, 0, 1920, 1080);

        if (outcome == "disconnect")
            rule.Reset();
        else if (outcome == "destroy")
            Assert.Null(Observe(rule, new("Destroy", Teams, null)));
        else
            Assert.Null(Observe(rule, new("MoveContainerToMonitorNumber", null,
                Snapshot(outcome == "wrong-managed-window" ? OtherTeams.Handle : Teams.Handle, docked: true), 1)));

        client.FinishMove.TrySetResult(outcome != "command-failed");
        await placement.WaitAsync(deadline.Token);
        Assert.Equal(promotes ? ["move-to-monitor 1", "promote"] : ["move-to-monitor 1"], client.Commands);

        if (outcome == "disconnect")
        {
            desktop.Foreground = Teams.Handle;
            desktop.LiveWindows.Add(Teams.Handle, Teams);
            SeedAndShow(rule);
            Assert.Null(Observe(rule, Focus()));
            Assert.Equal(["move-to-monitor 1"], client.Commands);
        }
    }

    internal static KomorebiState Snapshot(nint handle = default, bool docked = false, bool duplicate = false) =>
        KomorebiState.Parse(SnapshotJson(handle, docked, duplicate));

    internal static string SnapshotJson(nint handle = default, bool docked = false, bool duplicate = false, bool floating = false)
    {
        const string external = """{"left":-1920,"top":0,"right":1920,"bottom":1080}""";
        const string primary = """{"left":0,"top":0,"right":1920,"bottom":1080}""";
        const string empty = """{"focused":0,"elements":[]}""";
        var focusedWindows = handle == 0 ? empty :
            $$"""{"focused":0,"elements":[{"hwnd":{{handle}},"exe":"ms-teams.exe","title":"Meeting"}]}""";
        var first = Monitor(duplicate ? external : primary, docked ? empty : focusedWindows);
        var monitors = docked ? first + "," + Monitor(external, focusedWindows) : first;
        return $$"""{"monitors":{"focused":{{(docked ? 1 : 0)}},"elements":[{{monitors}}] } }""";

        string Monitor(string bounds, string windows)
        {
            var containers = floating ? """{"focused":0,"elements":[{"windows":{"focused":0,"elements":[{"hwnd":97}]}}]}""" :
                $$"""{"focused":0,"elements":[{"windows":{{windows}}}]}""";
            return $$"""{"size":{{bounds}},"workspaces":{"focused":0,"elements":[{"layer":"{{(floating ? "Floating" : "Tiling")}}","containers":{{containers}},"floating_windows":{{(floating ? windows : empty)}}}] } }""";
        }
    }

    internal static CancellationTokenSource TestDeadline()
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(12));
        return stop;
    }

    private static Task? Observe(TeamsWindowPlacement rule, KomorebiEvent notification) =>
        rule.Observe(notification, TestContext.Current.CancellationToken);

    private static Task Complete(Task? placement) =>
        Assert.IsAssignableFrom<Task>(placement).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    private static TeamsWindowPlacement Create(RecordingClient client, TestDesktop desktop, TimeProvider? clock = null) =>
        new(client, desktop, clock ?? TimeProvider.System, NullLogger.Instance);

    private static void SeedAndShow(TeamsWindowPlacement rule)
    {
        Assert.Null(Observe(rule, new("AddSubscriberPipe", null, Snapshot())));
        Assert.Null(Observe(rule, new("Show", Teams, null)));
    }

    private static KomorebiEvent Focus(bool docked = false) =>
        new("FocusChange", Teams, Snapshot(Teams.Handle, docked));

    private sealed class RecordingClient(bool holdMove = false) : KomorebiClient(TimeProvider.System)
    {
        internal string CurrentState { get; set; } = SnapshotJson(Teams.Handle);
        internal ConcurrentQueue<string> Commands { get; } = new();
        internal TaskCompletionSource MoveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> FinishMove { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override async Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments)
        {
            if (arguments[0] == "state")
                return CurrentState;

            Commands.Enqueue(string.Join(' ', arguments));
            if (holdMove && arguments[0] == "move-to-monitor")
            {
                MoveStarted.SetResult();
                if (!await FinishMove.Task.WaitAsync(cancellationToken))
                    throw new InvalidOperationException("Move failed.");
            }

            return "";
        }
    }

    internal sealed class TestDesktop : WindowRuleDesktop
    {
        internal TestDesktop() : base(new KeyboardDesktop()) { }

        internal nint Foreground { get; set; }
        internal PhysicalRect? LiveBounds { get; init; }
        internal PhysicalRect? WindowMonitor { get; set; }
        internal PhysicalRect? MonitorReadBeforeMove { get; set; }
        internal Dictionary<nint, KomorebiWindow> LiveWindows { get; } = [];
        internal List<nint> Closed { get; } = [];

        internal override nint ForegroundHandle() => Foreground;
        internal override PhysicalRect? MonitorBoundsAt(PhysicalPoint point) => LiveBounds;
        internal override PhysicalRect? WindowMonitorBounds(nint handle)
        {
            var observed = MonitorReadBeforeMove ?? WindowMonitor;
            MonitorReadBeforeMove = null;
            return observed;
        }
        internal override KomorebiWindow? ReadWindow(nint handle) => LiveWindows.GetValueOrDefault(handle);
        internal override void PostClose(nint handle) => Closed.Add(handle);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }
}
