using System.Buffers;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;

internal static class WireProbe
{
    private static readonly byte[] Request = "{\"type\":\"State\"}\n"u8.ToArray();
    private static readonly byte[] Reply = "{\"monitors\":{\"elements\":[]}}\n"u8.ToArray();
    private const SocketFlags NoFlags = SocketFlags.None;

    internal static async Task<int> Run(string artifacts)
    {
        Console.WriteLine($"::notice::{RuntimeInformation.OSDescription}; {RuntimeInformation.FrameworkDescription}");
        var path = Path.Combine(Path.GetTempPath(), $"dn-{Guid.NewGuid():N}.sock");
        var endpoint = new UnixDomainSocketEndPoint(path);
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(endpoint);
            listener.Listen(16);

            var control = await Exchange(listener, endpoint, "blocking", halfClose: false);
            Require(control.End.StartsWith("TimedOut", StringComparison.Ordinal), $"Opening the send side should prevent EOF: {control}");
            Console.WriteLine($"::notice::No-half-close control: {control}");
            var includeWinSock = OperatingSystem.IsWindows();
            string[] modes = includeWinSock
                ? ["blocking", "async-receive", "managed-connect", "managed-send", "managed-send-native-shutdown", "native-send", "async-peer"]
                : ["blocking", "async-receive", "managed-connect", "managed-send", "async-peer"];
            var samples = int.TryParse(Environment.GetEnvironmentVariable("WIRE_SAMPLES"), out var count) ? count : 8000;
            var stats = modes.ToDictionary(mode => mode, _ => new Stats());
            var random = new Random(int.TryParse(Environment.GetEnvironmentVariable("WIRE_SEED"), out var seed) ? seed : 33);
            for (var trial = 0; trial < samples; trial++)
            {
                random.Shuffle(modes);
                foreach (var mode in modes)
                {
                    var stat = stats[mode];
                    var result = await Exchange(listener, endpoint, mode);
                    stat.Pending += result.NativePending ? 1 : 0;
                    if (result.End == "EOF")
                    {
                        stat.Passed++;
                        continue;
                    }
                    stat.Missing++;
                    stat.FirstFailure ??= $"#{trial + 1} {result}";
                    if (stat.Missing >= 4)
                        break;
                }

                if (stats.Values.Any(stat => stat.Missing >= 4))
                    break;
            }
            var results = stats.Select(entry =>
                $"{entry.Key}: {entry.Value.Passed} complete, {entry.Value.Missing} failed" +
                (entry.Key == "native-send" ? $", {entry.Value.Pending} native WSASend pending completions" : "") +
                (entry.Value.FirstFailure is { } failure ? $"; first miss {failure}" : "")).ToArray();
            Console.WriteLine($"::notice::Interleaved wire results: {string.Join("%0A", results)}");
            await VerifyReceiveCancellation(listener, endpoint);
            File.WriteAllLines(Path.Combine(artifacts, "wire-results.txt"), results);
            return 0;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<Observation> Exchange(Socket listener, UnixDomainSocketEndPoint endpoint,
        string mode, bool halfClose = true)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        var reading = Task.Run(() => ReadAndReply(listener, mode == "async-peer", token), token);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        client.ReceiveTimeout = 2000;
        if (mode == "managed-connect")
            await client.ConnectAsync(endpoint, token);
        else
            client.Connect(endpoint);

        using var completion = mode == "native-send" ? new EventWaitHandle(false, EventResetMode.ManualReset) : null;
        var pending = false;
        for (var sent = 0; sent < Request.Length;)
        {
            int sentNow;
            if (completion is not null)
            {
                completion.Reset();
                var native = NativeWire.Send(client, Request.AsSpan(sent), completion.SafeWaitHandle);
                pending |= native.Pending;
                sentNow = native.Bytes;
            }
            else if (mode is "managed-send" or "managed-send-native-shutdown")
            {
                sentNow = await client.SendAsync(Request.AsMemory(sent), NoFlags, token);
            }
            else
            {
                sentNow = client.Send(Request.AsSpan(sent));
            }
            Require(sentNow > 0, "Could not send the full request.");
            sent += sentNow;
        }

        if (halfClose)
        {
            if (mode is "native-send" or "managed-send-native-shutdown")
                NativeWire.ShutdownSend(client);
            else
                client.Shutdown(SocketShutdown.Send);
        }

        // Keep the client open: closing it would hide a failed half-close.
        var observation = await reading.WaitAsync(token);
        Require(observation.Matched, $"The peer didn't receive the exact request: {observation}");
        if (observation.End == "EOF")
        {
            var bytes = new byte[Reply.Length + 1];
            var length = 0;
            while (length < bytes.Length)
            {
                var read = mode == "async-receive"
                    ? await client.ReceiveAsync(bytes.AsMemory(length), NoFlags, token)
                    : client.Receive(bytes.AsSpan(length));
                if (read == 0)
                    break;
                length += read;
            }
            Require(bytes.AsSpan(0, length).SequenceEqual(Reply), $"Invalid reply to {mode}: {length} bytes.");
        }
        return observation with { NativePending = pending };
    }

    private static async Task<Observation> ReadAndReply(Socket listener, bool receiveAsync, CancellationToken token)
    {
        using var peer = listener.Accept();
        peer.ReceiveTimeout = 1000;
        using var readBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
        readBudget.CancelAfter(TimeSpan.FromSeconds(1));
        var start = Stopwatch.GetTimestamp();
        var bytes = ArrayPool<byte>.Shared.Rent(Request.Length + 1);
        var length = 0;
        try
        {
            while (length < Request.Length + 1)
            {
                var region = bytes.AsMemory(length, Request.Length + 1 - length);
                var read = receiveAsync
                    ? await peer.ReceiveAsync(region, NoFlags, readBudget.Token)
                    : peer.Receive(region.Span);
                if (read == 0)
                {
                    Require(peer.Send(Reply) == Reply.Length, "Could not send full reply.");
                    return Report("EOF");
                }
                length += read;
            }
            return Report("overlong");
        }
        catch (SocketException ex)
        {
            var details = ex.SocketErrorCode == SocketError.TimedOut
                ? $" (readable immediately after timeout: {peer.Poll(0, SelectMode.SelectRead)})" : "";
            return Report(ex.SocketErrorCode + details);
        }
        catch (OperationCanceledException) when (readBudget.IsCancellationRequested)
        {
            return Report("Canceled");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }

        Observation Report(string end) => new(length, bytes.AsSpan(0, length).SequenceEqual(Request), end,
            Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 2), false);
    }

    private static async Task VerifyReceiveCancellation(Socket listener, UnixDomainSocketEndPoint endpoint)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        client.Connect(endpoint);
        using var peer = await listener.AcceptAsync(guard.Token);
        client.Shutdown(SocketShutdown.Send);
        var read = client.ReceiveAsync(new byte[1].AsMemory(), NoFlags, cancel.Token).AsTask();
        Require(!read.IsCompleted, "Precondition: peer is keeping its send side open.");
        await cancel.CancelAsync().WaitAsync(guard.Token);
        try
        {
            await read.WaitAsync(guard.Token);
            throw new InvalidOperationException("Receive unexpectedly succeeded.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token)
        {
            Console.WriteLine("::notice::ReceiveAsync canceled after Shutdown(Send) with a silent, open peer.");
        }
    }

    private static void Require(bool condition, string failure)
    {
        if (!condition)
            throw new InvalidOperationException(failure);
    }

    private sealed class Stats
    {
        internal int Passed, Missing, Pending;
        internal string? FirstFailure;
    }

    private sealed record Observation(int Bytes, bool Matched, string End, double Milliseconds, bool NativePending);
}
