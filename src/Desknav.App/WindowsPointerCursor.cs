using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Desknav.App;

internal static partial class WindowsPointerCursor
{
    private const uint CursorImage = 2; // IMAGE_CURSOR
    private const uint GetClientAreaAnimation = 0x1042; // SPI_GETCLIENTAREAANIMATION

    // Standard Windows system cursor roles (OCR_* / IDC_*). Animated or
    // unsupported roles are skipped individually during startup preparation.
    internal static readonly uint[] StandardRoles =
    [
        32512, // OCR_NORMAL
        32513, // OCR_IBEAM
        32514, // OCR_WAIT
        32515, // OCR_CROSS
        32516, // OCR_UP
        32642, // OCR_SIZENWSE
        32643, // OCR_SIZENESW
        32644, // OCR_SIZEWE
        32645, // OCR_SIZENS
        32646, // OCR_SIZEALL
        32648, // OCR_NO
        32649, // OCR_HAND
        32650, // OCR_APPSTARTING
        32651, // OCR_HELP
    ];

    internal static bool AnimationsEnabled() =>
        SystemParametersInfo(GetClientAreaAnimation, 0, out var enabled, 0) != 0 && enabled != 0;

    internal static PointerBitmap CaptureRole(uint role) => Capture(LoadRole(role), requireStatic: true);

    internal static unsafe Replacement? Install(uint role, byte[] resource, PointerBitmap original)
    {
        var current = LoadRole(role);
        if (!Capture(current, requireStatic: true).SameImage(original))
            return null; // This cursor role changed since preparation.

        nint cursor;
        fixed (byte* bits = resource)
            cursor = CreateIconFromResourceEx(bits, (uint)resource.Length, 0, 0x00030000, 0, 0, 0);
        Check(cursor != 0, "Load the generated pointer cursor from memory");
        nint previous = 0;
        try
        {
            var outline = Capture(cursor);
            previous = CopyImage(current, CursorImage, 0, 0, 0);
            Check(previous != 0, "Copy the system cursor for restoration");
            var transferred = cursor;
            cursor = 0;
            SetRole(role, transferred);
            var replacement = new Replacement(role, previous, outline);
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

    internal sealed class Replacement(uint role, nint previous, PointerBitmap outline)
    {
        internal void Restore()
        {
            // Don't put our saved cursor back over a known later replacement.
            // Windows has no atomic compare-and-set for system cursor roles.
            try
            {
                if (!Capture(LoadRole(role)).SameImage(outline))
                    return;

                var transferred = previous;
                previous = 0;
                SetRole(role, transferred);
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

    private static nint LoadRole(uint role)
    {
        var cursor = LoadCursor(0, (nint)role);
        Check(cursor != 0, $"Load system cursor {role}");
        return cursor;
    }

    private static void SetRole(uint role, nint cursor) =>
        // SetSystemCursor consumes the non-shared cursor handle.
        Check(SetSystemCursor(cursor, role) != 0, $"Change system cursor {role}");

    private static unsafe PointerBitmap Capture(nint cursor, bool requireStatic = false)
    {
        Check(GetIconInfo(cursor, out var icon) != 0, "Read the configured cursor hotspot");

        try
        {
            return icon.Color != 0
                ? CaptureColor(cursor, icon, requireStatic)
                : CaptureMonochrome(icon);
        }
        finally
        {
            if (icon.Color != 0)
                _ = DeleteObject(icon.Color);
            if (icon.Mask != 0)
                _ = DeleteObject(icon.Mask);
        }
    }

    private static unsafe PointerBitmap CaptureColor(nint cursor, IconInfo icon, bool requireStatic)
    {
        nint dc = 0, dib = 0, prior = 0;
        try
        {
            Check(GetObject(icon.Color, sizeof(Bitmap), out var shape) != 0, "Read the cursor dimensions");
            if (shape.BitsPerPixel != 32 || shape.Width is < 1 or > 128 || shape.Height is < 1 or > 128 ||
                icon.HotspotX >= shape.Width || icon.HotspotY >= shape.Height)
            {
                throw new NotSupportedException("Unsupported cursor dimensions or hotspot.");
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
                throw new NotSupportedException("The cursor does not support static capture.");
            if (requireStatic)
                Check(GdiFlush() != 0, "Flush the cursor capture bitmap");

            pixels.Clear();
            Check(DrawIconEx(dc, 0, 0, cursor, shape.Width, shape.Height, 0, 0, 3) != 0,
                  "Capture the configured cursor pixels");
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
        }
    }

    private static unsafe PointerBitmap CaptureMonochrome(IconInfo icon)
    {
        if (icon.Mask == 0)
            throw new NotSupportedException("The cursor has neither a color nor a mask bitmap.");

        Check(GetObject(icon.Mask, sizeof(Bitmap), out var shape) != 0, "Read the monochrome cursor dimensions");
        var width = shape.Width;
        var height = shape.Height / 2;
        if (shape.BitsPerPixel != 1 || shape.Height % 2 != 0 || width is < 1 or > 128 || height is < 1 or > 128 ||
            icon.HotspotX >= width || icon.HotspotY >= height)
        {
            throw new NotSupportedException("Unsupported monochrome cursor dimensions or hotspot.");
        }

        var rowBytes = shape.RowWidth;
        var maskBits = new byte[rowBytes * shape.Height];
        fixed (byte* buffer = maskBits)
            Check(GetBitmapBits(icon.Mask, maskBits.Length, buffer) == maskBits.Length, "Read the monochrome cursor mask");

        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var andRow = y * rowBytes;
            var xorRow = (y + height) * rowBytes;
            for (var x = 0; x < width; x++)
            {
                var bit = 0x80 >> (x & 7);
                var andSet = (maskBits[andRow + (x >> 3)] & bit) != 0;
                var xorSet = (maskBits[xorRow + (x >> 3)] & bit) != 0;
                if (andSet && !xorSet)
                    continue; // Transparent.

                var pixel = ((y * width) + x) * 4;
                // Opaque white for (AND=0, XOR=1); opaque black for (AND=0, XOR=0)
                // and for XOR-invert strokes (AND=1, XOR=1, e.g. classic I-beam)
                // so the rainbow outline frames the stroke cleanly on any background.
                byte value = (!andSet && xorSet) ? (byte)255 : (byte)0;
                pixels[pixel] = value;
                pixels[pixel + 1] = value;
                pixels[pixel + 2] = value;
                pixels[pixel + 3] = 255;
            }
        }

        return new(width, height, (int)icon.HotspotX, (int)icon.HotspotY, pixels);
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
    private static unsafe partial int GetBitmapBits(nint handle, int count, byte* bits);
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
