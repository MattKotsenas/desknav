using Akka.Actor;
using Akka.Event;

using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;

namespace Desknav.App.DesktopRules;

/// <summary>Runs one attempt per Teams action without delaying keyboard output.</summary>
internal sealed class TeamsCallActor : TraceableActor
{
    private static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan AttemptBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FocusBudget = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan FocusPollInterval = TimeSpan.FromMilliseconds(25);

    private readonly ILoggingAdapter _log = Context.GetLogger();
    private readonly Dictionary<string, LinkedDeadline> _attempts = new();
    private readonly CancellationToken _applicationStopping;
    private readonly TimeProvider _time;

    public TeamsCallActor(
        TeamsCallSurface surface, KeyboardDesktop desktop, CancellationToken applicationStopping, TimeProvider time)
        : this(token => HangUpAsync(surface, time, token),
            (entryWindow, token) => JoinAsync(surface, desktop, entryWindow, time, token), applicationStopping, time)
    {
    }

    public TeamsCallActor(
        Func<CancellationToken, Task<string>> hangUp,
        Func<nint, CancellationToken, Task<string>> join,
        CancellationToken applicationStopping,
        TimeProvider time)
    {
        _applicationStopping = applicationStopping;
        _time = time;
        Receive<KeyboardCommand.LeaveTeamsCall>(_ => Begin("hang-up", hangUp));
        Receive<KeyboardCommand.JoinTeamsCall>(command => Begin("join", token => join(command.EntryWindow, token)));
        Receive<Finished>(message =>
        {
            _attempts.Remove(message.Action, out var attempt);
            attempt?.Dispose();
            if (message.Error is OperationCanceledException)
            {
                if (_applicationStopping.IsCancellationRequested)
                    _log.Info("Teams {0}: cancelled during application shutdown.", message.Action);
                else
                    _log.Warning("Teams {0} exceeded its lookup budget.", message.Action);
            }
            else if (message.Error is { } error)
                _log.Warning(error, "Teams {0} failed; the action's outcome may be unknown.", message.Action);
            else
                _log.Info("Teams {0}: {1}.", message.Action, message.Result);
        });
    }

    private void Begin(string action, Func<CancellationToken, Task<string>> run)
    {
        if (_applicationStopping.IsCancellationRequested)
        {
            _log.Info("Teams {0}: no action because the application is stopping.", action);
            return;
        }

        if (_attempts.ContainsKey(action))
        {
            _log.Debug("Ignoring Teams {0} while a previous lookup is still running.", action);
            return;
        }

        var attempt = new LinkedDeadline(_applicationStopping, AttemptBudget, _time);
        _attempts.Add(action, attempt);
        var token = attempt.Token;
        // UIA may block synchronously. Keep the slot until the call actually
        // ends, even after cancellation closes admission.
        _ = Task.Run(() => run(token), token).PipeTo(
            Self, Self, success: result => new Finished(action, result),
            failure: error => new Finished(action, null, error));
    }

    protected override void PostStop()
    {
        foreach (var attempt in _attempts.Values)
        {
            attempt.Cancel();
            attempt.Dispose();
        }
        base.PostStop();
    }

    private static async Task<string> HangUpAsync(TeamsCallSurface surface, TimeProvider time, CancellationToken token)
    {
        var start = time.GetTimestamp();
        while (true)
        {
            var result = surface.TryHangUp(token);
            if (result is HangUpResult.Invoked or HangUpResult.Ambiguous || time.GetElapsedTime(start) >= RetryWindow)
                return result.ToString();
            await Task.Delay(RetryInterval, time, token).ConfigureAwait(false);
        }
    }

    private static async Task<string> JoinAsync(
        TeamsCallSurface surface, KeyboardDesktop desktop, nint entryWindow, TimeProvider time, CancellationToken token)
    {
        switch (surface.InvokeJoinOrSelectCalendar(entryWindow, token))
        {
            case TeamsJoinDecision.Invoke:
                return "invoked the identified join control";
            case TeamsJoinDecision.Refuse refusal:
                return $"no action: {refusal.Reason}";
            case TeamsJoinDecision.UseCalendarSelection calendar:
                return await JoinCalendarSelection(surface, desktop, calendar.Window, entryWindow, time, token)
                    .ConfigureAwait(false);
            default:
                throw new InvalidOperationException("Unknown Teams join result.");
        }
    }

    internal static async Task<string> JoinCalendarSelection(
        TeamsCallSurface surface, KeyboardDesktop desktop, TeamsJoinWindow calendar,
        nint entryWindow, TimeProvider time, CancellationToken token)
    {
        long? requestedAt = null;
        var foreground = desktop.ForegroundHandle();
        if (foreground != calendar.Handle)
        {
            if (foreground != entryWindow || entryWindow == 0)
                return "no action: focus changed after command entry";
            if (!surface.IsSameCalendar(calendar, token))
                return "no action: the calendar changed";

            var foregroundBeforeRequest = desktop.ForegroundHandle();
            if (foregroundBeforeRequest != entryWindow)
                return "no action: the foreground window changed";

            requestedAt = time.GetTimestamp();
            token.ThrowIfCancellationRequested();
            desktop.RequestForeground(calendar.Handle);
            if (!await WaitForCalendarForeground(desktop.ForegroundHandle, foregroundBeforeRequest, calendar.Handle,
                    time, requestedAt.Value, token).ConfigureAwait(false))
            {
                return "no action: an unrelated window took focus or Windows did not confirm calendar focus within the focus budget";
            }
        }

        if (!surface.IsSameCalendar(calendar, token))
            return "no action: the calendar changed";

        Func<bool>? withinFocusBudget = requestedAt is { } start
            ? () => time.GetElapsedTime(start) < FocusBudget
            : null;
        var shortcut = new KeyboardCommand.AppShortcut(calendar.Handle, new(KeyboardKey.J, ShortcutModifiers.Control));
        return desktop.SendShortcut(shortcut, token, withinFocusBudget)
            ? "sent the join shortcut to the calendar"
            : "no action: the calendar was not foreground, a modifier was held, or the focus budget expired";
    }

    internal static async Task<bool> WaitForCalendarForeground(
        Func<nint> readForeground, nint entryWindow, nint calendar, TimeProvider time, long requestedAt,
        CancellationToken token)
    {
        while (time.GetElapsedTime(requestedAt) < FocusBudget)
        {
            token.ThrowIfCancellationRequested();
            var foreground = readForeground();
            if (foreground == calendar)
                return time.GetElapsedTime(requestedAt) < FocusBudget;
            // Windows can report no foreground window during activation.
            // A different known window ends this attempt even if the calendar takes focus later.
            if (foreground != 0 && foreground != entryWindow)
                return false;

            await Task.Delay(FocusPollInterval, time, token).ConfigureAwait(false);
        }
        return false;
    }

    private sealed record Finished(string Action, string? Result, Exception? Error = null);
}
