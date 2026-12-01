using Akka.Actor;
using Akka.Event;

using Desknav.ControlPlane;

namespace Desknav.App.DesktopRules;

/// <summary>Runs at most one call lookup at a time without delaying keyboard output.</summary>
internal sealed class TeamsCallActor : ReceiveActor
{
    private static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan AttemptBudget = TimeSpan.FromSeconds(5);
    private readonly ILoggingAdapter _log = Context.GetLogger();
    private CancellationTokenSource? _attempt;

    public TeamsCallActor(TeamsCallSurface surface)
    {
        Receive<KeyboardCommand.LeaveTeamsCall>(command =>
        {
            if (_attempt is not null)
            {
                _log.Debug("Ignoring Teams hang-up while a previous lookup is still running.");
                return;
            }

            _attempt = new CancellationTokenSource(AttemptBudget);
            var token = _attempt.Token;
            // Synchronous UIA may block a worker. Keep this attempt in flight
            // until it actually ends, even if its invocation budget expires.
            _ = Task.Run(() => HangUpAsync(surface, token)).PipeTo(
                Self, Self, success: result => new Finished(result), failure: error => new Finished(null, error));
        });
        Receive<Finished>(message =>
        {
            _attempt?.Dispose();
            _attempt = null;
            if (message.Error is OperationCanceledException)
                _log.Warning("Teams hang-up exceeded its lookup budget.");
            else if (message.Error is { } error)
                _log.Warning(error, "Teams hang-up failed; the call may not have ended.");
            else if (message.Result is { } result)
                _log.Info("Teams hang-up: {0}.", result);
        });
    }

    protected override void PostStop()
    {
        _attempt?.Cancel();
        _attempt?.Dispose();
        base.PostStop();
    }

    private static async Task<HangUpResult> HangUpAsync(TeamsCallSurface surface, CancellationToken token)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var result = surface.TryHangUp(token);
            if (result is HangUpResult.Invoked or HangUpResult.Ambiguous || clock.Elapsed >= RetryWindow)
                return result;
            await Task.Delay(RetryInterval, token).ConfigureAwait(false);
        }
    }

    private sealed record Finished(HangUpResult? Result, Exception? Error = null);
}
