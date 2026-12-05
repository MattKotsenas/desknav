using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

using Microsoft.Extensions.Configuration;

namespace Desknav.App.Tests;

internal sealed class DesktopTraceReceiver : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Uri _endpoint;
    private readonly Task _read;
    private readonly TaskCompletionSource _traces = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _closing;
    private int _requestCount;
    private int _logRequestCount;
    private readonly TaskCompletionSource _hostLog = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    internal void Configure(IConfigurationBuilder configuration, bool exportLogs = true)
    {
        var settings = new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = _endpoint.AbsoluteUri,
            ["OTEL_EXPORTER_OTLP_TIMEOUT"] = "2000",
        };
        if (!exportLogs)
            settings["Logging:OpenTelemetry:LogLevel:Default"] = "None";
        configuration.AddInMemoryCollection(settings);
    }

    internal Task AssertReceivedAsync(CancellationToken token) =>
        Task.WhenAll(_traces.Task, _logs.Task).WaitAsync(token);

    internal int RequestCount => Volatile.Read(ref _requestCount);

    internal int LogRequestCount => Volatile.Read(ref _logRequestCount);

    internal Task AssertReceivedTraceAsync(CancellationToken token) => _traces.Task.WaitAsync(token);

    internal Task AssertReceivedHostTelemetryAsync(CancellationToken token) =>
        Task.WhenAll(_traces.Task, _hostLog.Task).WaitAsync(token);

    private async Task ReadAsync(string expectedOperation)
    {
        try
        {
            while (true)
            {
                var request = await _listener.GetContextAsync();
                Interlocked.Increment(ref _requestCount);
                if (request.Request.Url?.AbsolutePath == "/v1/logs")
                    Interlocked.Increment(ref _logRequestCount);
                using var body = new MemoryStream();
                await request.Request.InputStream.CopyToAsync(body);
                var payload = Encoding.UTF8.GetString(body.ToArray());
                if (request.Request.Url?.AbsolutePath == "/v1/traces"
                    && payload.Contains(expectedOperation, StringComparison.Ordinal))
                    _traces.TrySetResult();
                if (request.Request.Url?.AbsolutePath == "/v1/logs"
                    && payload.Contains("swallowed=", StringComparison.Ordinal)
                    && payload.Contains("ObservedAt", StringComparison.Ordinal))
                    _logs.TrySetResult();
                if (request.Request.Url?.AbsolutePath == "/v1/logs"
                    && payload.Contains("Hosted runtime telemetry probe", StringComparison.Ordinal))
                    _hostLog.TrySetResult();
                request.Response.ContentType = "application/x-protobuf";
                request.Response.Close();
            }
        }
        catch (HttpListenerException) when (_closing)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        _listener.Close();
        await _read;
    }
}
