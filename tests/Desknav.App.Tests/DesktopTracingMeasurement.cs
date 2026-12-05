using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using SharpHook.Data;
using SharpHook.Simulation;

namespace Desknav.App.Tests;

public sealed partial class DesktopOverlayTests
{
    [DesktopFact]
    public async Task MeasureTracingInputOverhead()
    {
        Assert.True(Environment.UserInteractive);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(100));
        var token = deadline.Token;
        var stalled = Environment.GetEnvironmentVariable("DESKNAV_MEASUREMENT_RECEIVER") == "stalled";
        using var fixture = Start("Desknav.UIAutomation.Fixture", reportKeys: true);
        using var simulator = EventSimulator.Create("Desknav tracing measurement");
        using var drops = new OtelDropListener();
        await using var receiver = new TimingTraceReceiver(stalled);
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf");
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", receiver.Endpoint);
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_TIMEOUT", "30000");
        Environment.SetEnvironmentVariable("OTEL_BLRP_MAX_QUEUE_SIZE", stalled ? "8" : "2048");
        Environment.SetEnvironmentVariable("OTEL_BLRP_MAX_EXPORT_BATCH_SIZE", stalled ? "1" : "512");
        Environment.SetEnvironmentVariable("Logging__OpenTelemetry__LogLevel__Microsoft.Hosting.Lifetime", "None");

        try
        {
            var ready = await fixture.StandardOutput.ReadLineAsync(token);
            var window = fixture.MainWindowHandle;
            Assert.NotEqual(nint.Zero, window);
            Assert.Equal($"{window.ToInt64()} {fixture.Id}", ready);
            var callbacks = new ConcurrentQueue<long>();
            const int rate = 150, count = 600;
            var deliveries = new double[count];
            TimeSpan elapsed;
            using (var host = DesknavRuntime
                .CreateHostBuilder(["--trace"], Dispatcher.CurrentDispatcher)
                .ConfigureServices(services => services.AddSingleton<KeyboardDesktop>(new RecordingKeyboardDesktop()))
                .Build())
            {
                await host.StartAsync(token);
                try
                {
                    var hook = host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single();
                    await hook.Ready.WaitAsync(token);
                    _ = SetForegroundWindow(window);
                    await ObserveAsync(() => GetForegroundWindow() == window, "Typing fixture did not take focus.", token);
                    await CheckEscapeAsync();
                    if (stalled)
                        await receiver.WaitForHoldAsync(token);
                    for (var i = 0; i < 30; i++)
                        await TypeAsync();

                    SharpHookKeyboardService.RecordHookTiming = callbacks.Enqueue;
                    var start = Stopwatch.GetTimestamp();
                    for (var i = 0; i < count; i++)
                    {
                        deliveries[i] = await TypeAsync();
                        var remaining = TimeSpan.FromSeconds((i + 1.0) / rate) - Stopwatch.GetElapsedTime(start);
                        if (remaining > TimeSpan.Zero)
                            await Task.Delay(remaining, token);
                    }
                    elapsed = Stopwatch.GetElapsedTime(start);
                    SharpHookKeyboardService.RecordHookTiming = null;
                    // In the stalled case the receiver has yet to send its first log response.
                    if (stalled)
                        Assert.True(receiver.IsHolding);
                    await CheckEscapeAsync();
                }
                finally
                {
                    SharpHookKeyboardService.RecordHookTiming = null;
                    receiver.Release();
                    await host.StopAsync(token);
                }
            }

            Assert.Equal(2 * count, callbacks.Count);
            Assert.True(receiver.KeyBatches > 0, "OTLP did not receive any key log batch.");
            if (stalled)
                Assert.True(drops.Count > 0, "The SDK did not report a saturated log queue.");
            else
                Assert.Equal(0L, drops.Count);

            var result = JsonSerializer.Serialize(new
            {
                Build = Environment.GetEnvironmentVariable("DESKNAV_MEASUREMENT_BUILD"),
                Stalled = stalled,
                Taps = count,
                TapsPerSecond = Math.Round(count / elapsed.TotalSeconds, 1),
                CallbackUs = Percentiles(callbacks.Select(t => t * 1_000_000.0 / Stopwatch.Frequency).ToArray()),
                DeliveryUs = Percentiles(deliveries),
                OtlpLogDrops = drops.Count,
                receiver.KeyBatches,
            });
            var artifact = Environment.GetEnvironmentVariable("DESKNAV_TRACING_MEASUREMENT")
                ?? throw new InvalidOperationException("Set DESKNAV_TRACING_MEASUREMENT to an output file.");
            await File.WriteAllTextAsync(artifact, result, token);

            async Task CheckEscapeAsync()
            {
                Tap(window, KeyCode.VcCapsLock, KeyCode.VcEscape, KeyCode.VcX);
                Assert.Equal("down:X", await fixture.StandardOutput.ReadLineAsync(token));
                Assert.Equal("up:X", await fixture.StandardOutput.ReadLineAsync(token));
            }

            async Task<double> TypeAsync()
            {
                Assert.Equal(window, GetForegroundWindow());
                var start = Stopwatch.GetTimestamp();
                Assert.Equal(UioHookResult.Success, simulator.SimulateKeyPress(KeyCode.VcX));
                Assert.Equal(UioHookResult.Success, simulator.SimulateKeyRelease(KeyCode.VcX));
                Assert.Equal("down:X", await fixture.StandardOutput.ReadLineAsync(token));
                var microseconds = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                Assert.Equal("up:X", await fixture.StandardOutput.ReadLineAsync(token));
                return microseconds;
            }
        }
        finally
        {
            await StopAsync(fixture);
        }
    }

    private static object Percentiles(double[] values)
    {
        Array.Sort(values);
        double At(double fraction) => Math.Round(values[(int)Math.Ceiling(values.Length * fraction) - 1], 2);
        return new { P50 = At(.50), P95 = At(.95), P99 = At(.99), Max = At(1) };
    }

    private sealed class OtelDropListener : EventListener
    {
        private long _count;
        internal long Count => Interlocked.Read(ref _count);

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "OpenTelemetry-Sdk")
                EnableEvents(source, EventLevel.Warning);
        }

        protected override void OnEventWritten(EventWrittenEventArgs args)
        {
            if (args.EventId == 32
                && args.Payload is [string name, _, long count]
                && name == "BatchLogRecordExportProcessor")
                Interlocked.Add(ref _count, count);
        }
    }

    private sealed class TimingTraceReceiver : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _receive;
        private volatile bool _closing;
        private int _keys;

        internal TimingTraceReceiver(bool stalled)
        {
            int port;
            using (var reservation = new TcpListener(IPAddress.Loopback, 0))
            {
                reservation.Start();
                port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            }
            Endpoint = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Endpoint);
            _listener.Start();
            _receive = ReadAsync(stalled);
        }

        internal string Endpoint { get; }
        internal int KeyBatches => Volatile.Read(ref _keys);
        internal bool IsHolding => _held.Task.IsCompletedSuccessfully && !_release.Task.IsCompleted;
        internal Task WaitForHoldAsync(CancellationToken token) => _held.Task.WaitAsync(token);
        internal void Release() => _release.TrySetResult();

        private async Task ReadAsync(bool stalled)
        {
            try
            {
                while (true)
                {
                    var request = await _listener.GetContextAsync();
                    using var body = new MemoryStream();
                    await request.Request.InputStream.CopyToAsync(body);
                    if (request.Request.Url?.AbsolutePath == "/v1/logs"
                        && Encoding.UTF8.GetString(body.ToArray()).Contains("LogKey", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _keys);
                        if (stalled && _held.TrySetResult())
                            await _release.Task;
                    }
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
            Release();
            _listener.Close();
            await _receive;
        }
    }
}
