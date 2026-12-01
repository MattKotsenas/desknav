using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Desknav.ControlPlane;
using Microsoft.Win32.SafeHandles;

namespace Desknav.App.DesktopRules;

internal class WindowRuleDesktop(KeyboardDesktop keyboard)
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint CloseMessage = 0x0010;
    private const uint MonitorDefaultToNull = 0;

    internal virtual nint ForegroundHandle() => keyboard.ForegroundHandle();

    internal virtual PhysicalRect? MonitorBoundsAt(PhysicalPoint point) =>
        InPhysicalCoordinates(() => ReadBounds(MonitorFromPoint(new Point(point.X, point.Y), MonitorDefaultToNull)));

    internal virtual PhysicalRect? WindowMonitorBounds(nint handle) =>
        InPhysicalCoordinates(() => ReadBounds(MonitorFromWindow(handle, MonitorDefaultToNull)));

    internal virtual KomorebiWindow? ReadWindow(nint handle)
    {
        var threadId = GetWindowThreadProcessId(handle, out var processId);
        if (threadId == 0)
            return null;

        using var process = OpenProcess(QueryLimitedInformation, false, processId);
        if (process.IsInvalid)
            return null;

        var path = new StringBuilder(32768);
        var length = (uint)path.Capacity;
        if (!QueryFullProcessImageNameW(process, 0, path, ref length))
            return null;

        var title = new StringBuilder(GetWindowTextLengthW(handle) + 2);
        if (GetWindowTextW(handle, title, title.Capacity) == 0 ||
            GetWindowThreadProcessId(handle, out var currentProcessId) != threadId || currentProcessId != processId)
        {
            return null;
        }

        return new KomorebiWindow(handle, Path.GetFileName(path.ToString()), title.ToString());
    }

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

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(Point point, uint flags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint handle, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowTextLengthW(nint handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint handle, StringBuilder title, int capacity);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint handle, uint message, nint wParam, nint lParam);
}
