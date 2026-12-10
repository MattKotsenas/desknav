using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Desknav.App;

internal static partial class WindowsPointerCursor
{
    private const uint NormalArrow = 32512; // IDC_ARROW / OCR_NORMAL
    private const uint ReloadSystemCursors = 0x57; // SPI_SETCURSORS
    private const uint GetClientAreaAnimation = 0x1042; // SPI_GETCLIENTAREAANIMATION

    internal static bool AnimationsEnabled() =>
        SystemParametersInfo(GetClientAreaAnimation, 0, out var enabled, 0) != 0 && enabled != 0;

    internal static void Install(string path)
    {
        var cursor = LoadCursorFromFile(path);
        Check(cursor != 0, "Load the generated pointer cursor");
        // SetSystemCursor consumes the non-shared cursor handle.
        Check(SetSystemCursor(cursor, NormalArrow) != 0, "Install the pointer-mode cursor");
    }

    internal static void Restore() =>
        Check(SystemParametersInfo(ReloadSystemCursors, 0, 0, 0) != 0, "Reload the configured cursor scheme");

    internal static unsafe PointerBitmap CaptureNormalArrow()
    {
        RequireStaticArrow();
        var cursor = LoadCursor(0, (nint)NormalArrow);
        Check(cursor != 0, "Load the configured normal arrow");
        Check(GetIconInfo(cursor, out var icon) != 0, "Read the configured normal arrow hotspot");

        nint dc = 0, dib = 0, prior = 0;
        try
        {
            if (icon.Color == 0)
                throw new NotSupportedException("The configured normal cursor is not a color bitmap.");
            Check(GetObject(icon.Color, sizeof(Bitmap), out var shape) != 0, "Read the normal arrow dimensions");
            if (shape.BitsPerPixel != 32 || shape.Width is < 1 or > 128 || shape.Height is < 1 or > 128 ||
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
            Check(GdiFlush() != 0, "Flush the cursor capture bitmap");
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

    private static void RequireStaticArrow()
    {
        // GetIconInfo can return the first frame of an animated cursor.
        using var cursors = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
        if (cursors?.GetValue("Arrow") is not string file || file.Length == 0)
            return;

        using var input = File.OpenRead(file);
        Span<byte> header = stackalloc byte[4];
        input.ReadExactly(header);
        if (!header.SequenceEqual("\0\0\x02\0"u8))
            throw new NotSupportedException("The configured normal cursor is not a static CUR file.");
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
    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static partial int SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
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
    private static partial int GdiFlush();
    [LibraryImport("gdi32.dll")]
    private static partial int DeleteObject(nint handle);
    [LibraryImport("gdi32.dll")]
    private static partial int DeleteDC(nint dc);
}
