using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

using Desknav.ControlPlane;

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
        return new ForegroundWindow(window, IsTerminalWindow(window));
    }

    internal virtual bool IsTerminalWindow(nint window)
    {
        var className = new StringBuilder(128);
        return GetClassName(window, className, className.Capacity) != 0
            && className.ToString() == "CASCADIA_HOSTING_WINDOW_CLASS";
    }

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

    internal virtual Task SendTerminalPrefix(KeyboardKey key)
    {
        // Do not release a modifier owned by the physical keyboard. Matching
        // Kanata's modifier-restoring macros is outside this initial binding.
        if (ModifierDown(0x10) || ModifierDown(0x11) || ModifierDown(0x12)
            || ModifierDown(0x5B) || ModifierDown(0x5C))
        {
            return Task.CompletedTask;
        }

        var destination = (ushort)key;
        Input[] inputs =
        [
            Keyboard(0xA2), Keyboard(0x42), Keyboard(0x42, up: true), Keyboard(0xA2, up: true),
            Keyboard(destination), Keyboard(destination, up: true),
        ];
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not send the complete Terminal prefix.");

        return Task.CompletedTask;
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

    private static Input Keyboard(ushort key, bool up = false) => new()
    {
        Type = 1,
        Data = new InputData { Keyboard = new KeyboardInputData { Key = key, Flags = up ? 2u : 0 } },
    };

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
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int length);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
