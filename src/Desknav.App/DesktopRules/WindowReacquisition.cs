using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed partial class WindowReacquisition
{
    // Komorebi observes foreground changes through a WinEvent hook, separately
    // from the CLI request to manage the focused window.
    private static readonly TimeSpan FocusSettle = TimeSpan.FromMilliseconds(300);

    private readonly Func<CancellationToken, string[], Task<string>> _run;
    private readonly ILogger<WindowReacquisition> _logger;
    private readonly IWindowSweepSurface _windows;
    private readonly Func<CancellationToken, Task> _settle;
    private readonly SweepFocusGate _focusGate;

    internal WindowReacquisition(
        KomorebiClient client, ILogger<WindowReacquisition> logger, SweepFocusGate focusGate, TimeProvider time)
        : this(client.RunAsync, logger, new WindowsSweepSurface(), token => Task.Delay(FocusSettle, time, token), focusGate)
    {
    }

    internal WindowReacquisition(
        Func<CancellationToken, string[], Task<string>> run,
        ILogger<WindowReacquisition> logger,
        IWindowSweepSurface windows,
        Func<CancellationToken, Task> settle,
        SweepFocusGate focusGate)
    {
        _run = run;
        _logger = logger;
        _windows = windows;
        _settle = settle;
        _focusGate = focusGate;
    }

    internal async Task RunAsync(CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var original = _windows.GetForeground();
            var state = KomorebiState.Parse(await _run(token, ["state"]).ConfigureAwait(false));
            token.ThrowIfCancellationRequested();

            if (original is { } window)
                await SweepAsync(window, state.TrackedHandles, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            SweepFailed(ex);
        }

        token.ThrowIfCancellationRequested();
        await _run(token, ["retile"]).ConfigureAwait(false);
    }

    private async Task SweepAsync(SweepWindowIdentity original, IReadOnlySet<nint> tracked, CancellationToken token)
    {
        SweepWindowIdentity? expected = original;
        var entered = false;
        try
        {
            foreach (var candidate in _windows.Enumerate())
            {
                token.ThrowIfCancellationRequested();
                var target = candidate.Identity;
                if (!ShouldManage(candidate, tracked) || _windows.GetIdentity(target.Handle) != target)
                    continue;

                if (!entered)
                {
                    entered = _focusGate.TryEnter();
                    if (!entered)
                    {
                        SweepBlockedByCommand();
                        break;
                    }
                }

                if (!ObserveForeground())
                    break;

                SweepWindowIdentity? requested = null;
                if (expected != target)
                {
                    token.ThrowIfCancellationRequested();
                    // Request once; Windows may refuse or defer activation.
                    requested = target;
                    _windows.RequestForeground(target.Handle);
                    if (!ObserveForeground(requested))
                        break;
                }

                await _settle(token).ConfigureAwait(false);
                if (!ObserveForeground(requested))
                    break;

                if (expected != target)
                {
                    ForegroundTimedOut(target.Handle);
                    continue;
                }

                token.ThrowIfCancellationRequested();
                // ObserveForeground rechecks both the HWND and its owner. Komorebi
                // still resolves the focused target when it handles the command.
                try
                {
                    await _run(token, ["manage"]).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    ManageFailed(ex, target.Handle);
                    break;
                }

                if (!ObserveForeground())
                    break;

                await _settle(token).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (expected is { } owned && owned != original
                    && _windows.GetIdentity(original.Handle) == original
                    && _windows.GetForeground() == owned)
                {
                    _windows.RequestForeground(original.Handle);
                    if (_windows.GetForeground() == owned)
                    {
                        // Windows can defer restoration. Keep exclusion for one
                        // bounded settle interval, even during shutdown.
                        await _settle(CancellationToken.None).ConfigureAwait(false);
                        if (_windows.GetForeground() == owned)
                        {
                            RestoreForegroundFailed();
                        }
                    }
                }
            }
            finally
            {
                if (entered)
                    _focusGate.Exit();
            }
        }

        bool ObserveForeground(SweepWindowIdentity? requested = null)
        {
            var actual = _windows.GetForeground();
            if (requested is { } target && actual == target)
                expected = target;

            if (actual is not null && actual == expected)
                return true;

            expected = null;
            SweepInterrupted();
            return false;
        }
    }

    private static bool ShouldManage(SweepWindow window, IReadOnlySet<nint> tracked) =>
        !tracked.Contains(window.Identity.Handle)
        && window.Visible && !window.Cloaked && !window.Child && !window.ToolWindow && !window.NoActivate
        && !string.IsNullOrWhiteSpace(window.Title) && window.Title != "Program Manager"
        && window.Width >= 200 && window.Height >= 150
        && !string.Equals(window.ProcessName, "komorebi", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(window.ProcessName, "komorebi-bar", StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Window reacquisition failed; attempting to retile without further focus changes.")]
    private partial void SweepFailed(Exception error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipping window reacquisition because a focus-relative command is dispatching.")]
    private partial void SweepBlockedByCommand();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Window {Handle} did not become foreground in time.")]
    private partial void ForegroundTimedOut(nint handle);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Komorebi manage failed for {Handle}; ending the sweep.")]
    private partial void ManageFailed(Exception error, nint handle);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Window reacquisition could not restore foreground; later shortcuts use the current window.")]
    private partial void RestoreForegroundFailed();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ending window reacquisition because the foreground changed.")]
    private partial void SweepInterrupted();
}
