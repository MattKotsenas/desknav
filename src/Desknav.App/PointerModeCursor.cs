using System.ComponentModel;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Desknav.App;

internal sealed partial class PointerModeCursor(KeyboardDesktop desktop, ILogger<PointerModeCursor> logger) : BackgroundService
{
    private readonly Channel<bool> _mode = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });

    internal void Publish(bool active) => _mode.Writer.TryWrite(active);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var prepared = PrepareRoles();
        List<WindowsPointerCursor.Replacement>? activeReplacements = null;
        try
        {
            await foreach (var active in _mode.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                stoppingToken.ThrowIfCancellationRequested();
                if (active)
                {
                    if (activeReplacements is null && prepared.Count > 0)
                    {
                        activeReplacements = new List<WindowsPointerCursor.Replacement>(prepared.Count);
                        foreach (var role in prepared)
                        {
                            try
                            {
                                if (WindowsPointerCursor.Install(role.Role, role.Outline, role.Original) is { } installed)
                                    activeReplacements.Add(installed);
                            }
                            catch (Exception error) when (error is Win32Exception or NotSupportedException)
                            {
                                CursorUnavailable(error);
                            }
                        }
                    }

                    // Wake Windows' "hide pointer while typing" so the cursor appears immediately.
                    try { desktop.WakePointer(); }
                    catch (Win32Exception error) { CursorUnavailable(error); }
                }
                else if (activeReplacements is not null)
                {
                    RestoreAll(activeReplacements);
                    activeReplacements = null;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (activeReplacements is not null)
                RestoreAll(activeReplacements);
        }
    }

    private List<PreparedRole> PrepareRoles()
    {
        var animated = WindowsPointerCursor.AnimationsEnabled();
        var prepared = new List<PreparedRole>(WindowsPointerCursor.StandardRoles.Length);
        foreach (var role in WindowsPointerCursor.StandardRoles)
        {
            try
            {
                var bitmap = WindowsPointerCursor.CaptureRole(role);
                var outline = PointerOutline.Encode(bitmap, animated);
                prepared.Add(new PreparedRole(role, bitmap, outline));
            }
            catch (Exception error) when (error is Win32Exception or NotSupportedException)
            {
                CursorRoleSkipped(role, error.Message);
            }
        }

        return prepared;
    }

    private void RestoreAll(List<WindowsPointerCursor.Replacement> replacements)
    {
        foreach (var replacement in replacements)
        {
            try { replacement.Restore(); }
            catch (Exception error) when (error is Win32Exception or NotSupportedException) { CursorUnavailable(error); }
        }
    }

    private sealed record PreparedRole(uint Role, PointerBitmap Original, byte[] Outline);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Desknav pointer cursor cue is unavailable.")]
    private partial void CursorUnavailable(Exception error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped pointer cursor role {Role}: {Reason}")]
    private partial void CursorRoleSkipped(uint role, string reason);
}
