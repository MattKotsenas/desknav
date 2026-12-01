using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Desknav.App.DesktopRules;

internal static class Program
{
    private enum Transport { Cli, WriteAndClose, WaitForEof }

    private static readonly KomorebiClient Cli = new();
    private static readonly UnixDomainSocketEndPoint Endpoint = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "komorebi", "komorebi.sock"));
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(3);
    private static readonly string Artifacts = Path.Combine("artifacts", "komorebi-command-probe");

    [STAThread]
    private static int Main(string[] args)
    {
        Directory.CreateDirectory(Artifacts);
        Application.EnableVisualStyles();
        using var first = Fixture(100);
        using var second = Fixture(650);
        Exception? error = null;
        first.Shown += async (_, _) =>
        {
            try
            {
                second.Show();
                var handles = (first.Handle, second.Handle);
                await Task.Run(() => RunAsync(Path.Combine(args.Single(), "komorebi.exe"), handles));
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                first.Close();
            }
        };
        Application.Run(first);
        if (error is null)
            return 0;
        Console.Error.WriteLine($"::error::{error.Message}");
        Console.Error.WriteLine(error);
        return 1;
    }

    private static Form Fixture(int x) => new()
    {
        Text = $"Komorebi transport probe {x}",
        StartPosition = FormStartPosition.Manual,
        Bounds = new Rectangle(x, 100, 300, 225),
    };

    private static async Task RunAsync(string manager, (nint First, nint Second) windows)
    {
        if (Process.GetProcessesByName("komorebi").Length != 0)
            throw new InvalidOperationException("The probe requires an isolated desktop without Komorebi running.");

        var samples = new List<Sample>();
        var checks = new Dictionary<string, string>();
        try
        {
            using (var wm = await StartAsync(manager))
            {
                try
                {
                    await ArrangeAsync(windows);
                    var random = new Random(101);
                    foreach (var verb in new[] { "focus", "move" })
                    {
                        // Balance transport and direction; pair adjacent observations of each transport.
                        for (var block = -3; block < 40; block++)
                        {
                            var transports = Enum.GetValues<Transport>();
                            random.Shuffle(transports.AsSpan());
                            foreach (var transport in transports)
                            {
                                for (var index = 0; index < 2; index++)
                                {
                                    var foreground = GetForegroundWindow();
                                    var other = Other(windows, foreground);
                                    var priorX = X(foreground);
                                    var otherX = X(other);
                                    Require(priorX != otherX, "Expected two horizontal tiles.");
                                    var direction = priorX < otherX ? "right" : "left";
                                    bool Changed() => verb == "focus"
                                        ? GetForegroundWindow() == other
                                        : priorX > otherX ? X(foreground) < X(other) : X(foreground) > X(other);
                                    try
                                    {
                                        var sample = await ObserveAsync(verb, transport, direction, Changed);
                                        if (block >= 0)
                                            samples.Add(sample);
                                    }
                                    catch (TimeoutException ex)
                                    {
                                        Console.WriteLine($"::warning::{ex.Message} Block {block}, sample {index}; source 0x{foreground:X}, destination 0x{other:X}, actual foreground 0x{GetForegroundWindow():X}; initial tile X {priorX}/{otherX}, actual {X(foreground)}/{X(other)}.");
                                        throw;
                                    }
                                    await Task.Delay(85);
                                }
                            }
                        }
                    }

                    // Run the no-wait comparison last: an unobserved effect
                    // must not carry over into another transport's result.
                    foreach (var transport in new[] { Transport.Cli, Transport.WaitForEof, Transport.WriteAndClose })
                    {
                        var passed = 0;
                        for (var i = 0; i < 24; i++)
                        {
                            var from = GetForegroundWindow();
                            var other = Other(windows, from);
                            var otherWasLeft = X(other) < X(from);
                            var inward = otherWasLeft ? "left" : "right";
                            var outward = otherWasLeft ? "right" : "left";
                            // Move would be a no-op without focus first. No observation barrier
                            // between commands: await transport completion, as the actor does.
                            await SendAsync(transport, "focus", inward);
                            await SendAsync(transport, "move", outward);
                            bool Applied() => GetForegroundWindow() == other
                                && (otherWasLeft ? X(other) > X(from) : X(other) < X(from));
                            try
                            {
                                WaitFor(Applied, $"Observed wrong result after a rapid {transport} focus/move pair #{i + 1}.");
                                passed++;
                            }
                            catch (TimeoutException ex)
                            {
                                Console.WriteLine($"::warning::{ex.Message} Focus correct: {GetForegroundWindow() == other}; tiles swapped: {(otherWasLeft ? X(other) > X(from) : X(other) < X(from))}.");
                                break;
                            }
                        }
                        checks[$"{transport} rapid pairs (stop at first miss)"] = $"{passed}/24";
                        Require(passed == 24 || transport == Transport.WriteAndClose,
                            $"{transport} missed a rapid pair. See the recorded observations.");
                    }
                }
                finally
                {
                    await StopAsync(wm);
                }
            }

            try
            {
                await SendAsync(Transport.WaitForEof, "focus", "left");
                throw new InvalidOperationException("Direct send succeeded with Komorebi stopped.");
            }
            catch (SocketException ex)
            {
                checks["Direct while stopped"] = ex.SocketErrorCode.ToString();
            }

            using var restarted = await StartAsync(manager);
            try
            {
                await ArrangeAsync(windows);
                var from = GetForegroundWindow();
                var other = Other(windows, from);
                var direction = X(from) < X(other) ? "right" : "left";
                await ObserveAsync("focus", Transport.WaitForEof, direction, () => GetForegroundWindow() == other);
                checks["Direct after restart"] = "Observed expected focus change";
            }
            finally
            {
                await StopAsync(restarted);
            }
        }
        finally
        {
            var summary = samples.GroupBy(s => (s.Verb, s.Transport)).Select(group => new
            {
                group.Key.Verb,
                group.Key.Transport,
                Samples = group.Count(),
                ObservedP50Ms = Percentile(group.Select(s => s.ObservedMs), 0.50),
                ObservedP95Ms = Percentile(group.Select(s => s.ObservedMs), 0.95),
                DispatchP50Ms = Percentile(group.Select(s => s.DispatchMs), 0.50),
                DispatchP95Ms = Percentile(group.Select(s => s.DispatchMs), 0.95),
            }).ToArray();
            File.WriteAllText(Path.Combine(Artifacts, "results.json"),
                JsonSerializer.Serialize(new { summary, checks, samples }, new JsonSerializerOptions { WriteIndented = true }));
            foreach (var row in summary)
                Console.WriteLine($"::notice::{row.Verb} {row.Transport} n={row.Samples}: observed p50/p95 {row.ObservedP50Ms:F3}/{row.ObservedP95Ms:F3} ms; dispatch p50/p95 {row.DispatchP50Ms:F3}/{row.DispatchP95Ms:F3} ms");
            foreach (var check in checks)
                Console.WriteLine($"::notice::{check.Key}: {check.Value}");
        }
    }

    private static async Task<Sample> ObserveAsync(string verb, Transport transport, string direction, Func<bool> changed)
    {
        Require(!changed(), "The expected result was present before dispatch.");
        long started = 0;
        var dispatch = Task.Run(async () =>
        {
            Volatile.Write(ref started, Stopwatch.GetTimestamp());
            await SendAsync(transport, verb, direction);
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        });
        try
        {
            WaitFor(() => changed() || dispatch.IsFaulted, $"No observed {verb} {direction} via {transport}.");
        }
        catch (TimeoutException)
        {
            Console.WriteLine($"::warning::{transport} dispatch status on observation timeout: {dispatch.Status}.");
            throw;
        }
        var observedMs = Stopwatch.GetElapsedTime(Volatile.Read(ref started)).TotalMilliseconds;
        return new(verb, transport.ToString(), direction, observedMs, await dispatch);
    }

    private static async Task SendAsync(Transport transport, string verb, string direction)
    {
        if (transport == Transport.Cli)
        {
            await Cli.RunAsync(CancellationToken.None, verb, direction);
            return;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(Endpoint, deadline.Token);
        var message = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            type = verb == "focus" ? "FocusWindow" : "MoveWindow",
            content = direction == "left" ? "Left" : "Right",
        }));
        for (var sent = 0; sent < message.Length;)
        {
            var count = await socket.SendAsync(message.AsMemory(sent), SocketFlags.None, deadline.Token);
            Require(count != 0, "Socket closed while sending a command.");
            sent += count;
        }
        if (transport == Transport.WaitForEof)
        {
            // Use the upstream query's half-close/read framing without assuming
            // EOF means Komorebi applied a command. EOF only ends this connection.
            socket.Shutdown(SocketShutdown.Send);
            Require(await socket.ReceiveAsync(new byte[1].AsMemory(), SocketFlags.None, deadline.Token) == 0,
                "Unexpected reply to a focus/move command.");
        }
    }

    private static async Task<Process> StartAsync(string manager)
    {
        var wm = Process.Start(new ProcessStartInfo(manager)
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "--clean-state" },
        }) ?? throw new InvalidOperationException("Could not launch Komorebi.");
        try
        {
            AllowSetForegroundWindow(wm.Id);
            for (var i = 0; i < 60 && !wm.HasExited; i++)
            {
                try
                {
                    var state = await Cli.RunAsync(CancellationToken.None, "state");
                    if (state.TrimStart().StartsWith('{'))
                        return wm;
                }
                catch (InvalidOperationException) when (!wm.HasExited)
                {
                }
                await Task.Delay(100);
            }
            throw new InvalidOperationException("Komorebi did not answer the readiness query.");
        }
        catch
        {
            if (!wm.HasExited)
                wm.Kill();
            wm.Dispose();
            throw;
        }
    }

    private static async Task StopAsync(Process wm)
    {
        if (wm.HasExited)
            return;
        try
        {
            await Cli.RunAsync(CancellationToken.None, "stop");
            await wm.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (!wm.HasExited)
                wm.Kill();
        }
    }

    private static async Task ArrangeAsync((nint First, nint Second) windows)
    {
        foreach (var hwnd in new[] { windows.First, windows.Second })
        {
            SetForegroundWindow(hwnd);
            WaitFor(() => GetForegroundWindow() == hwnd, "Could not foreground the fixture.");
            await Cli.RunAsync(CancellationToken.None, "manage");
        }
        await Cli.RunAsync(CancellationToken.None, "retile");
        WaitFor(() => X(windows.First) != 100 && X(windows.Second) != 650
            && X(windows.First) != X(windows.Second), "Komorebi did not tile both fixtures.");
        // Prove that both windows are managed before timing either transport.
        var from = GetForegroundWindow();
        var other = Other(windows, from);
        await ObserveAsync("focus", Transport.Cli, X(from) < X(other) ? "right" : "left",
            () => GetForegroundWindow() == other);
    }

    private static void WaitFor(Func<bool> condition, string error)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) >= ObservationTimeout)
                throw new TimeoutException(error);
            Thread.Sleep(0);
        }
    }

    private static nint Other((nint First, nint Second) windows, nint foreground) =>
        foreground == windows.First ? windows.Second :
        foreground == windows.Second ? windows.First :
        throw new InvalidOperationException($"Unexpected foreground: 0x{foreground:X}.");

    private static int X(nint hwnd)
    {
        Require(GetWindowRect(hwnd, out var rect), $"Could not read window 0x{hwnd:X}.");
        return rect.Left;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static double Percentile(IEnumerable<double> samples, double fraction)
    {
        var ordered = samples.Order().ToArray();
        return ordered[(int)Math.Ceiling(ordered.Length * fraction) - 1];
    }

    private sealed record Sample(string Verb, string Transport, string Direction, double ObservedMs, double DispatchMs);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
}
