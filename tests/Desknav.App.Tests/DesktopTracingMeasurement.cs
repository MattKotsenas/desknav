using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;

using Desknav.App.Diagnostics;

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
        using var fixture = Start("Desknav.UIAutomation.Fixture", reportKeys: true);
        using var process = Process.GetCurrentProcess();
        using var simulator = EventSimulator.Create("Desknav tracing measurement");
        var results = new List<object>();
        try
        {
            var ready = await fixture.StandardOutput.ReadLineAsync(token);
            var window = fixture.MainWindowHandle;
            Assert.NotEqual(nint.Zero, window);
            Assert.Equal($"{window.ToInt64()} {fixture.Id}", ready);
            await using var receiver = new DesktopTraceReceiver();

            // Run both modes in each position once.
            foreach (var trace in new[] { false, true, true, false })
            {
                using var host = DesknavRuntime
                    .CreateHostBuilder(trace ? ["--trace"] : [], Dispatcher.CurrentDispatcher)
                    .ConfigureServices((_, services) =>
                    {
                        services.AddSingleton<KeyboardDesktop>(new RecordingKeyboardDesktop());
                        if (trace)
                            services.AddSingleton(_ => new TraceCapture(receiver.Configure));
                    })
                    .Build();
                await host.StartAsync(token);
                try
                {
                    var hook = host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single();
                    await hook.Ready.WaitAsync(token);
                    _ = SetForegroundWindow(window);
                    await ObserveAsync(() => GetForegroundWindow() == window, "Typing fixture did not take focus.", token);

                    // A swallowed Caps/Escape plus a visible X proves the measurement has a working hook.
                    Tap(window, KeyCode.VcCapsLock, KeyCode.VcEscape, KeyCode.VcX);
                    Assert.Equal("down:X", await fixture.StandardOutput.ReadLineAsync(token));
                    Assert.Equal("up:X", await fixture.StandardOutput.ReadLineAsync(token));
                    for (var i = 0; i < 30; i++)
                        await Type();
                    await Measure(0, 0);
                    await Measure(12, 72);
                    await Measure(150, 750);
                }
                finally
                {
                    await host.StopAsync();
                }

                async Task Measure(int rate, int count)
                {
                    var samples = new double[count];
                    var cpuStart = process.TotalProcessorTime;
                    var start = Stopwatch.GetTimestamp();
                    if (count == 0)
                        await Task.Delay(TimeSpan.FromSeconds(5), token);
                    for (var index = 0; index < count; index++)
                    {
                        samples[index] = await Type();
                        var remaining = TimeSpan.FromSeconds((index + 1.0) / rate) - Stopwatch.GetElapsedTime(start);
                        if (remaining > TimeSpan.Zero)
                            await Task.Delay(remaining, token);
                    }

                    var elapsed = Stopwatch.GetElapsedTime(start);
                    var cpuMs = (process.TotalProcessorTime - cpuStart).TotalMilliseconds;
                    Array.Sort(samples);
                    double? Percentile(double fraction) => count == 0 ? null :
                        Math.Round(samples[(int)Math.Ceiling(count * fraction) - 1], 1);
                    results.Add(new { Trace = trace, Rate = rate, ActualRate = Math.Round(count / elapsed.TotalSeconds, 1),
                        Count = count, Seconds = Math.Round(elapsed.TotalSeconds, 2), CpuMs = cpuMs,
                        MedianUs = Percentile(.50), P95Us = Percentile(.95), P99Us = Percentile(.99) });
                }
            }

            var artifact = Environment.GetEnvironmentVariable("DESKNAV_TRACING_MEASUREMENT")
                ?? throw new InvalidOperationException("Set DESKNAV_TRACING_MEASUREMENT to an output file.");
            await File.WriteAllLinesAsync(artifact, results.Select(row => JsonSerializer.Serialize(row)), token);

            async Task<double> Type()
            {
                Assert.Equal(window, GetForegroundWindow());
                var start = Stopwatch.GetTimestamp();
                Assert.Equal(UioHookResult.Success, simulator.SimulateKeyPress(KeyCode.VcX));
                Assert.Equal(UioHookResult.Success, simulator.SimulateKeyRelease(KeyCode.VcX));
                Assert.Equal("down:X", await fixture.StandardOutput.ReadLineAsync(token));
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                Assert.Equal("up:X", await fixture.StandardOutput.ReadLineAsync(token));
                return elapsed;
            }
        }
        finally
        {
            await StopAsync(fixture);
        }
    }
}
