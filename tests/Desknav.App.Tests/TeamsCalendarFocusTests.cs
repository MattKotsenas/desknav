using Desknav.App.DesktopRules;

namespace Desknav.App.Tests;

public sealed class TeamsCalendarFocusTests
{
    private const int EntryWindow = 14;
    private const int CalendarWindow = 42;
    private const int OtherWindow = 99;

    [Theory]
    [InlineData(599, true)]
    [InlineData(600, false)]
    [InlineData(601, false)]
    public async Task CalendarFocusMustArriveBeforeItsBudgetExpires(int elapsedMs, bool accepted)
    {
        var clock = new ManualClock();
        var start = clock.GetTimestamp();
        var observed = await TeamsCallActor.WaitForCalendarForeground(ReadForeground, EntryWindow, CalendarWindow,
            clock, start, TestContext.Current.CancellationToken);

        Assert.Equal(elapsedMs, clock.Milliseconds);
        Assert.Equal(accepted, observed);

        nint ReadForeground()
        {
            clock.Milliseconds = elapsedMs;
            return CalendarWindow;
        }
    }

    [Theory]
    [InlineData(EntryWindow)]
    [InlineData(0)]
    public async Task AnEntryWindowOrTransientZeroCanSettleOnTheCalendar(int intermediateWindow)
    {
        var clock = new ManualClock();
        Queue<nint> foreground = new([intermediateWindow, CalendarWindow]);

        Assert.True(await TeamsCallActor.WaitForCalendarForeground(foreground.Dequeue, EntryWindow, CalendarWindow,
            clock, clock.GetTimestamp(), TestContext.Current.CancellationToken));
        Assert.Empty(foreground);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AThirdWindowRefusesEvenWhenTheCalendarWouldAppearNext(bool seeEntryFirst)
    {
        var clock = new ManualClock();
        Queue<nint> foreground = seeEntryFirst
            ? new([EntryWindow, OtherWindow, CalendarWindow])
            : new([OtherWindow, CalendarWindow]);

        Assert.False(await TeamsCallActor.WaitForCalendarForeground(foreground.Dequeue, EntryWindow, CalendarWindow,
            clock, clock.GetTimestamp(), TestContext.Current.CancellationToken));
        Assert.Equal((nint)CalendarWindow, Assert.Single(foreground));
    }

    [Fact]
    public async Task CancellationWhileWaitingStopsPolling()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var clock = new ManualClock();
        Queue<nint> foreground = new([EntryWindow, CalendarWindow]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TeamsCallActor.WaitForCalendarForeground(ReadForeground, EntryWindow, CalendarWindow,
                clock, clock.GetTimestamp(), stopping.Token));
        Assert.Equal((nint)CalendarWindow, Assert.Single(foreground));

        nint ReadForeground()
        {
            stopping.Cancel();
            return foreground.Dequeue();
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public int Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
}
