using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Desknav.App;

internal static partial class WindowsPointerCursor
{
    private const uint NormalArrow = 32512; // IDC_ARROW / OCR_NORMAL
    private const uint CursorImage = 2; // IMAGE_CURSOR
    private const uint GetClientAreaAnimation = 0x1042; // SPI_GETCLIENTAREAANIMATION

    internal static bool AnimationsEnabled() =>
        SystemParametersInfo(GetClientAreaAnimation, 0, out var enabled, 0) != 0 && enabled != 0;

    internal static PointerBitmap CaptureNormalArrow() => Capture(LoadNormalArrow(), requireStatic: true);

    internal static Replacement? Install(byte[] encoded, bool animate, PointerBitmap original)
    {
        var normal = LoadNormalArrow();
        if (!Capture(normal, requireStatic: true).SameImage(original))
            return null; // The normal role changed since preparation.

        var cursor = LoadOutline(encoded, animate);
        Check(cursor != 0, "Load the generated pointer cursor from memory");
        nint previous = 0;
        try
        {
            var outline = Capture(cursor);
            previous = CopyImage(normal, CursorImage, 0, 0, 0);
            Check(previous != 0, "Copy the normal cursor for restoration");
            var transferred = cursor;
            cursor = 0;
            SetNormalArrow(transferred);
            var replacement = new Replacement(previous, outline);
            previous = 0;
            return replacement;
        }
        finally
        {
            if (cursor != 0)
                _ = DestroyCursor(cursor);
            if (previous != 0)
                _ = DestroyCursor(previous);
        }
    }

    private static unsafe nint LoadOutline(byte[] encoded, bool animate)
    {
        if (!animate)
        {
            // RT_CURSOR is the CUR bitmap preceded by its two hotspot words.
            var resource = new byte[4 + encoded.Length - 22];
            encoded.AsSpan(10, 4).CopyTo(resource);
            encoded.AsSpan(22).CopyTo(resource.AsSpan(4));
            encoded = resource;
        }

        fixed (byte* bits = encoded)
            return CreateIconFromResourceEx(bits, (uint)encoded.Length, 0, 0x00030000, 0, 0, 0);
    }

    internal sealed class Replacement(nint previous, PointerBitmap outline)
    {
        internal void Restore()
        {
            // Don't put our saved arrow back over a known later replacement.
            // Windows has no atomic compare-and-set for system cursor roles.
            try
            {
                if (!Capture(LoadNormalArrow()).SameImage(outline))
                    return;

                var transferred = previous;
                previous = 0;
                SetNormalArrow(transferred);
            }
            finally
            {
                if (previous != 0)
                {
                    _ = DestroyCursor(previous);
                    previous = 0;
                }
            }
        }
    }

    private static nint LoadNormalArrow()
    {
        var cursor = LoadCursor(0, (nint)NormalArrow);
        Check(cursor != 0, "Load the normal cursor");
        return cursor;
    }

    private static void SetNormalArrow(nint cursor) =>
        // SetSystemCursor consumes the non-shared cursor handle.
        Check(SetSystemCursor(cursor, NormalArrow) != 0, "Change the normal cursor role");

    private static unsafe PointerBitmap Capture(nint cursor, bool requireStatic = false)
    {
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
            // A static cursor ignores the frame index. An animated cursor
            // rejects indices outside its frame sequence.
            if (requireStatic && DrawIconEx(dc, 0, 0, cursor, shape.Width, shape.Height, uint.MaxValue, 0, 3) == 0)
                throw new NotSupportedException("The normal cursor does not support static capture.");
            if (requireStatic)
                Check(GdiFlush() != 0, "Flush the cursor capture bitmap");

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
    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial nint CreateIconFromResourceEx(byte* bits, uint size, int icon, uint version,
        int width, int height, uint flags);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int GetIconInfo(nint cursor, out IconInfo info);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int DrawIconEx(nint dc, int x, int y, nint icon, int width, int height,
        uint step, nint brush, uint flags);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int SetSystemCursor(nint cursor, uint role);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint CopyImage(nint image, uint type, int width, int height, uint flags);
    [LibraryImport("user32.dll")]
    private static partial int DestroyCursor(nint cursor);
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
