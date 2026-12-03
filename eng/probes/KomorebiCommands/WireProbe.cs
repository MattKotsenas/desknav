using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;

internal static class WireProbe
{
    private static readonly byte[] Payload = """{"type":"State"}"""u8.ToArray();

    internal static async Task<int> Run(string artifacts)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dn-{Guid.NewGuid():N}.sock");
        var endpoint = new UnixDomainSocketEndPoint(path);
        var results = new List<object>();
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(endpoint);
            listener.Listen(16);

            var control = await Exchange(listener, endpoint, asyncSend: false, halfClose: false);
            RequirePayload(control);
            if (control.End != SocketError.TimedOut.ToString())
                throw new InvalidOperationException($"Open-send control should time out; got {control}.");
            Console.WriteLine($"::notice::Wire control: {control}");

            var failed = false;
            foreach (var asyncSend in new[] { false, true })
            {
                const int exchanges = 4000;
                var i = 0;
                for (; i < exchanges; i++)
                {
                    var result = await Exchange(listener, endpoint, asyncSend, halfClose: true);
                    RequirePayload(result);
                    if (result.End != "EOF")
                    {
                        failed = true;
                        results.Add(new { asyncSend, firstFailure = i + 1, result });
                        Console.WriteLine($"::error::Wire {SendKind(asyncSend)} exchange {i + 1}: complete payload, no EOF; {result}");
                        break;
                    }
                }
                Console.WriteLine($"::notice::Wire {SendKind(asyncSend)}: {i}/{exchanges} received complete payload and EOF.");
                results.Add(new { asyncSend, passed = i, exchanges });
            }
            return failed ? 1 : 0;
        }
        finally
        {
            File.WriteAllText(Path.Combine(artifacts, "wire-results.json"), JsonSerializer.Serialize(results));
            File.Delete(path);
        }
    }

    private static string SendKind(bool asyncSend) => asyncSend ? "async send" : "blocking send";

    private static async Task<Observation> Exchange(
        Socket listener, UnixDomainSocketEndPoint endpoint, bool asyncSend, bool halfClose)
    {
        // Komorebi accepts a one-shot stream and reads it with a blocking 1 s timeout.
        var reading = Task.Run(() =>
        {
            using var peer = listener.Accept();
            peer.ReceiveTimeout = 1000;
            var start = Stopwatch.GetTimestamp();
            var data = new byte[Payload.Length + 1];
            var length = 0;
            try
            {
                while (length < data.Length)
                {
                    var count = peer.Receive(data.AsSpan(length));
                    if (count == 0)
                        return Report("EOF");
                    length += count;
                }
                return Report("overlong payload");
            }
            catch (SocketException error)
            {
                return Report(error.SocketErrorCode.ToString());
            }

            Observation Report(string end) => new(length, data.AsSpan(0, length).SequenceEqual(Payload), end,
                Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 2));
        });

        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        if (asyncSend)
            await client.ConnectAsync(endpoint);
        else
            client.Connect(endpoint);

        for (var sent = 0; sent < Payload.Length;)
        {
            var count = asyncSend
                ? await client.SendAsync(Payload.AsMemory(sent), SocketFlags.None)
                : client.Send(Payload.AsSpan(sent), SocketFlags.None);
            if (count <= 0)
                throw new InvalidOperationException("The client could not send the full test payload.");
            sent += count;
        }

        if (halfClose)
            client.Shutdown(SocketShutdown.Send);

        // Keep the client open: disposing here could deliver EOF and hide a lost half-close.
        return await reading.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static void RequirePayload(Observation result)
    {
        if (result.Bytes != Payload.Length || !result.PayloadMatches)
            throw new InvalidOperationException($"The wire receiver did not get the full payload: {result}.");
    }

    private sealed record Observation(int Bytes, bool PayloadMatches, string End, double ElapsedMs);
}
