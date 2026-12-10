using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Desknav.App;

// Verification-branch prototype. All capture, encoding and system cursor changes
// happen on this worker, never on the keyboard hook.
internal sealed partial class PointerModeCursor(ILogger<PointerModeCursor> logger, TimeProvider clock) : BackgroundService
{
    private const uint NormalArrow = 32512;
    private const uint ReloadSystemCursors = 0x57;
    private readonly Channel<bool> _mode = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly TaskCompletionSource<PreparationTiming?> _prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task<PreparationTiming?> Prepared => _prepared.Task;

    internal sealed record PreparationTiming(double CaptureMs, double EncodeMs, double WriteMs, double TotalMs);

    internal void Publish(bool active) => _mode.Writer.TryWrite(active);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? path = null;
        var installed = false;
        try
        {
            var started = clock.GetTimestamp();
            var bitmap = CaptureNormalArrow();
            var captured = clock.GetTimestamp();
            var ani = AnimatedPointerOutline.Encode(bitmap);
            var encoded = clock.GetTimestamp();
            path = Path.Combine(Path.GetTempPath(), $"desknav-pointer-{Guid.NewGuid():N}.ani");
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await output.WriteAsync(ani, stoppingToken).ConfigureAwait(false);
            var written = clock.GetTimestamp();
            var timing = new PreparationTiming(
                clock.GetElapsedTime(started, captured).TotalMilliseconds,
                clock.GetElapsedTime(captured, encoded).TotalMilliseconds,
                clock.GetElapsedTime(encoded, written).TotalMilliseconds,
                clock.GetElapsedTime(started, written).TotalMilliseconds);
            CursorPrepared(bitmap.Width, bitmap.Height, bitmap.HotspotX, bitmap.HotspotY);
            _prepared.TrySetResult(timing);

            await foreach (var active in _mode.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                if (active == installed)
                    continue;
                if (active)
                {
                    var animated = LoadCursorFromFile(path);
                    Check(animated != 0, "Load the generated animated cursor");
                    // SetSystemCursor owns this non-shared handle.
                    Check(SetSystemCursor(animated, NormalArrow) != 0, "Swap in the generated animated cursor");
                }
                else
                {
                    Restore();
                }

                installed = active;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is Win32Exception or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            CursorUnavailable(error);
        }
        finally
        {
            _prepared.TrySetResult(null);
            if (installed)
            {
                try { Restore(); }
                catch (Win32Exception error) { CursorUnavailable(error); }
            }
            if (path is not null)
            {
                try { File.Delete(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { CursorUnavailable(error); }
            }
        }
    }

    private static void Restore() =>
        Check(SystemParametersInfo(ReloadSystemCursors, 0, 0, 0) != 0, "Reload the configured cursor scheme");

    private static unsafe PointerBitmap CaptureNormalArrow()
    {
        var cursor = LoadCursor(0, (nint)NormalArrow);
        Check(cursor != 0, "Load the configured normal arrow");
        Check(GetIconInfo(cursor, out var icon) != 0, "Read the configured normal arrow hotspot");

        nint dc = 0, dib = 0, prior = 0;
        try
        {
            if (icon.Color == 0)
                throw new NotSupportedException("The configured normal cursor is not a color bitmap.");
            Check(GetObject(icon.Color, sizeof(Bitmap), out var shape) != 0, "Read the normal arrow dimensions");
            if (shape.Width is < 1 or > 128 || shape.Height is < 1 or > 128 ||
                icon.HotspotX >= shape.Width || icon.HotspotY >= shape.Height)
            {
                throw new NotSupportedException("Unsupported normal cursor dimensions or hotspot.");
            }

            var info = new BitmapInfo
            {
                Size = (uint)sizeof(BitmapInfo), Width = shape.Width, Height = -shape.Height,
                Planes = 1, BitsPerPixel = 32,
            };
            dc = CreateCompatibleDC(0);
            Check(dc != 0, "Create the temporary cursor capture context");
            dib = CreateDIBSection(dc, ref info, 0, out var bits, 0, 0);
            Check(dib != 0 && bits != 0, "Create the temporary cursor capture bitmap");
            prior = SelectObject(dc, dib);
            Check(prior != 0 && prior != -1, "Select the cursor capture bitmap");
            var pixels = new Span<byte>((void*)bits, shape.Width * shape.Height * 4);
            pixels.Clear();
            Check(DrawIconEx(dc, 0, 0, cursor, shape.Width, shape.Height, 0, 0, 3) != 0,
                  "Capture the configured normal arrow pixels");
            return new(shape.Width, shape.Height, (int)icon.HotspotX, (int)icon.HotspotY, pixels.ToArray());
        }
        finally
        {
            if (dc != 0 && prior != 0 && prior != -1)
                _ = SelectObject(dc, prior);
            if (dib != 0)
                _ = DeleteObject(dib);
            if (dc != 0)
                _ = DeleteDC(dc);
            if (icon.Color != 0)
                _ = DeleteObject(icon.Color);
            if (icon.Mask != 0)
                _ = DeleteObject(icon.Mask);
        }
    }

    private static void Check(bool ok, string operation)
    {
        if (!ok)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), operation);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon;
        public uint HotspotX, HotspotY;
        public nint Mask, Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bitmap
    {
        public int Type, Width, Height, RowWidth;
        public ushort Planes, BitsPerPixel;
        public nint Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitsPerPixel;
        public uint Compression, ImageSize;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint UsedColors, ImportantColors;
    }

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW", SetLastError = true)]
    private static partial nint LoadCursor(nint instance, nint name);
    [LibraryImport("user32.dll", EntryPoint = "LoadCursorFromFileW", StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial nint LoadCursorFromFile(string path);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int GetIconInfo(nint cursor, out IconInfo info);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int DrawIconEx(nint dc, int x, int y, nint icon, int width, int height,
        uint step, nint brush, uint flags);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int SetSystemCursor(nint cursor, uint role);
    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    private static partial int SystemParametersInfo(uint action, uint parameter, nint value, uint flags);
    [LibraryImport("gdi32.dll", EntryPoint = "GetObjectW", SetLastError = true)]
    private static partial int GetObject(nint handle, int size, out Bitmap bitmap);
    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage,
        out nint bits, nint section, uint offset);
    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint SelectObject(nint dc, nint handle);
    [LibraryImport("gdi32.dll")]
    private static partial int DeleteObject(nint handle);
    [LibraryImport("gdi32.dll")]
    private static partial int DeleteDC(nint dc);

    [LoggerMessage(Level = LogLevel.Information, Message = "Generated pointer outline from the configured {Width}x{Height} arrow at hotspot ({HotspotX},{HotspotY}).")]
    private partial void CursorPrepared(int width, int height, int hotspotX, int hotspotY);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Desknav pointer cursor cue is unavailable.")]
    private partial void CursorUnavailable(Exception error);
}
