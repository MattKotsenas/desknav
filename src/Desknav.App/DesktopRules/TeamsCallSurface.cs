using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Desknav.App.DesktopRules;

/// <summary>Invokes the actual hang-up control, including in a background call monitor.</summary>
internal class TeamsCallSurface
{
    private const string HangUpId = "hangup-button";
    private static readonly Condition HangUpControl = new PropertyCondition(AutomationElement.AutomationIdProperty, HangUpId);

    internal HangUpResult TryHangUp(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        InvokePattern? selected = null;
        string? meetingTitle = null;
        try
        {
            foreach (var pid in TeamsProcessIds())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var byProcess = new PropertyCondition(AutomationElement.ProcessIdProperty, pid);
                foreach (AutomationElement window in AutomationElement.RootElement.FindAll(TreeScope.Children, byProcess))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var control = window.FindFirst(TreeScope.Descendants, HangUpControl);
                    if (control is null)
                        continue;

                    var title = window.Current.Name;
                    // Teams can expose a call in both its meeting window and its
                    // call monitor. The legacy rule treats matching titles as one call.
                    if (meetingTitle is not null && !string.Equals(meetingTitle, title, StringComparison.Ordinal))
                        return HangUpResult.Ambiguous;
                    meetingTitle = title;

                    if (selected is null && control.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                        selected = (InvokePattern)pattern;
                }
            }
        }
        catch (Exception error) when (error is ElementNotAvailableException or COMException)
        {
            return HangUpResult.Unreadable;
        }

        if (selected is null)
            return meetingTitle is null ? HangUpResult.Missing : HangUpResult.Unreadable;

        // Admit the action at this final check. UIA cannot cancel an admitted
        // invoke, and an error does not tell us whether it already acted.
        cancellationToken.ThrowIfCancellationRequested();
        selected.Invoke();
        return HangUpResult.Invoked;
    }

    internal virtual IEnumerable<int> TeamsProcessIds()
    {
        var processes = Process.GetProcessesByName("ms-teams");
        try
        {
            return processes.Select(static process => process.Id).ToArray();
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }
}

internal enum HangUpResult { Missing, Ambiguous, Unreadable, Invoked }
