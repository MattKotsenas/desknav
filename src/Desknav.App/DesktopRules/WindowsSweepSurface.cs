using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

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

internal sealed partial class WindowsSweepSurface : IWindowSweepSurface
{
    private const int WindowStyle = -16;
    private const int ExtendedWindowStyle = -20;
    private const int ChildStyle = 0x40000000;
    private const int ToolWindowStyle = 0x00000080;
    private const int NoActivateStyle = 0x08000000;
    private const uint CloakedAttribute = 14;

    public unsafe IReadOnlyList<SweepWindow> Enumerate()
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

            var title = new char[Math.Max(0, GetWindowTextLengthW(handle)) + 1];
            int titleLength;
            fixed (char* buffer = title)
                titleLength = GetWindowTextW(handle, buffer, title.Length);
            var style = GetWindowLongW(handle, WindowStyle);
            var extendedStyle = GetWindowLongW(handle, ExtendedWindowStyle);
            _ = DwmGetWindowAttribute(handle, CloakedAttribute, out var cloaked, sizeof(int));

            windows.Add(new SweepWindow(
                identity, new string(title, 0, titleLength), GetProcessName(identity.ProcessId),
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

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumWindows(EnumWindowsCallback callback, nint parameter);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint handle);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowTextLengthW(nint handle);

    [LibraryImport("user32.dll")]
    private static unsafe partial int GetWindowTextW(nint handle, char* title, int capacity);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint handle, out Rect rect);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowLongW(nint handle, int index);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint handle, out uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);

    [LibraryImport("user32.dll")]
    private static partial void keybd_event(byte key, byte scan, uint flags, nuint extra);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint thread, uint other, [MarshalAs(UnmanagedType.Bool)] bool attach);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint handle, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(nint handle);

    [LibraryImport("user32.dll")]
    private static partial nint SetActiveWindow(nint handle);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(nint handle, uint attribute, out int value, int size);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint handle);
}
