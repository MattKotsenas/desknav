using Desknav.ControlPlane;
using Microsoft.Extensions.Logging;
using static Desknav.App.DesktopRules.KomorebiNotificationJson;

namespace Desknav.App.DesktopRules;

internal sealed partial class TeamsWindowPlacement(
    KomorebiClient client, WindowRuleDesktop desktop, TimeProvider time, ILogger logger) : IAsyncDisposable
{
    private const int ExternalMonitorIndex = 1;
    private static readonly TimeSpan PlacementWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MoveConfirmationTimeout = TimeSpan.FromSeconds(2);

    // The reader owns the session history and the active slot. A worker can only finish that slot.
    private readonly HashSet<nint> _known = [];
    private readonly Dictionary<nint, long> _shownAt = [];
    private bool _seeded;
    private Placement? _active;

    internal Task? Observe(EventMessage message, KomorebiState? state, CancellationToken stoppingToken)
    {
        if (_active is { Work.IsCompleted: true } finished)
        {
            finished.Cancel.Dispose();
            _active = null;
        }

        if (!_seeded && state is not null)
        {
            // A minimized Teams window may be absent from the snapshot but still alive.
            _known.RemoveWhere(handle => !state.TrackedHandles.Contains(handle) &&
                (desktop.ReadWindow(handle) is not { } live || !IsTeams(live)));
            _known.UnionWith(state.Windows.Where(IsTeams).Select(window => window.Handle));
            _seeded = true;
        }

        if (message is MoveToMonitor { MonitorIndex: ExternalMonitorIndex } && state is not null &&
            _active is { } moving && state.FocusedTile == moving.Handle)
        {
            moving.MoveConfirmed.TrySetResult(state);
        }

        switch (message)
        {
            case Destroy { Window: var window }:
                _known.Remove(window.Handle);
                _shownAt.Remove(window.Handle);
                if (_active is { } active && active.Handle == window.Handle)
                    active.Cancel.Cancel();
                break;
            case Show { Window: var window } when _seeded && IsTeams(window) && _known.Add(window.Handle):
                _shownAt.Add(window.Handle, time.GetTimestamp());
                break;
            case FocusChange { Window: var window } when _shownAt.Remove(window.Handle, out var shownAt):
                if (_active is null && time.GetElapsedTime(shownAt) <= PlacementWindow &&
                    state?.FocusedTile == window.Handle)
                {
                    return StartPlacement(window.Handle, state, stoppingToken);
                }
                break;
        }

        return null;
    }

    internal void Reset()
    {
        _active?.Cancel.Cancel();
        _shownAt.Clear();
        _seeded = false;
    }

    public async ValueTask DisposeAsync()
    {
        Reset();
        if (_active is { } active)
        {
            await active.Work;
            active.Cancel.Dispose();
            _active = null;
        }
    }

    private Task StartPlacement(nint handle, KomorebiState state, CancellationToken stoppingToken)
    {
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var moveConfirmed = new TaskCompletionSource<KomorebiState>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Let PlaceAsync handle cancellation even if shutdown wins before the worker starts.
        var work = Task.Run(() => PlaceAsync(handle, state, moveConfirmed.Task, cancel.Token), CancellationToken.None);
        _active = new Placement(handle, cancel, moveConfirmed, work);
        return work;
    }

    private async Task PlaceAsync(
        nint handle, KomorebiState state, Task<KomorebiState> moveConfirmed, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (UniqueExternalBounds(state) is { } target && IsAttached(target))
            {
                if (!HoldsForeground(handle, "move"))
                    return;

                await client.RunAsync(token, "move-to-monitor", "1");

                // The socket closing does not confirm execution by the window manager.
                using var confirmation = new LinkedDeadline(MoveConfirmationTimeout, time, token);
                var moved = await moveConfirmed.WaitAsync(confirmation.Token);
                if (UniqueExternalBounds(moved) != target ||
                    !await WaitForPhysicalMove(handle, target, confirmation.Token))
                {
                    MoveUnconfirmed(handle);
                    return;
                }
            }

            if (!HoldsForeground(handle, "promote"))
                return;

            var current = KomorebiState.Parse(await client.RunAsync(token, "state"));
            token.ThrowIfCancellationRequested();
            if (current.FocusedTile == handle && current.IsPaused != true && HoldsForeground(handle, "promote"))
                await client.RunAsync(token, "promote");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            PlacementFailed(ex, handle);
        }
    }

    private async Task<bool> WaitForPhysicalMove(nint handle, PhysicalRect target, CancellationToken token)
    {
        // A Komorebi move notification can arrive before Windows applies its async positioning.
        while (HoldsForeground(handle, "confirm move"))
        {
            token.ThrowIfCancellationRequested();
            if (desktop.WindowMonitorBounds(handle) == target)
                return true;

            await Task.Delay(TimeSpan.FromMilliseconds(25), time, token);
        }

        return false;
    }

    private bool HoldsForeground(nint handle, string command)
    {
        var foreground = desktop.ForegroundHandle();
        if (foreground == handle)
            return true;

        ForegroundChanged(command, handle, foreground);
        return false;
    }

    private bool IsAttached(PhysicalRect bounds)
    {
        var x = (long)bounds.Left + bounds.Width / 2;
        var y = (long)bounds.Top + bounds.Height / 2;
        return x <= int.MaxValue && y <= int.MaxValue &&
            desktop.MonitorBoundsAt(new PhysicalPoint((int)x, (int)y)) == bounds;
    }

    private static PhysicalRect? UniqueExternalBounds(KomorebiState state) =>
        state.MonitorBounds.Count > ExternalMonitorIndex &&
        state.MonitorBounds[ExternalMonitorIndex] is { } target &&
        state.MonitorBounds.Count(bounds => bounds == target) == 1 ? target : null;

    private static bool IsTeams(KomorebiWindow window) =>
        string.Equals(window.Executable, "ms-teams.exe", StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Teams window {Window} was not confirmed on its target monitor")]
    private partial void MoveUnconfirmed(nint window);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to place Teams window {Window}")]
    private partial void PlacementFailed(Exception error, nint window);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipping Teams {Command} for {Window}; foreground is {Foreground}")]
    private partial void ForegroundChanged(string command, nint window, nint foreground);

    private sealed record Placement(
        nint Handle, CancellationTokenSource Cancel, TaskCompletionSource<KomorebiState> MoveConfirmed, Task Work);
}
