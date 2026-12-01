using Desknav.App.DesktopRules;

namespace Desknav.App.Tests;

public sealed class TeamsCalendarFocusTests
{
    [Theory]
    [InlineData(599, true)]
    [InlineData(600, false)]
    [InlineData(601, false)]
    public async Task CalendarFocusMustArriveBeforeItsBudgetExpires(int elapsedMs, bool accepted)
    {
        var clock = new ManualClock();
        var start = clock.GetTimestamp();
        const int CalendarWindow = 42;
        var observed = await TeamsCallActor.WaitForCalendarForeground(ReadForeground, CalendarWindow, clock,
            start, TestContext.Current.CancellationToken);

        Assert.Equal(elapsedMs, clock.Milliseconds);
        Assert.Equal(accepted, observed);

        nint ReadForeground()
        {
            clock.Milliseconds = elapsedMs;
            return CalendarWindow;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public int Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
}
