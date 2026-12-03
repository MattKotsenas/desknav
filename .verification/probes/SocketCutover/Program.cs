using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Runtime.InteropServices;
using Desknav.App.DesktopRules;

internal static partial class Program
{
    [STAThread]
    private static int Main()
    {
        using var first = CreateFixture(100);
        using var second = CreateFixture(650);
        Exception? failure = null;
        first.Shown += async (_, _) =>
        {
            try
            {
                second.Show();
                var firstWindow = first.Handle;
                var secondWindow = second.Handle;
                await Task.Run(() => DriveManager(firstWindow, secondWindow));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                first.Close();
            }
        };
        Application.Run(first);
        if (failure is null)
            return 0;
        Console.Error.WriteLine(failure);
        Console.WriteLine($"::error::{failure.Message}");
        return 1;
    }

    private static Form CreateFixture(int x) =>
        new() { Text = $"Socket cutover {x}", StartPosition = FormStartPosition.Manual, Bounds = new(x, 100, 300, 225) };

    private static async Task DriveManager(nint first, nint second)
    {
        if (Process.GetProcessesByName("komorebi").Length != 0)
            throw new InvalidOperationException("The probe requires an isolated desktop.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var client = new KomorebiClient(TimeProvider.System);
        using var wm = StartManager();
        try
        {
            await WaitForState(client, wm, token);
            foreach (var window in new[] { first, second })
            {
                _ = SetForegroundWindow(window);
                await Observe(() => GetForegroundWindow() == window, "Could not activate the fixture.", token);
                await client.RunAsync(token, "manage");
            }
            await client.RunAsync(token, "retile");
            await Observe(() => Left(first) != 100 && Left(second) != 650 && Left(first) != Left(second),
                "Fixtures weren't tiled side by side.", token);

            var pipeName = $"desknav-cutover-probe-{Guid.NewGuid():N}";
            await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.RunAsync(token, "subscribe-pipe", pipeName);
            await pipe.WaitForConnectionAsync(token);
            using var lines = new StreamReader(pipe);
            var seed = await lines.ReadLineAsync(token);
            Expect(seed is not null && seed.Contains("AddSubscriberPipe", StringComparison.Ordinal), "Did not receive the subscription seed.");
            using var stopEvents = CancellationTokenSource.CreateLinkedTokenSource(token);
            var events = new ConcurrentQueue<string>();
            var reading = ReadEvents(lines, events, stopEvents.Token);
            try
            {
            for (var i = 0; i < 24; i++)
            {
                var from = GetForegroundWindow();
                Expect(from == first || from == second, "An unrelated window took focus.");
                var target = from == first ? second : first;
                var wasLeft = Left(target) < Left(from);
                var before = $"source 0x{from:X} x={Left(from)}, target 0x{target:X} x={Left(target)}";
                var prior = events.Count;
                await client.RunAsync(token, "focus", wasLeft ? "left" : "right");
                await client.RunAsync(token, "move", wasLeft ? "right" : "left");
                try
                {
                    await Observe(() => GetForegroundWindow() == target &&
                        (wasLeft ? Left(target) > Left(from) : Left(target) < Left(from)),
                        $"Rapid focus/move pair {i + 1} did not apply.", token);
                }
                catch (TimeoutException)
                {
                    var snapshot = KomorebiState.Parse(await client.RunAsync(token, "state"));
                    Console.WriteLine($"::notice::Pair {i + 1} before: {before}; after: x={Left(from)}/{Left(target)}, Windows foreground 0x{GetForegroundWindow():X}, Komorebi tile 0x{snapshot.FocusedTile:X}.");
                    var tail = string.Join(" | ", events.ToArray().Skip(Math.Max(0, prior - 5)).TakeLast(20));
                    Console.WriteLine($"::notice::Command and focus events around miss: {tail}");
                    throw;
                }
            }
            Console.WriteLine("::notice::Production socket client, no CLI: 24/24 rapid focus/move pairs changed focus and swapped fixture tiles.");
            }
            finally
            {
                await stopEvents.CancelAsync();
                try { await reading; }
                catch (OperationCanceledException) when (stopEvents.IsCancellationRequested) { }
                await pipe.DisposeAsync();
                await client.RunAsync(token, "unsubscribe-pipe", pipeName);
            }
        }
        finally
        {
            await StopManager(wm);
        }

        try
        {
            await client.RunAsync(token, "focus", "left");
            throw new Exception("An action succeeded with Komorebi stopped.");
        }
        catch (InvalidOperationException ex) when (ex.InnerException is System.Net.Sockets.SocketException)
        {
            Console.WriteLine("::notice::Production client reported the unavailable endpoint while Komorebi was stopped.");
        }

        using var restarted = StartManager();
        try
        {
            await WaitForState(client, restarted, token);
            Console.WriteLine("::notice::The same production client read live state after a real Komorebi restart.");
        }
        finally
        {
            await StopManager(restarted);
        }
    }

    private static async Task ReadEvents(StreamReader reader, ConcurrentQueue<string> events, CancellationToken token)
    {
        while (await reader.ReadLineAsync(token) is { } line)
        {
            using var json = JsonDocument.Parse(line);
            var message = json.RootElement.GetProperty("event");
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("type", out var type) ||
                type.GetString() is not ("FocusWindow" or "MoveWindow" or "FocusChange" or "Show" or "Destroy"))
                continue;
            var state = KomorebiState.Parse(json.RootElement.GetProperty("state"));
            var direction = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                ? content.GetString()
                : null;
            events.Enqueue($"{type.GetString()} {direction} tile=0x{state.FocusedTile:X}");
        }
    }

    private static Process StartManager()
    {
        var manager = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("DESKNAV_SMOKE_KOMOREBI_EXE")!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--clean-state" },
        }) ?? throw new InvalidOperationException("Could not start Komorebi.");
        _ = AllowSetForegroundWindow(manager.Id);
        return manager;
    }

    private static async Task StopManager(Process manager)
    {
        if (!manager.HasExited)
        {
            manager.Kill();
            await manager.WaitForExitAsync();
        }
    }

    private static async Task WaitForState(KomorebiClient client, Process manager, CancellationToken token)
    {
        while (true)
        {
            try
            {
                Expect(KomorebiState.Parse(await client.RunAsync(token, "state")).MonitorBounds.Count > 0,
                    "No monitor state from live Komorebi.");
                return;
            }
            catch (InvalidOperationException) when (!manager.HasExited && !token.IsCancellationRequested)
            {
                await Task.Delay(100, token);
            }
        }
    }

    private static async Task Observe(Func<bool> check, string description, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        while (!check())
        {
            if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(3))
                throw new TimeoutException(description);
            await Task.Delay(10, token);
        }
    }

    private static int Left(nint window)
    {
        Expect(GetWindowRect(window, out var rect), "Could not read the fixture position.");
        return rect.Left;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32.dll")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out Rect rect);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
