using Desknav.ControlPlane;
using static Desknav.ControlPlane.TeamsJoinWindowKind;

namespace Desknav.ControlPlane.Tests;

public sealed class TeamsJoinPolicyTests
{
    private static readonly TeamsJoinWindow FirstPrejoin = new(1, Prejoin, 1);
    private static readonly TeamsJoinWindow SecondPrejoin = new(2, Prejoin, 1);
    private static readonly TeamsJoinWindow SingleCalendar = new(3, Calendar, 1);

    [Fact]
    public void JoinPrefersTheWindowTheUserWasLookingAt()
    {
        Assert.Equal(new TeamsJoinDecision.Invoke(2),
            TeamsJoinPolicy.Decide([FirstPrejoin, SecondPrejoin, SingleCalendar], 2));
        Assert.Equal(new TeamsJoinDecision.Invoke(3),
            TeamsJoinPolicy.Decide([FirstPrejoin, SingleCalendar], 3));
    }

    [Fact]
    public void AUniqueBackgroundMeetingCanBeJoinedWithoutChangingFocus()
    {
        Assert.Equal(new TeamsJoinDecision.Invoke(1),
            TeamsJoinPolicy.Decide([FirstPrejoin, SingleCalendar], 10));
        Assert.Equal(new TeamsJoinDecision.Invoke(3),
            TeamsJoinPolicy.Decide([SingleCalendar], 10));
    }

    [Fact]
    public void SeveralJoinableRowsDelegateOnlyToTheirCalendar()
    {
        var calendar = SingleCalendar with { JoinCount = 2 };
        Assert.Equal(new TeamsJoinDecision.UseCalendarSelection(calendar.Handle),
            TeamsJoinPolicy.Decide([calendar], 10));
        Assert.Equal(new TeamsJoinDecision.UseCalendarSelection(calendar.Handle),
            TeamsJoinPolicy.Decide([FirstPrejoin, calendar], calendar.Handle));
    }

    [Fact]
    public void IncompleteOrAmbiguousReadsAndMissingMeetingsEmitNothing()
    {
        Assert.IsType<TeamsJoinDecision.Refuse>(
            TeamsJoinPolicy.Decide([FirstPrejoin, SecondPrejoin], 10));
        Assert.IsType<TeamsJoinDecision.Refuse>(
            TeamsJoinPolicy.Decide([FirstPrejoin with { JoinCount = 2 }], 1));
        Assert.IsType<TeamsJoinDecision.Refuse>(
            TeamsJoinPolicy.Decide([FirstPrejoin with { JoinCount = 0, IsReady = false }, SecondPrejoin], 2));
        Assert.IsType<TeamsJoinDecision.Refuse>(
            TeamsJoinPolicy.Decide([SingleCalendar with { IsReady = false }], 3));
        Assert.IsType<TeamsJoinDecision.Refuse>(
            TeamsJoinPolicy.Decide([SingleCalendar with { JoinCount = 0 }], 10));
        Assert.IsType<TeamsJoinDecision.Refuse>(TeamsJoinPolicy.Decide([], 10));
    }
}
