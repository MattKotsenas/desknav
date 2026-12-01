using System.Diagnostics;

using Akka.Actor;
using Akka.Event;

using Desknav.ControlPlane;

namespace Desknav.App.DesktopRules;

/// <summary>Runs one attempt per Teams action without delaying keyboard output.</summary>
internal sealed class TeamsCallActor : ReceiveActor
{
    private static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan AttemptBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FocusBudget = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan FocusPollInterval = TimeSpan.FromMilliseconds(25);

    private readonly ILoggingAdapter _log = Context.GetLogger();
    private readonly Dictionary<string, CancellationTokenSource> _attempts = new();

    public TeamsCallActor(TeamsCallSurface surface, KeyboardDesktop desktop)
    {
        Receive<KeyboardCommand.LeaveTeamsCall>(_ =>
            Begin("hang-up", token => HangUpAsync(surface, token)));
        Receive<KeyboardCommand.JoinTeamsCall>(command =>
            Begin("join", token => JoinAsync(surface, desktop, command.EntryWindow, token)));
        Receive<Finished>(message =>
        {
            _attempts.Remove(message.Action, out var attempt);
            attempt?.Dispose();
            if (message.Error is OperationCanceledException)
                _log.Warning("Teams {0} exceeded its lookup budget.", message.Action);
            else if (message.Error is { } error)
                _log.Warning(error, "Teams {0} failed; the action's outcome may be unknown.", message.Action);
            else
                _log.Info("Teams {0}: {1}.", message.Action, message.Result);
        });
    }

    private void Begin(string action, Func<CancellationToken, Task<string>> run)
    {
        if (_attempts.ContainsKey(action))
        {
            _log.Debug("Ignoring Teams {0} while a previous lookup is still running.", action);
            return;
        }

        var attempt = new CancellationTokenSource(AttemptBudget);
        _attempts.Add(action, attempt);
        var token = attempt.Token;
        // UIA may block synchronously. Keep the slot until the call actually
        // ends, even if the budget for admitting its action expires.
        _ = Task.Run(() => run(token)).PipeTo(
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

    private static async Task<string> HangUpAsync(TeamsCallSurface surface, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var result = surface.TryHangUp(token);
            if (result is HangUpResult.Invoked or HangUpResult.Ambiguous || clock.Elapsed >= RetryWindow)
                return result.ToString();
            await Task.Delay(RetryInterval, token).ConfigureAwait(false);
        }
    }

    private static async Task<string> JoinAsync(
        TeamsCallSurface surface, KeyboardDesktop desktop, nint entryWindow, CancellationToken token)
    {
        switch (surface.InvokeJoinOrSelectCalendar(entryWindow, token))
        {
            case TeamsJoinDecision.Invoke:
                return "invoked the identified join control";
            case TeamsJoinDecision.Refuse refusal:
                return $"no action: {refusal.Reason}";
            case TeamsJoinDecision.UseCalendarSelection calendar:
                var foreground = desktop.ForegroundHandle();
                if (foreground != calendar.Window)
                {
                    if (foreground != entryWindow || entryWindow == 0)
                        return "no action: focus changed after command entry";

                    token.ThrowIfCancellationRequested();
                    desktop.RequestForeground(calendar.Window);
                    var clock = Stopwatch.StartNew();
                    while (desktop.ForegroundHandle() != calendar.Window && clock.Elapsed < FocusBudget)
                        await Task.Delay(FocusPollInterval, token).ConfigureAwait(false);
                }

                var shortcut = new KeyboardCommand.AppShortcut(calendar.Window,
                    new(KeyboardKey.J, ShortcutModifiers.Control));
                return desktop.SendShortcut(shortcut, token)
                    ? "sent the join shortcut to the calendar"
                    : "no action: the calendar was not foreground or a modifier was held";
            default:
                throw new InvalidOperationException("Unknown Teams join result.");
        }
    }

    private sealed record Finished(string Action, string? Result, Exception? Error = null);
}
