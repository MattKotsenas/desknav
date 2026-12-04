using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Desknav.ControlPlane;
using Microsoft.Win32.SafeHandles;

namespace Desknav.App.DesktopRules;

internal partial class WindowRuleDesktop(KeyboardDesktop keyboard)
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint CloseMessage = 0x0010;
    private const int HideWindow = 0;
    private const uint MonitorDefaultToNull = 0;

    internal virtual nint ForegroundHandle() => keyboard.ForegroundHandle();

    internal virtual PhysicalRect? MonitorBoundsAt(PhysicalPoint point) =>
        InPhysicalCoordinates(() => ReadBounds(MonitorFromPoint(new Point(point.X, point.Y), MonitorDefaultToNull)));

    internal virtual PhysicalRect? WindowMonitorBounds(nint handle) =>
        InPhysicalCoordinates(() => ReadBounds(MonitorFromWindow(handle, MonitorDefaultToNull)));

    internal virtual unsafe KomorebiWindow? ReadWindow(nint handle)
    {
        var threadId = GetWindowThreadProcessId(handle, out var processId);
        if (threadId == 0)
            return null;

        using var process = OpenProcess(QueryLimitedInformation, false, processId);
        if (process.IsInvalid)
            return null;

        var path = new char[32768];
        var length = (uint)path.Length;
        fixed (char* buffer = path)
        {
            if (!QueryFullProcessImageNameW(process, 0, buffer, ref length))
                return null;
        }

        var title = new char[GetWindowTextLengthW(handle) + 2];
        int titleLength;
        fixed (char* buffer = title)
            titleLength = GetWindowTextW(handle, buffer, title.Length);
        if (titleLength == 0 ||
            GetWindowThreadProcessId(handle, out var currentProcessId) != threadId || currentProcessId != processId)
        {
            return null;
        }

        return new KomorebiWindow(handle, Path.GetFileName(new string(path, 0, (int)length)), new string(title, 0, titleLength));
    }

    internal virtual bool RequestHide(nint handle) =>
        IsWindowVisible(handle) && ShowWindowAsync(handle, HideWindow);

    internal virtual void PostClose(nint handle)
    {
        if (!PostMessageW(handle, CloseMessage, 0, 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private static PhysicalRect? InPhysicalCoordinates(Func<PhysicalRect?> read)
    {
        nint perMonitorAwareV2 = -4;
        var previous = SetThreadDpiAwarenessContext(perMonitorAwareV2);
        if (previous == 0)
            return null;

        try
        {
            return read();
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(previous);
        }
    }

    private static PhysicalRect? ReadBounds(nint monitor)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info))
            return null;

        var rect = info.Monitor;
        var width = (long)rect.Right - rect.Left;
        var height = (long)rect.Bottom - rect.Top;
        return width is > 0 and <= int.MaxValue && height is > 0 and <= int.MaxValue
            ? new PhysicalRect(rect.Left, rect.Top, (int)width, (int)height)
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Point(int x, int y)
    {
        public readonly int X = x;
        public readonly int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor, WorkArea;
        public uint Flags;
    }

    [LibraryImport("user32.dll")]
    private static partial nint SetThreadDpiAwarenessContext(nint context);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(Point point, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint handle, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint handle, out uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial SafeProcessHandle OpenProcess(
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(
        SafeProcessHandle process, uint flags, char* path, ref uint size);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowTextLengthW(nint handle);

    [LibraryImport("user32.dll")]
    private static unsafe partial int GetWindowTextW(nint handle, char* title, int capacity);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint handle);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindowAsync(nint handle, int command);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint handle, uint message, nint wParam, nint lParam);
}
