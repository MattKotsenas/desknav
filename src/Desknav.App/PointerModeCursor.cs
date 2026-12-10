using System.ComponentModel;
using System.IO;
using System.Security;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Desknav.App;

internal sealed partial class PointerModeCursor(ILogger<PointerModeCursor> logger) : BackgroundService
{
    private readonly Channel<bool> _mode = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });

    internal void Publish(bool active) => _mode.Writer.TryWrite(active);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? path = null;
        var installed = false;
        try
        {
            var bitmap = WindowsPointerCursor.CaptureNormalArrow();
            var animate = WindowsPointerCursor.AnimationsEnabled();
            var cursor = PointerOutline.Encode(bitmap, animate);
            var file = Path.Combine(Path.GetTempPath(), $"desknav-pointer-{Guid.NewGuid():N}.{(animate ? "ani" : "cur")}");
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                path = file;
                await output.WriteAsync(cursor, stoppingToken).ConfigureAwait(false);
            }

            await foreach (var active in _mode.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                stoppingToken.ThrowIfCancellationRequested();
                if (active == installed)
                    continue;

                if (active)
                    WindowsPointerCursor.Install(path);
                else
                    WindowsPointerCursor.Restore();
                installed = active;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is Win32Exception or NotSupportedException or IOException or UnauthorizedAccessException or SecurityException)
        {
            CursorUnavailable(error);
        }
        finally
        {
            if (installed)
            {
                try { WindowsPointerCursor.Restore(); }
                catch (Win32Exception error) { CursorUnavailable(error); }
            }
            if (path is not null)
            {
                try { File.Delete(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { CursorUnavailable(error); }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Desknav pointer cursor cue is unavailable.")]
    private partial void CursorUnavailable(Exception error);
}
