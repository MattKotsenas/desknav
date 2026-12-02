using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Desknav.App.DesktopRules;

internal interface IWindowSweepSurface
{
    IReadOnlyList<SweepWindow> Enumerate();
    SweepWindowIdentity? GetIdentity(nint handle);
    SweepWindowIdentity? GetForeground();
    void RequestForeground(nint handle);
}

internal readonly record struct SweepWindowIdentity(nint Handle, uint ThreadId, uint ProcessId);

internal sealed record SweepWindow(
    SweepWindowIdentity Identity, string Title, string ProcessName, int Width, int Height,
    bool Visible, bool Cloaked, bool Child, bool ToolWindow, bool NoActivate);

internal sealed class WindowsSweepSurface : IWindowSweepSurface
{
    private const int WindowStyle = -16;
    private const int ExtendedWindowStyle = -20;
    private const int ChildStyle = 0x40000000;
    private const int ToolWindowStyle = 0x00000080;
    private const int NoActivateStyle = 0x08000000;
    private const uint CloakedAttribute = 14;

    public IReadOnlyList<SweepWindow> Enumerate()
    {
        var handles = new List<nint>();
        if (!EnumWindows((handle, _) =>
            {
                handles.Add(handle);
                return true;
            }, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enumerate top-level windows.");
        }

        var windows = new List<SweepWindow>();
        foreach (var handle in handles)
        {
            if (GetIdentity(handle) is not { } identity || !GetWindowRect(handle, out var rect))
                continue;

            var title = new StringBuilder(Math.Max(0, GetWindowTextLengthW(handle)) + 1);
            _ = GetWindowTextW(handle, title, title.Capacity);
            var style = GetWindowLongW(handle, WindowStyle);
            var extendedStyle = GetWindowLongW(handle, ExtendedWindowStyle);
            _ = DwmGetWindowAttribute(handle, CloakedAttribute, out var cloaked, sizeof(int));

            windows.Add(new SweepWindow(
                identity, title.ToString(), GetProcessName(identity.ProcessId),
                rect.Right - rect.Left, rect.Bottom - rect.Top,
                IsWindowVisible(handle), cloaked != 0, (style & ChildStyle) != 0,
                (extendedStyle & ToolWindowStyle) != 0, (extendedStyle & NoActivateStyle) != 0));
        }

        return windows;
    }

    public SweepWindowIdentity? GetIdentity(nint handle)
    {
        if (handle == 0)
            return null;

        var threadId = GetWindowThreadProcessId(handle, out var processId);
        return threadId == 0 ? null : new SweepWindowIdentity(handle, threadId, processId);
    }

    public SweepWindowIdentity? GetForeground() => GetIdentity(GetForegroundWindow());

    public void RequestForeground(nint handle)
    {
        const byte Alt = 0x12;
        const uint KeyUp = 0x0002;
        const int Restore = 9;

        var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var targetThread = GetWindowThreadProcessId(handle, out _);
        var currentThread = GetCurrentThreadId();
        if (targetThread == 0)
            return;

        // EventListeners used an Alt tap to release Windows' foreground lock.
        // Don't send a key-up for a modifier the user is already holding.
        if (GetAsyncKeyState(Alt) >= 0)
        {
            keybd_event(Alt, 0, 0, 0);
            keybd_event(Alt, 0, KeyUp, 0);
        }

        var attachedForeground = false;
        var attachedTarget = false;
        try
        {
            attachedForeground = foregroundThread != 0 && foregroundThread != currentThread
                && AttachThreadInput(currentThread, foregroundThread, true);
            attachedTarget = targetThread != currentThread && targetThread != foregroundThread
                && AttachThreadInput(currentThread, targetThread, true);
            _ = ShowWindow(handle, Restore);
            _ = BringWindowToTop(handle);
            _ = SetForegroundWindow(handle);
            _ = SetActiveWindow(handle);
        }
        finally
        {
            if (attachedTarget)
                _ = AttachThreadInput(currentThread, targetThread, false);
            if (attachedForeground)
                _ = AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    private static string GetProcessName(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return string.Empty;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsCallback(nint handle, nint parameter);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowTextLengthW(nint handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint handle, StringBuilder title, int capacity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint handle, out Rect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint handle, int index);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint thread, uint other, [MarshalAs(UnmanagedType.Bool)] bool attach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint handle, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint handle);

    [DllImport("user32.dll")]
    private static extern nint SetActiveWindow(nint handle);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint handle, uint attribute, out int value, int size);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint handle);
}
