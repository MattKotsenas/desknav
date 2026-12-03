using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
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
    private static readonly string Investigation = Environment.GetEnvironmentVariable("PROBE_CASE") ?? "baseline";
    private static readonly string Framing = Environment.GetEnvironmentVariable("PROBE_FRAMING") ?? "eof";
    private static readonly bool EndWithNewline = Framing is "newline" or "blocking-newline" or "async-receive";
    private static readonly bool BlockingSocket = Framing is "blocking-newline" or "async-receive";
    private static readonly bool BlockingReceive = Framing == "blocking-newline";
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(3);
    private static readonly string Artifacts = Path.Combine("artifacts", "komorebi-command-probe");

    [STAThread]
    private static int Main(string[] args)
    {
        Directory.CreateDirectory(Artifacts);
        if (Investigation == "wire")
            return WireProbe.Run(Artifacts).GetAwaiter().GetResult();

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
        Console.WriteLine($"::notice::Probe exception location: {error.StackTrace?.Split(Environment.NewLine)[0]?.Trim()}");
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
        var checks = new Dictionary<string, string>
        {
            ["Framing"] = BlockingSocket ? "blocking JSON + LF + half-close" :
                EndWithNewline ? "async JSON + LF + half-close" : "async JSON + half-close",
        };
        try
        {
            using (var wm = await StartAsync(manager))
            {
                try
                {
                    await ArrangeAsync(windows);
                    if (Investigation == "tail")
                    {
                        await CompareLfTailsAsync();
                        return;
                    }
                    await using var notifications = await Notifications.SubscribeAsync();
                    await VerifyQueriesAsync(windows);
                    checks["Socket queries and pipe seed"] = "Both queries match CLI observables; direct subscription delivered state";
                    for (var i = 0; i < 240; i++)
                    {
                        // Alternate transport and query order to make early empty replies attributable.
                        var socketFirst = i % 2 == 0;
                        await ReadQueryPairAsync(i % 3 == 0 ? "GlobalState" : "State", socketFirst, $"trial {i + 1}");
                    }
                    checks["Alternating query pairs"] = "240/240 direct and CLI replies contained JSON";
                    var random = new Random(int.Parse(Environment.GetEnvironmentVariable("PROBE_SEED") ?? "101"));
                    if (Investigation == "query")
                    {
                        await VerifyIncompleteFrameControlAsync(windows, notifications);
                        await StressQueriesAsync(notifications);
                        checks["Query stress"] = "2000/2000 direct queries returned valid state objects";
                    }

                    foreach (var verb in new[] { "focus", "move" })
                    {
                        // Balance transport and direction; pair adjacent observations of each transport.
                        var blocks = Investigation == "mixed-focus" ? (verb == "focus" ? 260 : 0) : 40;
                        for (var block = -3; block < blocks; block++)
                        {
                            if (blocks == 0)
                                break;
                            // Use the original mixed harness only as a reproduction control.
                            var transports = Investigation == "mixed-focus"
                                ? Enum.GetValues<Transport>()
                                : new[] { Transport.Cli, Transport.WaitForEof };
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
                                    var notificationStart = notifications.Count;
                                    var sentAfter = DateTimeOffset.UtcNow;
                                    try
                                    {
                                        var sample = await ObserveAsync(verb, transport, direction, Changed);
                                        if (block >= 0)
                                            samples.Add(sample);
                                    }
                                    catch (TimeoutException ex)
                                    {
                                        Console.WriteLine($"::warning::{ex.Message} Block {block}, sample {index}; source 0x{foreground:X}, destination 0x{other:X}, actual foreground 0x{GetForegroundWindow():X}; initial tile X {priorX}/{otherX}, actual {X(foreground)}/{X(other)}.");
                                        Console.WriteLine($"::notice::Focus observation started {sentAfter:O}; timed out {DateTimeOffset.UtcNow:O}.");
                                        await ReportMissAsync(notifications, notificationStart, other);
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

                    await notifications.UnsubscribeAsync();
                    checks["Direct unsubscribe"] = "Removing a subscription closed its live notification pipe";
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
                await using var notifications = await Notifications.SubscribeAsync();
                await VerifyQueriesAsync(windows);
                await notifications.UnsubscribeAsync();
                checks["Queries and subscription after restart"] = "Queries and a fresh subscription worked";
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

        await ExchangeAsync(verb == "focus" ? "FocusWindow" : "MoveWindow",
            direction == "left" ? "Left" : "Right", waitForEof: transport == Transport.WaitForEof);
    }

    private static async Task<string> ExchangeAsync(
        string type, string? content = null, bool waitForEof = true, bool query = false,
        bool? newline = null, bool halfClose = true, Action<string>? trace = null, bool? blocking = null)
    {
        var blockingWrite = blocking ?? BlockingSocket;
        var blockingRead = blocking ?? BlockingReceive;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        if (blockingWrite)
        {
            socket.SendTimeout = 2000;
            socket.ReceiveTimeout = 2000;
            socket.Connect(Endpoint);
        }
        else
        {
            await socket.ConnectAsync(Endpoint, deadline.Token);
        }
        trace?.Invoke("connect");
        var json = content is null
            ? JsonSerializer.Serialize(new { type })
            : JsonSerializer.Serialize(new { type, content });
        var message = Encoding.UTF8.GetBytes((newline ?? EndWithNewline) ? json + "\n" : json);
        for (var sent = 0; sent < message.Length;)
        {
            var count = blockingWrite
                ? socket.Send(message.AsSpan(sent), SocketFlags.None)
                : await socket.SendAsync(message.AsMemory(sent), SocketFlags.None, deadline.Token);
            Require(count != 0, "Socket closed while sending a command.");
            sent += count;
        }
        trace?.Invoke($"sent {message.Length} bytes");
        if (!waitForEof)
            return string.Empty;

        // Match upstream query framing without treating EOF as application acknowledgement.
        if (halfClose)
        {
            socket.Shutdown(SocketShutdown.Send);
            trace?.Invoke("shutdown send");
        }
        if (!query)
        {
            var single = new byte[1];
            var count = blockingRead
                ? socket.Receive(single)
                : await socket.ReceiveAsync(single.AsMemory(), SocketFlags.None, deadline.Token);
            Require(count == 0, $"Unexpected reply to {type}.");
            return string.Empty;
        }

        // On Windows the peer can close between our half-close and construction
        // of a NetworkStream. Receive directly so the buffered reply can still drain.
        using var response = new MemoryStream();
        var buffer = new byte[4096];
        int received;
        while ((received = blockingRead
            ? socket.Receive(buffer)
            : await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, deadline.Token)) != 0)
        {
            if (response.Length == 0)
                trace?.Invoke($"first data {received} bytes");
            response.Write(buffer, 0, received);
        }
        trace?.Invoke($"EOF after {response.Length} bytes");
        return Encoding.UTF8.GetString(response.GetBuffer(), 0, checked((int)response.Length));
    }

    private static async Task CompareLfTailsAsync()
    {
        const int pairs = 8000;
        var random = new Random(int.Parse(Environment.GetEnvironmentVariable("PROBE_SEED") ?? "101"));
        var times = new[] { new List<(double First, double Eof)>(), new List<(double First, double Eof)>() };
        var errors = new[] { new List<string>(), new List<string>() };
        for (var i = 0; i < pairs; i++)
        {
            var first = random.Next(2);
            foreach (var mode in new[] { first, 1 - first })
            {
                var start = Stopwatch.GetTimestamp();
                double firstByte = -1;
                try
                {
                    var state = await ExchangeAsync("State", query: true, newline: true,
                        trace: stage =>
                        {
                            if (stage.StartsWith("first data", StringComparison.Ordinal))
                                firstByte = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        }, blocking: mode == 0);
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Require(KomorebiState.Parse(state).MonitorBounds.Count > 0,
                        "Query did not contain monitor state.");
                    times[mode].Add((firstByte, elapsed));
                }
                catch (Exception ex)
                {
                    errors[mode].Add($"{ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        for (var mode = 0; mode < times.Length; mode++)
        {
            var results = times[mode];
            var ordered = results.Select(x => x.Eof).Order().ToArray();
            Console.WriteLine($"::notice::{(mode == 0 ? "Blocking" : "Async")}: {results.Count}/{pairs} valid queries; " +
                $"first reply max {results.Max(x => x.First):F2} ms, EOF p99.9 {ordered[(int)(ordered.Length * .999)]:F2} ms; " +
                $"EOF >250ms {results.Count(x => x.Eof > 250)}, first reply to EOF >250ms {results.Count(x => x.Eof - x.First > 250)}; " +
                $"EOF max {ordered[^1]:F2} ms; first error {errors[mode].FirstOrDefault() ?? "none"}");
        }
        Require(errors.All(list => list.Count == 0), "At least one LF-framed state exchange failed.");
    }

    private static async Task VerifyIncompleteFrameControlAsync(
        (nint First, nint Second) windows, Notifications notifications)
    {
        // With no LF or half-close, the server's line reader must not dispatch State.
        var unanswered = await ExchangeAsync("State", query: true, newline: false, halfClose: false,
            trace: stage => Console.WriteLine($"::notice::Control no delimiter {DateTimeOffset.UtcNow:O} {stage}"));
        Require(unanswered.Length == 0, "The unframed control unexpectedly produced a reply.");

        // LF alone should dispatch the request; its trailing EOF can still come from the server's read timeout.
        var answered = await ExchangeAsync("State", query: true, newline: true, halfClose: false,
            trace: stage => Console.WriteLine($"::notice::Control LF only {DateTimeOffset.UtcNow:O} {stage}"));
        _ = KomorebiState.Parse(answered);

        var from = GetForegroundWindow();
        var to = Other(windows, from);
        var direction = X(from) < X(to) ? "Right" : "Left";
        Require(KomorebiState.Parse(answered).FocusedTile == from,
            "The focus controls require Windows and Komorebi to agree on the starting window.");
        var before = notifications.Count;

        // This send returns EOF with zero bytes, just like a normally processed focus.
        await ExchangeAsync("FocusWindow", direction, newline: false, halfClose: false);
        var unchanged = KomorebiState.Parse(await ExchangeAsync("State", query: true, newline: true));
        Require(GetForegroundWindow() == from && unchanged.FocusedTile == from &&
            !notifications.SawFocusCommandSince(before),
            "The unframed focus control unexpectedly applied a focus command.");

        // Prove the direction and target are viable. LF is sufficient for processing on the same setup.
        await ExchangeAsync("FocusWindow", direction, newline: true, halfClose: false);
        WaitFor(() => GetForegroundWindow() == to && notifications.SawFocusCommandSince(before),
            "The framed focus control did not apply the focus command.");
        var result = "Both sockets returned EOF; only LF-framed focus reached Komorebi and changed Windows foreground.";
        File.WriteAllText(Path.Combine(Artifacts, "focus-control.txt"), result);
        Console.WriteLine($"::notice::Focus control: {result}");
    }

    private static async Task StressQueriesAsync(Notifications notifications)
    {
        for (var i = 0; i < 2000; i++)
        {
            var type = i % 4 == 0 ? "GlobalState" : "State";
            var trace = new List<string>();
            try
            {
                var reply = await ExchangeAsync(type, query: true,
                    trace: stage => trace.Add($"{DateTimeOffset.UtcNow:O} {stage}"));
                using var json = JsonDocument.Parse(reply);
                Require(json.RootElement.ValueKind == JsonValueKind.Object, $"Reply was {json.RootElement.ValueKind}.");
            }
            catch (Exception ex)
            {
                foreach (var change in trace)
                    Console.WriteLine($"::notice::Query {i + 1} {type} {change}");
                File.WriteAllLines(Path.Combine(Artifacts, "query-miss-stages.txt"), trace);
                File.WriteAllLines(Path.Combine(Artifacts, "query-miss-events.ndjson"), notifications.Snapshot().TakeLast(12));
                throw new InvalidOperationException($"Direct query {i + 1} {type} failed ({trace.LastOrDefault()}): {ex.Message}", ex);
            }
            if (i % 10 == 9)
                await Task.Delay(5);
        }
    }

    private static async Task VerifyQueriesAsync((nint First, nint Second) windows)
    {
        var (rawState, rawCliState) = await ReadQueryPairAsync("State", socketFirst: true, "fixture verification");
        var state = KomorebiState.Parse(rawState);
        var cliState = KomorebiState.Parse(rawCliState);
        Require(state.FocusedTile == cliState.FocusedTile &&
            state.TrackedHandles.Contains(windows.First) && state.TrackedHandles.Contains(windows.Second),
            "Direct state did not match the CLI or track both fixtures.");

        var (rawGlobal, rawCliGlobal) = await ReadQueryPairAsync("GlobalState", socketFirst: true, "fixture verification");
        using var global = JsonDocument.Parse(rawGlobal);
        using var cliGlobal = JsonDocument.Parse(rawCliGlobal);
        Require(JsonElement.DeepEquals(global.RootElement.GetProperty("border_colours"),
            cliGlobal.RootElement.GetProperty("border_colours")), "Direct border colours did not match CLI.");

        File.WriteAllText(Path.Combine(Artifacts, "state.json"), rawState);
        File.WriteAllText(Path.Combine(Artifacts, "global-state.json"), rawGlobal);
    }

    private static async Task<(string Socket, string Cli)> ReadQueryPairAsync(
        string type, bool socketFirst, string phase)
    {
        var argument = type == "State" ? "state" : "global-state";
        async Task<string> ReadAsync(bool socket)
        {
            var path = socket ? "direct socket" : "CLI";
            var started = Stopwatch.GetTimestamp();
            try
            {
                var reply = socket
                    ? await ExchangeAsync(type, query: true)
                    : await Cli.RunAsync(CancellationToken.None, argument);
                using var json = JsonDocument.Parse(reply);
                Require(json.RootElement.ValueKind == JsonValueKind.Object, $"Reply was {json.RootElement.ValueKind}, not an object.");
                return reply;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{phase}: {type} via {path} did not return a JSON object after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms: {ex.Message}", ex);
            }
        }

        var first = await ReadAsync(socketFirst);
        var second = await ReadAsync(!socketFirst);
        return socketFirst ? (first, second) : (second, first);
    }

    private static async Task ReportMissAsync(Notifications notifications, int start, nint expected)
    {
        var frames = notifications.Snapshot();
        var sinceDispatch = frames.Skip(start).ToArray();
        File.WriteAllLines(Path.Combine(Artifacts, "before-miss-events.ndjson"), frames.Take(start).TakeLast(8));
        File.WriteAllLines(Path.Combine(Artifacts, "miss-events.ndjson"), sinceDispatch);
        foreach (var line in sinceDispatch.TakeLast(12))
        {
            using var frame = JsonDocument.Parse(line);
            var root = frame.RootElement;
            var evt = root.GetProperty("event");
            var kind = evt.ValueKind == JsonValueKind.Object ? evt.GetProperty("type").GetString() : evt.GetString();
            Console.WriteLine($"::notice::Miss event: {kind}; manager tile 0x{KomorebiState.Parse(root.GetProperty("state").GetRawText()).FocusedTile:X}.");
        }

        try
        {
            var raw = await ExchangeAsync("State", query: true);
            File.WriteAllText(Path.Combine(Artifacts, "miss-state.json"), raw);
            var state = KomorebiState.Parse(raw);
            Console.WriteLine($"::notice::After miss: expected 0x{expected:X}, manager tile 0x{state.FocusedTile:X}, Windows foreground 0x{GetForegroundWindow():X}, paused {state.IsPaused}, notifications {sinceDispatch.Length}.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"::notice::Could not query state after miss: {ex.Message}");
        }
    }

    private sealed class Notifications : IAsyncDisposable
    {
        private readonly string _name = $"desknav-command-probe-{Guid.NewGuid():N}";
        private readonly ConcurrentQueue<string> _lines = new();
        private readonly NamedPipeServerStream _pipe;
        private readonly Task _read;

        private Notifications()
        {
            _pipe = new NamedPipeServerStream(_name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            _read = ReadAsync();
        }

        internal int Count => _lines.Count;
        internal string[] Snapshot() => _lines.ToArray();

        internal bool SawFocusCommandSince(int index)
        {
            foreach (var line in Snapshot().Skip(index))
            {
                using var notification = JsonDocument.Parse(line);
                var evt = notification.RootElement.GetProperty("event");
                if (evt.ValueKind == JsonValueKind.Object && evt.GetProperty("type").GetString() == "FocusWindow")
                    return true;
            }
            return false;
        }

        internal static async Task<Notifications> SubscribeAsync()
        {
            var reader = new Notifications();
            try
            {
                await ExchangeAsync("AddSubscriberPipe", reader._name);
                WaitFor(() => reader.Count > 0 || reader._read.IsCompleted, "No notification arrived after subscription.");
                if (reader._read.IsCompleted)
                    await reader._read;
                var seed = reader.Snapshot().FirstOrDefault();
                Require(!string.IsNullOrWhiteSpace(seed), "Direct notification subscription did not deliver a nonempty seed.");
                using var first = JsonDocument.Parse(seed!);
                Require(first.RootElement.GetProperty("event").GetProperty("type").GetString() == "AddSubscriberPipe" &&
                    KomorebiState.Parse(first.RootElement.GetProperty("state").GetRawText()).FocusedTile is not null,
                    "Direct subscription did not receive a seed with focused state.");
                return reader;
            }
            catch
            {
                await reader.DisposeAsync();
                throw;
            }
        }

        internal async Task UnsubscribeAsync()
        {
            Require(!_read.IsCompleted, "The subscription closed before unsubscribe.");
            await ExchangeAsync("RemoveSubscriberPipe", _name);
            await _read.WaitAsync(ObservationTimeout);
        }

        private async Task ReadAsync()
        {
            await _pipe.WaitForConnectionAsync();
            using var reader = new StreamReader(_pipe);
            while (await reader.ReadLineAsync() is { } line)
                _lines.Enqueue(line);
        }

        public async ValueTask DisposeAsync()
        {
            await _pipe.DisposeAsync();
            await _read.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            File.WriteAllLines(Path.Combine(Artifacts, $"notifications-{_name}.ndjson"), Snapshot());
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
            throw new InvalidOperationException("Komorebi did not answer the CLI readiness query.");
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
