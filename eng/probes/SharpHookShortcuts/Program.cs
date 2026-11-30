using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using SharpHook;
using SharpHook.Data;

internal static class Program
{
    private static readonly ConcurrentQueue<(int Message, Keys Key)> Received = new();
    private static readonly Channel<Command> Commands = Channel.CreateUnbounded<Command>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length != 1 || !Environment.UserInteractive || !Environment.Is64BitProcess)
            throw new InvalidOperationException("Run on an isolated Windows x64 desktop with the path to komorebic.");

        using var left = new Receiver("Shortcut probe — left") { Location = new Point(100, 100) };
        using var right = new Receiver("Shortcut probe — right") { Location = new Point(650, 100) };
        using var hints = new HintWindow();
        left.Shown += async (_, _) =>
        {
            try
            {
                right.Show();
                SetForegroundWindow(right.Handle);
                await Probe(left, right, hints, args[0]);
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                Console.WriteLine("::error::" + error.ToString().Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A"));
            }
            finally
            {
                left.Close();
            }
        };
        Application.Run(left);
    }

    private static async Task Probe(Receiver left, Receiver right, HintWindow hints, string komorebic)
    {
        // The fixture stands in for a foreground terminal only during the prefix test.
        var terminalContext = false;
        var mode = Mode.Typing;
        var round = 0;
        PublishedTarget? readyTarget = null;
        var held = new HashSet<KeyCode>();
        using var hook = new SimpleGlobalHook();
        var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.HookEnabled += (_, _) => startup.TrySetResult();
        hook.KeyPressed += (_, e) =>
        {
            var key = e.Data.KeyCode;
            if (held.Contains(key))
            {
                e.SuppressEvent = true;
                return;
            }

            Command? command = null;
            switch (mode, key)
            {
                case (Mode.Typing, KeyCode.VcCapsLock):
                    mode = Mode.Window;
                    break;
                case (Mode.Window, KeyCode.VcF):
                    mode = Mode.Focus;
                    break;
                case (Mode.Focus, KeyCode.VcH):
                    mode = Mode.Typing;
                    command = new Command("focus-left");
                    break;
                case (Mode.Window, KeyCode.VcH) when Volatile.Read(ref terminalContext):
                    mode = Mode.Typing;
                    command = new Command("terminal-prefix");
                    break;
                case (Mode.Window, KeyCode.VcSpace):
                    mode = Mode.Pointer;
                    break;
                case (Mode.Pointer, KeyCode.VcF):
                    mode = Mode.Hints;
                    command = new Command("open-hints", Round: ++round);
                    break;
                case (Mode.Hints, KeyCode.VcA):
                    if (Volatile.Read(ref readyTarget) is { } ready && ready.Round == round)
                    {
                        mode = Mode.Typing;
                        command = new Command("point", ready.Point, round);
                    }
                    break;
                case (Mode.Hints, KeyCode.VcEscape):
                    mode = Mode.Typing;
                    command = new Command("dismiss-hints");
                    break;
                default:
                    return;
            }

            e.SuppressEvent = true;
            held.Add(key);
            if (command is not null)
                Commands.Writer.TryWrite(command);
        };
        hook.KeyReleased += (_, e) => e.SuppressEvent = held.Remove(e.Data.KeyCode);
        var running = hook.RunAsync(GlobalHookType.Keyboard, useBackgroundThread: true);
        try
        {
            if (await Task.WhenAny(startup.Task, running).WaitAsync(TimeSpan.FromSeconds(5)) == running)
            {
                await running;
                throw new InvalidOperationException("Keyboard hook exited during startup.");
            }

            SetForegroundWindow(left.Handle);
            await WaitFor(() => GetForegroundWindow() == left.Handle, "Could not foreground the fixture.");
            Volatile.Write(ref terminalContext, true);
            Tap(left, Keys.CapsLock, Keys.H);
            await Expect("terminal-prefix");
            Send(left, (Keys.LControlKey, false), (Keys.B, false), (Keys.B, true),
                (Keys.LControlKey, true), (Keys.H, false), (Keys.H, true));
            await ExpectKeys(left,
                (0x100, Keys.ControlKey), (0x100, Keys.B), (0x101, Keys.B),
                (0x101, Keys.ControlKey), (0x100, Keys.H), (0x101, Keys.H),
                (0x100, Keys.A), (0x101, Keys.A));
            if (Commands.Reader.TryRead(out var unexpected))
                throw new InvalidOperationException($"Injected prefix re-entered the matcher: {unexpected}");
            Volatile.Write(ref terminalContext, false);
            Report("Caps → h delivered exactly Ctrl+B then H to a terminal stand-in, without re-entry.");

            var start = left.PointToScreen(new Point(50, 70));
            var target = left.PointToScreen(new Point(150, 130));
            Cursor.Position = start;
            Tap(left, Keys.CapsLock, Keys.Space, Keys.F);
            var first = await Expect("open-hints");
            Tap(left, Keys.A); // Deliberately before any label is published.
            await WaitForOrdinaryKey(left);
            if (Commands.Reader.TryRead(out var early) || Cursor.Position != start)
                throw new InvalidOperationException($"Input selected before confirmation: {early}");

            Publish(first.Round, target + new Size(20, 20));
            // Don't let the UI retire the old map before the hook receives the next round.
            Tap(left, Keys.Escape, Keys.CapsLock, Keys.Space, Keys.F, Keys.A);
            await Expect("dismiss-hints");
            var second = await Expect("open-hints");
            await WaitForOrdinaryKey(left);
            if (Commands.Reader.TryRead(out var stale) || Cursor.Position != start)
                throw new InvalidOperationException($"The new round accepted input against the old map: {stale}");
            Clear();
            Publish(second.Round, target);
            Tap(left, Keys.A);
            var point = await Expect("point");
            if (point.Round != second.Round || point.Target != target || Cursor.Position != start)
                throw new InvalidOperationException("The selection did not carry its published target.");
            Cursor.Position = point.Target;
            Clear();
            await ExpectKeys(left, (0x100, Keys.A), (0x101, Keys.A));
            if (Cursor.Position != target || hints.Visible || GetForegroundWindow() != left.Handle)
                throw new InvalidOperationException("The point-only round did not land, close, and retain foreground.");
            Report("The hint fixture rejected A before publication and after Escape/reopen with the old map still published; a confirmed A moved without clicking or stealing focus.");

            // First verify Komorebi can manage and navigate the two fixture windows.
            using var wm = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Path.GetDirectoryName(komorebic)!, "komorebi.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--clean-state" },
            }) ?? throw new InvalidOperationException("Could not start komorebi.");
            try
            {
                AllowSetForegroundWindow(wm.Id);
                await WaitForKomorebi();
                foreach (var fixture in new[] { left, right })
                {
                    SetForegroundWindow(fixture.Handle);
                    await WaitFor(() => GetForegroundWindow() == fixture.Handle, $"Could not focus {fixture.Text}.");
                    await RunKomorebic(komorebic, "manage");
                }
                await RunKomorebic(komorebic, "retile");
                // Komorebi owns tile placement; use the actual horizontal order.
                await WaitFor(() => left.Bounds != new Rectangle(100, 100, 300, 225) &&
                    right.Bounds != new Rectangle(650, 100, 300, 225), "Komorebi did not tile both fixtures.");
                var (leftTile, rightTile) = left.Left < right.Left ? (left, right) : (right, left);
                await NavTo(leftTile, "left", rightTile);
                await NavTo(rightTile, "right", leftTile);

                Tap(rightTile, Keys.CapsLock, Keys.F, Keys.H);
                await Expect("focus-left");
                await RunKomorebic(komorebic, "focus", "left");
                await WaitFor(() => GetForegroundWindow() == leftTile.Handle, "The shortcut did not focus the left window.");
                await ExpectKeys(leftTile, (0x100, Keys.A), (0x101, Keys.A));
                Report("Caps → f → h focused the other window via komorebic; only the typing sentinel reached it.");

            }
            finally
            {
                if (!wm.HasExited)
                {
                    try
                    {
                        await RunKomorebic(komorebic, "stop");
                        await wm.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    finally
                    {
                        if (!wm.HasExited)
                            wm.Kill();
                    }
                }
            }

            async Task WaitForKomorebi()
            {
                var start = Stopwatch.GetTimestamp();
                while (!wm.HasExited && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10))
                {
                    if (await KomorebicExitCode(komorebic, "state") == 0)
                        return;
                    await Task.Delay(100);
                }
                throw new InvalidOperationException(wm.HasExited
                    ? $"komorebi exited before it was ready (code {wm.ExitCode})."
                    : "komorebi did not answer state requests.");
            }
        }
        finally
        {
            hook.Dispose();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }

        void Publish(int forRound, Point point)
        {
            hints.Location = point;
            hints.Show(left);
            if (GetForegroundWindow() != left.Handle)
                throw new InvalidOperationException("Hint window took focus.");
            Volatile.Write(ref readyTarget, new PublishedTarget(forRound, point));
        }

        void Clear()
        {
            Volatile.Write(ref readyTarget, null);
            hints.Hide();
        }

        async Task NavTo(Receiver target, string direction, Receiver from)
        {
            if (GetForegroundWindow() != from.Handle)
            {
                SetForegroundWindow(from.Handle);
                await WaitFor(() => GetForegroundWindow() == from.Handle, "Could not focus the source window");
            }
            await RunKomorebic(komorebic, "focus", direction);
            await WaitFor(() => GetForegroundWindow() == target.Handle,
                $"Komorebi did not focus {direction} (foreground 0x{GetForegroundWindow():X}, expected 0x{target.Handle:X})");
        }
    }

    private static async Task<Command> Expect(string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var command = await Commands.Reader.ReadAsync(timeout.Token);
        if (command.Name != expected)
            throw new InvalidOperationException($"Expected {expected}, received {command}.");
        return command;
    }

    private static async Task ExpectKeys(Receiver target, params (int, Keys)[] expected)
    {
        Tap(target, Keys.A);
        await WaitFor(() => Received.Count >= expected.Length, "Fixture never received the expected keys");
        Drain(expected);
    }

    private static async Task WaitForOrdinaryKey(Receiver target)
    {
        // The current A should not reach the foreground; an unrelated B fences it.
        Tap(target, Keys.B);
        await WaitFor(() => Received.Count >= 2, "Pass-through fence did not arrive");
        Drain([(0x100, Keys.B), (0x101, Keys.B)]);
    }

    private static void Drain((int, Keys)[] expected)
    {
        var actual = new List<(int, Keys)>();
        while (Received.TryDequeue(out var e))
            actual.Add(e);
        if (!actual.SequenceEqual(expected))
            throw new InvalidOperationException($"Expected [{string.Join(", ", expected)}]; received [{string.Join(", ", actual)}].");
    }

    private static async Task WaitFor(Func<bool> condition, string failure)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(5))
                throw new InvalidOperationException(failure);
            await Task.Delay(10);
        }
    }

    private static async Task RunKomorebic(string path, params string[] args)
    {
        var code = await KomorebicExitCode(path, args);
        if (code != 0)
            throw new InvalidOperationException($"komorebic {string.Join(' ', args)} failed with exit code {code}.");
    }

    private static async Task<int> KomorebicExitCode(string path, params string[] args)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch komorebic.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException error)
        {
            if (!process.HasExited)
                process.Kill();
            throw new InvalidOperationException($"komorebic {string.Join(' ', args)} did not exit.", error);
        }
        await stdout;
        if (await stderr is { Length: > 0 } diagnostics)
            Console.Error.WriteLine(diagnostics);
        return process.ExitCode;
    }

    private static void Report(string observation) => Console.WriteLine("::notice title=Shortcut probe::" + observation);

    private static void Tap(Receiver target, params Keys[] keys) =>
        Send(target, keys.SelectMany(key => new[] { (key, false), (key, true) }).ToArray());

    private static void Send(Receiver target, params (Keys Key, bool Up)[] keys)
    {
        if (GetForegroundWindow() != target.Handle)
            throw new InvalidOperationException($"Refused to send keys: {target.Text} is not foreground.");
        var inputs = keys.Select(e => new Input
        {
            Type = 1,
            Keyboard = new KeyboardInput { Key = (ushort)e.Key, Flags = e.Up ? 2u : 0 }
        }).ToArray();
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private sealed class Receiver : Form
    {
        public Receiver(string title)
        {
            Text = title;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(300, 225);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg is 0x100 or 0x101 or 0x104 or 0x105 or 0x201 or 0x202)
                Received.Enqueue((message.Msg, (Keys)message.WParam.ToInt32()));
            base.WndProc(ref message);
        }
    }

    private sealed class HintWindow : Form
    {
        protected override bool ShowWithoutActivation => true;
        public HintWindow()
        {
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            Size = new Size(30, 30);
            Controls.Add(new Label { Text = "A" });
        }
    }

    private enum Mode { Typing, Window, Focus, Pointer, Hints }
    private sealed record PublishedTarget(int Round, Point Point);
    private sealed record Command(string Name, Point Target = default, int Round = 0);

    // x64 INPUT contains a union whose size is set by its MOUSEINPUT member.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public UIntPtr Extra;
    }

    [DllImport("user32", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
