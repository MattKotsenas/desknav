using System.ComponentModel;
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
        WindowsPointerCursor.Replacement? replacement = null;
        try
        {
            var bitmap = WindowsPointerCursor.CaptureNormalArrow();
            var animate = WindowsPointerCursor.AnimationsEnabled();
            var cursor = PointerOutline.Encode(bitmap, animate);
            await foreach (var active in _mode.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                stoppingToken.ThrowIfCancellationRequested();
                if (active)
                {
                    replacement ??= WindowsPointerCursor.Install(cursor, animate, bitmap);
                }
                else if (replacement is not null)
                {
                    var previous = replacement;
                    replacement = null;
                    previous.Restore();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is Win32Exception or NotSupportedException)
        {
            CursorUnavailable(error);
        }
        finally
        {
            if (replacement is not null)
            {
                try { replacement.Restore(); }
                catch (Exception error) when (error is Win32Exception or NotSupportedException) { CursorUnavailable(error); }
            }

        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Desknav pointer cursor cue is unavailable.")]
    private partial void CursorUnavailable(Exception error);
}
