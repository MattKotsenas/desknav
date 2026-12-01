using System.Windows.Automation;

using Desknav.ControlPlane;

namespace Desknav.App.DesktopRules;

internal partial class TeamsCallSurface
{
    private const int MinimumPlausibleCalendarButtons = 10;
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
        var uniqueButtons = new Dictionary<nint, JoinControl>();
        foreach (var window in TeamsWindows(token))
        {
            var properties = window.Current;
            var hwnd = (nint)properties.NativeWindowHandle;
            if (hwnd == 0)
                continue;

            var title = properties.Name;
            TeamsJoinWindowKind kind;
            AutomationElementCollection controls;
            if (title.StartsWith("Meeting join |", StringComparison.Ordinal))
            {
                kind = TeamsJoinWindowKind.Prejoin;
                controls = window.FindAll(TreeScope.Descendants, PrejoinButton);
            }
            else if (title.StartsWith("Calendar |", StringComparison.Ordinal))
            {
                kind = TeamsJoinWindowKind.Calendar;
                controls = window.FindAll(TreeScope.Descendants, CalendarButton);
            }
            else
            {
                continue;
            }

            JoinControl? only = null;
            var count = 0;
            foreach (AutomationElement control in controls)
            {
                token.ThrowIfCancellationRequested();
                string? meeting = null;
                if (kind == TeamsJoinWindowKind.Calendar)
                {
                    if (control.Current.Name != "Join Teams meeting")
                        continue;
                    meeting = ReadMeetingName(control);
                    if (string.IsNullOrEmpty(meeting))
                        continue;
                }

                if (control.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                {
                    only = new JoinControl(window, title, control, (InvokePattern)pattern, meeting);
                    count++;
                }
            }

            // A cold calendar can have zero nodes even though a meeting
            // is joinable. Do not treat an incomplete scan as a negative.
            var ready = kind == TeamsJoinWindowKind.Prejoin ? count > 0
                : controls.Count >= MinimumPlausibleCalendarButtons;
            windows.Add(new TeamsJoinWindow(hwnd, kind, count, ready));
            if (count == 1 && only is not null)
                uniqueButtons.Add(hwnd, only);
        }

        var decision = TeamsJoinPolicy.Decide(windows, entryWindow);
        if (decision is TeamsJoinDecision.Invoke join)
        {
            var control = uniqueButtons[join.Window];
            if (control.Window.Current.Name != control.Title
                || (control.Meeting is { } meeting && ReadMeetingName(control.Button) != meeting))
            {
                return new TeamsJoinDecision.Refuse("the identified meeting changed during lookup");
            }

            // Do not replace a stale button with another row or retry an
            // uncertain Invoke after this admission check.
            token.ThrowIfCancellationRequested();
            control.Invoke.Invoke();
        }

        return decision;
    }

    private static string? ReadMeetingName(AutomationElement button) =>
        TreeWalker.ControlViewWalker.GetParent(button)?.Current.Name;

    private sealed record JoinControl(
        AutomationElement Window, string Title, AutomationElement Button, InvokePattern Invoke, string? Meeting);

    private static PropertyCondition ByAutomationId(string id) =>
        new(AutomationElement.AutomationIdProperty, id);
}
