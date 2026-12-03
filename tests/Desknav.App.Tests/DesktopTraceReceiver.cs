using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

using OpenTelemetry.Exporter;

namespace Desknav.App.Tests;

internal sealed class DesktopTraceReceiver : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Uri _endpoint;
    private readonly Task _read;
    private readonly TaskCompletionSource _traces = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _logs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal DesktopTraceReceiver(string expectedOperation = "desknav.hints.point")
    {
        int port;
        using (var reserve = new TcpListener(IPAddress.Loopback, 0))
        {
            reserve.Start();
            port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        }

        _endpoint = new Uri($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add(_endpoint.AbsoluteUri);
        _listener.Start();
        _read = ReadAsync(expectedOperation);
    }

    internal void Configure(OtlpExporterOptions options)
    {
        options.Protocol = OtlpExportProtocol.HttpProtobuf;
        options.Endpoint = _endpoint;
        options.TimeoutMilliseconds = 2000;
    }

    internal Task AssertReceivedAsync(CancellationToken token) =>
        Task.WhenAll(_traces.Task, _logs.Task).WaitAsync(token);

    private async Task ReadAsync(string expectedOperation)
    {
        try
        {
            while (true)
            {
                var request = await _listener.GetContextAsync();
                using var body = new MemoryStream();
                await request.Request.InputStream.CopyToAsync(body);
                var payload = Encoding.UTF8.GetString(body.ToArray());
                if (payload.Contains(expectedOperation, StringComparison.Ordinal))
                    _traces.TrySetResult();
                if (payload.Contains("swallowed=", StringComparison.Ordinal)
                    && payload.Contains("ObservedAt", StringComparison.Ordinal))
                    _logs.TrySetResult();
                request.Response.ContentType = "application/x-protobuf";
                request.Response.Close();
            }
        }
        catch (HttpListenerException) when (!_listener.IsListening)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Close();
        await _read;
    }
}
