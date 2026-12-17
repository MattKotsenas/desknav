using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

using Desknav.ControlPlane;

using Microsoft.Win32.SafeHandles;

namespace Desknav.App;

/// <summary>
/// Windows operations outside keyboard policy. Only the entry-context read runs
/// on the hook thread; deferred output runs on the command actor or pointer worker.
/// </summary>
internal partial class KeyboardDesktop
{
    // Scripted desktop tests override this. Production output must bypass capture.
    internal virtual bool AcceptSimulatedInput => false;

    internal ForegroundWindow ReadForeground()
    {
        var window = ForegroundHandle();
        return new ForegroundWindow(window, ClassifyWindow(window));
    }

    internal virtual unsafe DesktopApp ClassifyWindow(nint window)
    {
        const uint QueryLimitedInformation = 0x1000;
        if (GetWindowThreadProcessId(window, out var id) == 0)
            return DesktopApp.Other;

        using var process = OpenProcess(QueryLimitedInformation, inheritHandle: false, id);
        if (process.IsInvalid)
            return DesktopApp.Other;

        Span<char> image = stackalloc char[1024];
        var size = (uint)image.Length;
        fixed (char* path = image)
        {
            if (!QueryFullProcessImageNameW(process, 0, path, ref size))
                return DesktopApp.Other;
        }

        return ClassifyImageName(Path.GetFileName(new string(image[..(int)size])));
    }

    internal static DesktopApp ClassifyImageName(string imageName)
    {
        var lower = imageName.ToLowerInvariant();
        // Rex's Windows auto-updater renames the running executable in place to *.old-<timestamp>.
        if (lower is "rex.exe" or "rexapp.exe" ||
            lower.StartsWith("rex.exe.old-", StringComparison.Ordinal) ||
            lower.StartsWith("rexapp.exe.old-", StringComparison.Ordinal))
        {
            return DesktopApp.Rex;
        }

        return lower switch
        {
            "msedge.exe" => DesktopApp.Edge,
            "ms-teams.exe" => DesktopApp.Teams,
            "codeflow.exe" => DesktopApp.CodeFlow,
            _ => DesktopApp.Other,
        };
    }

    // Under Windows Enhanced Pointer Precision, a 1-mickey relative move can scale
    // below 1 physical pixel and drop into the sub-pixel accumulator.
    private const int WakeNudge = 5;
    private int _wakeDirection = 1;

    internal virtual void WakePointer()
    {
        var direction = GetCursorPos(out var position) && position.X < WakeNudge ? 1 : _wakeDirection;
        _wakeDirection = -direction;
        SendMouse([Mouse(0x0001, x: direction * WakeNudge)], "wake the pointer");
    }

    internal static void RequestForeground(nint window) => _ = SetForegroundWindow(window);

    internal virtual nint ForegroundHandle() => GetForegroundWindow();

    internal bool SendShortcut(
        KeyboardCommand.AppShortcut shortcut, Func<bool>? admit = null,
        CancellationToken cancellationToken = default)
    {
        // Never release a modifier owned by the physical keyboard just to
        // release and restore modifiers held by the user.
        var hasModifiedChord = shortcut.First.Modifiers != ShortcutModifiers.None
            || shortcut.Remaining.Any(static chord => chord.Modifiers != ShortcutModifiers.None);
        if (hasModifiedChord && (ModifierDown(0x10) || ModifierDown(0x11) || ModifierDown(0x12)
            || ModifierDown(0x5B) || ModifierDown(0x5C)))
        {
            return false;
        }

        var inputs = new List<Input>();
        AddChord(inputs, shortcut.First);
        foreach (var chord in shortcut.Remaining)
            AddChord(inputs, chord);

        Input[] batch = [.. inputs];
        if (ForegroundHandle() != shortcut.Window)
            return false;

        cancellationToken.ThrowIfCancellationRequested();
        if (admit is not null && !admit())
            return false;
        if (SendInput((uint)batch.Length, batch, Marshal.SizeOf<Input>()) != batch.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not send the complete app shortcut.");

        return true;
    }

    private static void AddChord(List<Input> inputs, ShortcutChord chord)
    {
        var start = inputs.Count;
        if ((chord.Modifiers & ShortcutModifiers.Control) != 0)
            inputs.Add(Keyboard(KeyboardKey.LeftControl));
        if ((chord.Modifiers & ShortcutModifiers.Alt) != 0)
            inputs.Add(Keyboard(KeyboardKey.LeftAlt));
        if ((chord.Modifiers & ShortcutModifiers.Shift) != 0)
            inputs.Add(Keyboard(KeyboardKey.LeftShift));
        var modifiersEnd = inputs.Count;

        inputs.Add(Keyboard(chord.Key));
        inputs.Add(Keyboard(chord.Key, up: true));
        for (var i = modifiersEnd - 1; i >= start; i--)
            inputs.Add(Keyboard((KeyboardKey)inputs[i].Data.Keyboard.Key, up: true));
    }

    internal virtual void MovePointer(int x, int y) =>
        SendMouse([Mouse(0x0001, x: x, y: y)], "move the pointer");

    internal virtual void ScrollPointer(PointerControl direction)
    {
        var (flags, delta) = direction switch
        {
            PointerControl.WheelUp => (0x0800u, 120),
            PointerControl.WheelDown => (0x0800u, -120),
            PointerControl.WheelLeft => (0x1000u, -120),
            PointerControl.WheelRight => (0x1000u, 120),
            _ => throw new ArgumentOutOfRangeException(nameof(direction)),
        };
        SendMouse([Mouse(flags, data: unchecked((uint)delta))], "scroll");
    }

    internal virtual void ClickPointer(bool right)
    {
        Input[] click = right ? [Mouse(0x0008), Mouse(0x0010)] : [Mouse(0x0002), Mouse(0x0004)];
        var sent = SendInput(2, click, Marshal.SizeOf<Input>());
        if (sent != 2)
        {
            var error = Marshal.GetLastWin32Error();
            if (sent == 1)
                _ = SendInput(1, [click[1]], Marshal.SizeOf<Input>());
            throw new Win32Exception(error, "Could not send a complete pointer click.");
        }
    }

    internal virtual void PointAt(PhysicalPoint point)
    {
        if (!SetCursorPos(point.X, point.Y))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not move the pointer to the selected hint.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out NativePoint point);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    private static void SendMouse(Input[] inputs, string action)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not {action}.");
    }

    private static Input Mouse(uint flags, int x = 0, int y = 0, uint data = 0) => new()
    {
        Data = new InputData { Mouse = new MouseInputData { X = x, Y = y, Data = data, Flags = flags } },
    };

    private static Input Keyboard(KeyboardKey key, bool up = false)
    {
        var extended = key is KeyboardKey.Left or KeyboardKey.Right or KeyboardKey.Up
            or KeyboardKey.Down or KeyboardKey.PageUp or KeyboardKey.PageDown;
        return new Input
        {
            Type = 1,
            Data = new InputData
            {
                Keyboard = new KeyboardInputData { Key = (ushort)key, Flags = (extended ? 1u : 0) | (up ? 2u : 0) },
            },
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInputData Keyboard;
        [FieldOffset(0)] public MouseInputData Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInputData
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInputData
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint Extra;
    }

    private static bool ModifierDown(int key) => GetAsyncKeyState(key) < 0;

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint id);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* path, ref uint size);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint SendInput(uint count, Input[] inputs, int size);
}
