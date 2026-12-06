using System.Windows.Automation;

using Desknav.ControlPlane;

namespace Desknav.App.DesktopRules;

internal partial class TeamsCallSurface
{
    private const int MinimumPlausibleCalendarButtons = 10;
    private const string CalendarPrefix = "Calendar |";
    private const string CalendarJoinName = "Join Teams meeting";
    private static readonly Condition CalendarButton = new PropertyCondition(
        AutomationElement.ControlTypeProperty, ControlType.Button);
    private static readonly Condition PrejoinButton = new OrCondition(
        ByAutomationId("prejoin-join-button"),
        ByAutomationId("prejoin-join-event-as-attendee-button"),
        ByAutomationId("join-broadcast-as-attendee-button"),
        ByAutomationId("prejoin-join-button-event-etm"),
        ByAutomationId("prejoin-join-button-broadcast-etm"));

    internal TeamsJoinDecision InvokeJoinOrSelectCalendar(nint entryWindow, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var windows = new List<TeamsJoinWindow>();
        var uniqueButtons = new Dictionary<nint, (AutomationElement Window, TeamsJoinWindow Snapshot, JoinControl Control)>();
        foreach (var window in TeamsWindows(token))
        {
            var properties = window.Current;
            var hwnd = (nint)properties.NativeWindowHandle;
            if (hwnd == 0)
                continue;

            var title = properties.Name;
            TeamsJoinWindowKind kind;
            if (title.StartsWith("Meeting join |", StringComparison.Ordinal))
                kind = TeamsJoinWindowKind.Prejoin;
            else if (title.StartsWith(CalendarPrefix, StringComparison.Ordinal))
                kind = TeamsJoinWindowKind.Calendar;
            else
                continue;

            var read = ReadJoinControls(window, kind, token);
            var info = new TeamsJoinWindow(hwnd, kind, read.Controls.Count, read.IsReady, title, properties.ProcessId);
            windows.Add(info);
            if (read.IsReady && read.Controls.Count == 1)
                uniqueButtons.Add(hwnd, (window, info, read.Controls[0]));
        }

        var decision = TeamsJoinPolicy.Decide(windows, entryWindow);
        if (decision is TeamsJoinDecision.Invoke join)
        {
            var original = uniqueButtons[join.Window];
            var current = ReadJoinControls(original.Window, original.Snapshot.Kind, token);
            if (!MatchesWindow(original.Window, original.Snapshot)
                || !current.IsReady || current.Controls.Count != 1
                || current.Controls[0].Pattern is not { } pattern
                || !Automation.Compare(original.Control.Button, current.Controls[0].Button)
                || original.Control.Meeting != current.Controls[0].Meeting
                || original.Control.AutomationId != current.Controls[0].AutomationId)
            {
                return new TeamsJoinDecision.Refuse("the identified meeting or its join controls changed during lookup");
            }

            // Do not replace a stale button with another row or retry an
            // uncertain Invoke after this admission check.
            token.ThrowIfCancellationRequested();
            pattern.Invoke();
        }

        return decision;
    }

    internal static bool IsSameCalendar(TeamsJoinWindow calendar, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return MatchesWindow(AutomationElement.FromHandle(calendar.Handle), calendar);
    }

    private static bool MatchesWindow(AutomationElement window, TeamsJoinWindow snapshot)
    {
        var current = window.Current;
        return current.ProcessId == snapshot.ProcessId
            && current.NativeWindowHandle == snapshot.Handle
            && current.Name == snapshot.Title;
    }

    private static (List<JoinControl> Controls, bool IsReady) ReadJoinControls(
        AutomationElement window, TeamsJoinWindowKind kind, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var calendar = kind == TeamsJoinWindowKind.Calendar;
        var elements = window.FindAll(TreeScope.Descendants, calendar ? CalendarButton : PrejoinButton);
        var controls = new List<JoinControl>();
        var ready = calendar ? elements.Count >= MinimumPlausibleCalendarButtons : elements.Count > 0;
        foreach (AutomationElement element in elements)
        {
            token.ThrowIfCancellationRequested();
            string? meeting = null;
            if (calendar)
            {
                if (element.Current.Name != CalendarJoinName)
                    continue;
                meeting = TreeWalker.ControlViewWalker.GetParent(element)?.Current.Name;
            }

            var pattern = element.TryGetCurrentPattern(InvokePattern.Pattern, out var found)
                ? (InvokePattern)found : null;
            // A named row without a readable owner or Invoke pattern is
            // evidence of an incomplete scan, not of one fewer meeting.
            ready &= pattern is not null && (!calendar || !string.IsNullOrEmpty(meeting));
            controls.Add(new JoinControl(element, pattern, meeting, element.Current.AutomationId));
        }
        return (controls, ready);
    }

    private sealed record JoinControl(
        AutomationElement Button, InvokePattern? Pattern, string? Meeting, string AutomationId);

    private static PropertyCondition ByAutomationId(string id) =>
        new(AutomationElement.AutomationIdProperty, id);
}
