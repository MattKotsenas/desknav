using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

using Desknav.ControlPlane;

using Microsoft.Win32.SafeHandles;

namespace Desknav.App;

/// <summary>
/// Windows operations outside keyboard policy. Only the entry-context read runs
/// on the hook thread; deferred output runs on the command actor or pointer worker.
/// </summary>
internal class KeyboardDesktop
{
    // Scripted desktop tests override this. Production output must bypass capture.
    internal virtual bool AcceptSimulatedInput => false;

    internal ForegroundWindow ReadForeground()
    {
        var window = ForegroundHandle();
        return new ForegroundWindow(window, ClassifyWindow(window));
    }

    internal virtual DesktopApp ClassifyWindow(nint window)
    {
        const uint QueryLimitedInformation = 0x1000;
        if (GetWindowThreadProcessId(window, out var id) == 0)
            return DesktopApp.Other;

        using var process = OpenProcess(QueryLimitedInformation, inheritHandle: false, id);
        if (process.IsInvalid)
            return DesktopApp.Other;

        var image = new StringBuilder(1024);
        var size = (uint)image.Capacity;
        if (!QueryFullProcessImageName(process, 0, image, ref size))
            return DesktopApp.Other;

        return Path.GetFileName(image.ToString()).ToLowerInvariant() switch
        {
            "windowsterminal.exe" => DesktopApp.Terminal,
            "msedge.exe" => DesktopApp.Edge,
            "ms-teams.exe" => DesktopApp.Teams,
            "codeflow.exe" => DesktopApp.CodeFlow,
            _ => DesktopApp.Other,
        };
    }

    internal void RequestForeground(nint window) => _ = SetForegroundWindow(window);

    internal virtual nint ForegroundHandle() => GetForegroundWindow();

    internal virtual async Task RunKomorebi(KeyboardCommand.Komorebi command)
    {
        var start = new ProcessStartInfo("komorebic.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { command.Verb },
        };
        if (command.Argument is { } argument)
            start.ArgumentList.Add(argument);
        if (command.Option is { } option)
            start.ArgumentList.Add(option);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start komorebic.");
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!process.HasExited)
                process.Kill();
            throw;
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"komorebic {command.Verb} exited with code {process.ExitCode}.");
    }

    internal bool SendShortcut(
        KeyboardCommand.AppShortcut shortcut, CancellationToken cancellationToken = default,
        Func<bool>? admit = null)
    {
        // Never release a modifier owned by the physical keyboard just to
        // recreate a Kanata unmod macro.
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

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

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint id);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
