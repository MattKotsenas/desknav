using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed class WindowReacquisition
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
            _logger.LogWarning(ex, "Window reacquisition failed; attempting to retile without further focus changes.");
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
                        _logger.LogDebug("Skipping window reacquisition because a focus-relative command is dispatching.");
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
                    _logger.LogDebug("Window {Handle} did not become foreground in time.", target.Handle);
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
                    _logger.LogWarning(ex, "Komorebi manage failed for {Handle}; ending the sweep.", target.Handle);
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
                            _logger.LogWarning(
                                "Window reacquisition could not restore foreground; later shortcuts use the current window.");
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
            _logger.LogDebug("Ending window reacquisition because the foreground changed.");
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
}
