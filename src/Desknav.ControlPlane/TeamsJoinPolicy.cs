namespace Desknav.ControlPlane;

internal enum TeamsJoinWindowKind { Prejoin, Calendar }

internal readonly record struct TeamsJoinWindow(
    nint Handle, TeamsJoinWindowKind Kind, int JoinCount, bool IsReady = true, string Title = "", int ProcessId = 0);

internal abstract record TeamsJoinDecision
{
    internal sealed record Invoke(nint Window) : TeamsJoinDecision;
    internal sealed record UseCalendarSelection(TeamsJoinWindow Window) : TeamsJoinDecision;
    internal sealed record Refuse(string Reason) : TeamsJoinDecision;
}

internal static class TeamsJoinPolicy
{
    internal static TeamsJoinDecision Decide(IReadOnlyList<TeamsJoinWindow> windows, nint entryWindow)
    {
        if (windows.Any(static window => window.Kind == TeamsJoinWindowKind.Prejoin && !window.IsReady))
            return new TeamsJoinDecision.Refuse("a prejoin window did not expose its join controls");

        foreach (var window in windows)
        {
            if (window.Handle == entryWindow)
                return DecideFrom(window);
        }

        var prejoins = windows.Where(static window => window.Kind == TeamsJoinWindowKind.Prejoin).ToArray();
        if (prejoins.Length == 1)
            return DecideFrom(prejoins[0]);
        if (prejoins.Length > 1)
            return new TeamsJoinDecision.Refuse("multiple prejoin windows and none was foreground");

        var calendars = windows.Where(static window => window.Kind == TeamsJoinWindowKind.Calendar).ToArray();
        return calendars.Length switch
        {
            1 => DecideFrom(calendars[0]),
            0 => new TeamsJoinDecision.Refuse("no identifiable Teams meeting"),
            _ => new TeamsJoinDecision.Refuse("multiple Teams calendars and none was foreground"),
        };
    }

    private static TeamsJoinDecision DecideFrom(TeamsJoinWindow window)
    {
        if (!window.IsReady)
            return new TeamsJoinDecision.Refuse("the Teams calendar scan was incomplete");
        if (window.JoinCount == 1)
            return new TeamsJoinDecision.Invoke(window.Handle);
        if (window.Kind == TeamsJoinWindowKind.Calendar && window.JoinCount > 1)
            return new TeamsJoinDecision.UseCalendarSelection(window);

        return new TeamsJoinDecision.Refuse(window.JoinCount == 0
            ? "no meeting was ready to join"
            : "the prejoin offered multiple ways to join");
    }
}
