using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpHook;
using SharpHook.Data;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length != 1 || !Environment.UserInteractive || !Environment.Is64BitProcess)
            throw new InvalidOperationException("Run on an isolated interactive Windows x64 desktop with an output path.");
        using var target = new Receiver { Text = "SharpHook benchmark — scripted input only" };
        target.Shown += async (_, _) =>
        {
            try
            {
                target.Activate();
                var report = await Task.Run(() => Benchmark(target));
                var json = JsonSerializer.Serialize(report);
                File.WriteAllText(args[0], json);
                Console.WriteLine("::notice title=SharpHook benchmark::" +
                    JsonSerializer.Serialize(report.Select(x => x.Summary())));
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                Console.WriteLine("::error::" + error.ToString().Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A"));
            }
            finally
            {
                target.Close();
            }
        };
        Application.Run(target);
    }

    private static List<Sample> Benchmark(Receiver target)
    {
        using var process = Process.GetCurrentProcess();
        var samples = new List<Sample>();
        // Each mode runs in each position once to reduce order and warmup bias.
        for (var round = 0; round < 3; round++)
        for (var position = 0; position < 3; position++)
        {
            var mode = (round + position) % 3;
            var hookDowns = 0;
            var hookUps = 0;
            var commandMode = false;
            var canaryHits = 0;
            using var hook = mode == 0 ? null : new SimpleGlobalHook();
            using var ready = new ManualResetEventSlim();
            Task? run = null;
            if (hook is not null)
            {
                hook.HookEnabled += (_, _) => ready.Set();
                hook.KeyPressed += (_, e) =>
                {
                    if (!e.IsEventSimulated)
                        return;
                    if (e.Data.KeyCode == KeyCode.VcA)
                        Interlocked.Increment(ref hookDowns);
                    if (mode != 2)
                        return;
                    switch (e.Data.KeyCode)
                    {
                        case KeyCode.VcF23:
                            commandMode = true;
                            e.SuppressEvent = true;
                            break;
                        case KeyCode.VcF24 when commandMode:
                            commandMode = false;
                            Interlocked.Increment(ref canaryHits);
                            e.SuppressEvent = true;
                            break;
                    }
                };
                hook.KeyReleased += (_, e) =>
                {
                    if (!e.IsEventSimulated)
                        return;
                    if (e.Data.KeyCode == KeyCode.VcA)
                        Interlocked.Increment(ref hookUps);
                    if (mode == 2 && e.Data.KeyCode is KeyCode.VcF23 or KeyCode.VcF24)
                        e.SuppressEvent = true;
                };
                run = hook.RunAsync(GlobalHookType.Keyboard, useBackgroundThread: true);
                if (!ready.Wait(TimeSpan.FromSeconds(5)))
                {
                    if (run.IsCompleted)
                        run.GetAwaiter().GetResult();
                    throw new InvalidOperationException($"Hook did not signal readiness; task status: {run.Status}.");
                }
            }

            try
            {
                // Both modes of the same hook see the canary; only matching suppresses it.
                var initial = target.ReceivedCanary;
                Send(target, 0x86, 0);
                Send(target, 0x87, 0);
                for (var i = 0; i < 30; i++)
                    target.TypeA();
                if (target.ReceivedCanary - initial != (mode == 2 ? 0 : 4) ||
                    Volatile.Read(ref canaryHits) != (mode == 2 ? 1 : 0))
                    throw new InvalidOperationException("Canary did not reach the expected destination.");

                Measure("idle", 0, 0);
                Measure("12/s", 100, 12);
                Measure("150/s", 750, 150);
                if (hook is not null && (Volatile.Read(ref hookDowns) != 880 || Volatile.Read(ref hookUps) != 880))
                    throw new InvalidOperationException($"Hook missed events: down={hookDowns}, up={hookUps}.");
            }
            finally
            {
                if (hook is not null)
                {
                    hook.Dispose();
                    run!.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                }
            }

            void Measure(string workload, int count, int rate)
            {
                var latencies = new double[count];
                var cpuBefore = process.TotalProcessorTime;
                var start = Stopwatch.GetTimestamp();
                if (count == 0)
                    Thread.Sleep(TimeSpan.FromSeconds(8));
                for (var i = 0; i < count; i++)
                {
                    latencies[i] = target.TypeA();
                    // Absolute deadlines avoid adding the input latency to the requested period.
                    var remaining = TimeSpan.FromSeconds((i + 1.0) / rate) - Stopwatch.GetElapsedTime(start);
                    if (remaining > TimeSpan.Zero)
                        Thread.Sleep(remaining);
                }
                var elapsed = Stopwatch.GetElapsedTime(start);
                var cpu = process.TotalProcessorTime - cpuBefore;
                samples.Add(new Sample(round, new[] { "off", "pass", "match" }[mode], workload,
                    elapsed.TotalSeconds, cpu.TotalMilliseconds, latencies));
            }
        }
        return samples;
    }

    private sealed record Sample(int Round, string Mode, string Workload, double Seconds, double CpuMs, double[] LatencyUs)
    {
        public object Summary()
        {
            var sorted = LatencyUs.Order().ToArray();
            double? P(double percentile) => sorted.Length == 0 ? null :
                Math.Round(sorted[(int)Math.Ceiling(sorted.Length * percentile) - 1], 2);
            return new { Round, Mode, Workload, Count = sorted.Length, Rate = Math.Round(sorted.Length / Seconds, 1),
                CorePct = Math.Round(CpuMs / (Seconds * 10), 3), P50 = P(.5), P95 = P(.95), P99 = P(.99) };
        }
    }

    private sealed class Receiver : Form
    {
        private readonly AutoResetEvent finished = new(false);
        private int nextId = 100_000;
        private int downId;
        private int upId;
        private int canary;
        private long receivedAt;
        public IntPtr TargetHandle { get; private set; }
        public int ReceivedCanary => Volatile.Read(ref canary);

        protected override void OnShown(EventArgs e)
        {
            TargetHandle = Handle;
            base.OnShown(e);
        }

        public double TypeA()
        {
            var id = ++nextId;
            var start = Send(this, 0x41, id);
            if (!finished.WaitOne(TimeSpan.FromSeconds(2)) || upId != id || downId != id)
                throw new InvalidOperationException($"Expected A down/up #{id}; saw {downId}/{upId}. Check focus.");
            return (receivedAt - start) * 1_000_000.0 / Stopwatch.Frequency;
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg is 0x100 or 0x101)
            {
                if (message.WParam.ToInt64() is 0x86 or 0x87)
                    Interlocked.Increment(ref canary);
                var id = GetMessageExtraInfo().ToInt64();
                if (message.WParam.ToInt64() == 0x41 && id is >= 100_000 and <= int.MaxValue)
                {
                    if (message.Msg == 0x100)
                    {
                        receivedAt = Stopwatch.GetTimestamp();
                        downId = checked((int)id);
                    }
                    else
                    {
                        upId = checked((int)id);
                        finished.Set();
                    }
                }
            }
            base.WndProc(ref message);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                finished.Dispose();
            base.Dispose(disposing);
        }
    }

    private static long Send(Receiver receiver, ushort key, int tag)
    {
        if (GetForegroundWindow() != receiver.TargetHandle)
            throw new InvalidOperationException("The test window is not foreground; no input sent.");
        Input[] inputs =
        [
            new() { Type = 1, Keyboard = new() { Key = key, Extra = (UIntPtr)(uint)tag } },
            new() { Type = 1, Keyboard = new() { Key = key, Extra = (UIntPtr)(uint)tag, Flags = 2 } },
        ];
        var start = Stopwatch.GetTimestamp();
        if (SendInput(2, inputs, Marshal.SizeOf<Input>()) != 2)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return start;
    }

    // INPUT contains a union whose size is set by the larger MOUSEINPUT member on x64.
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
    private static extern IntPtr GetMessageExtraInfo();
    [DllImport("user32")]
    private static extern IntPtr GetForegroundWindow();
}
