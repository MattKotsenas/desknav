using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Threading;

using Desknav.App.DesktopRules;
using Desknav.App.Diagnostics;
using Desknav.ControlPlane.Diagnostics;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using SharpHook.Data;

namespace Desknav.App.Tests;

public sealed partial class DesktopOverlayTests
{
    [DesktopFact(Skip = "Set DESKNAV_SMOKE_KOMOREBI_EXE on an isolated Windows desktop.",
        SkipUnless = nameof(DesktopKomorebiTests.HasIsolatedKomorebi), SkipType = typeof(DesktopKomorebiTests))]
    public async Task RealKomorebiFocusExportsQueueWaitAndSocketCall()
    {
        Assert.True(Environment.UserInteractive);
        var running = Process.GetProcessesByName("komorebi");
        try { Assert.Empty(running); }
        finally { foreach (var process in running) process.Dispose(); }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(55));
        var token = timeout.Token;
        using var first = Start("Desknav.UIAutomation.Fixture", reportKeys: true);
        using var second = Start("Desknav.UIAutomation.Fixture", reportKeys: true);
        Process? komorebi = null;
        try
        {
            var a = await ReadWindow(first);
            var b = await ReadWindow(second);
            komorebi = Process.Start(new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DESKNAV_SMOKE_KOMOREBI_EXE")!,
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--clean-state" },
            }) ?? throw new InvalidOperationException("Could not start isolated Komorebi.");
            _ = AllowSetForegroundWindow(komorebi.Id);

            var client = new KomorebiClient(TimeProvider.System);
            while (true)
            {
                try
                {
                    Assert.NotEmpty(KomorebiState.Parse(await client.RunAsync(token, "state")).MonitorBounds);
                    break;
                }
                catch (InvalidOperationException) when (!komorebi.HasExited && !token.IsCancellationRequested)
                {
                    await Task.Delay(100, token);
                }
            }

            foreach (var window in new[] { a, b })
            {
                await Focus(window);
                await client.RunAsync(token, "manage");
            }
            await client.RunAsync(token, "retile");

            double Left(nint window) => AutomationElement.FromHandle(window).Current.BoundingRectangle.Left;
            await ObserveAsync(() => Left(a) != Left(b), "The Komorebi fixtures were not tiled side by side.", token);
            var targetKey = await ReadDesktopAsync(() => Left(a) < Left(b) ? KeyCode.VcL : KeyCode.VcH, token);

            var spans = new ConcurrentQueue<Activity>();
            var completed = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == DesknavTrace.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = span =>
                {
                    spans.Enqueue(span);
                    if (span.OperationName == "desknav.keyboard.command")
                        completed.TrySetResult(span);
                },
            };
            ActivitySource.AddActivityListener(listener);
            await using var receiver = new DesktopTraceReceiver("desknav.komorebi.command");

            using (var host = DesknavRuntime
                .CreateHostBuilder(["--trace"], Dispatcher.CurrentDispatcher)
                .ConfigureServices((_, services) =>
                {
                    services.AddSingleton<KeyboardDesktop>(new RecordingKeyboardDesktop());
                    services.AddSingleton(_ => new TraceCapture(receiver.Configure));
                }).Build())
            {
                await host.StartAsync(token);
                try
                {
                    await host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single().Ready.WaitAsync(token);
                    await Focus(a);
                    Assert.Equal(a, GetForegroundWindow());
                    Tap(a, KeyCode.VcCapsLock, KeyCode.VcF, targetKey);
                    await ObserveAsync(() => GetForegroundWindow() == b, "The traced command did not focus the other Komorebi tile.", token);
                    await completed.Task.WaitAsync(token);
                }
                finally
                {
                    await host.StopAsync();
                }
            }

            await receiver.AssertReceivedAsync(token);
            var command = await completed.Task;
            var root = Assert.Single(spans, span => span.OperationName == "desknav.activation");
            var socket = Assert.Single(spans, span => span.OperationName == "desknav.komorebi.command");
            Assert.Equal(root.TraceId, command.TraceId);
            Assert.Equal(root.SpanId, command.ParentSpanId);
            Assert.Equal(command.TraceId, socket.TraceId);
            Assert.Equal(command.SpanId, socket.ParentSpanId);
            Assert.Equal("focus", socket.GetTagItem("desknav.action"));
            Assert.NotEqual(ActivityStatusCode.Error, socket.Status);
            var queueWait = Assert.IsType<double>(command.GetTagItem("desknav.queue.wait_ms"));
            Assert.True(queueWait >= 0);
            Assert.Null(socket.GetTagItem("desknav.queue.wait_ms"));

            var artifact = Environment.GetEnvironmentVariable("DESKNAV_KOMOREBI_TRACE_SUMMARY")
                ?? throw new InvalidOperationException("Set DESKNAV_KOMOREBI_TRACE_SUMMARY to an output file.");
            await File.WriteAllTextAsync(artifact, JsonSerializer.Serialize(new
            {
                TraceId = root.TraceId.ToString(),
                QueueWaitMs = queueWait,
                SocketMs = socket.Duration.TotalMilliseconds,
                FocusChanged = true,
            }), token);
        }
        finally
        {
            if (komorebi is not null)
            {
                using (komorebi)
                    await StopAsync(komorebi);
            }
            await StopAsync(second);
            await StopAsync(first);
        }

        async Task<nint> ReadWindow(Process fixture)
        {
            var ready = await fixture.StandardOutput.ReadLineAsync(token);
            var window = fixture.MainWindowHandle;
            Assert.NotEqual(nint.Zero, window);
            Assert.Equal($"{window.ToInt64()} {fixture.Id}", ready);
            return window;
        }

        async Task Focus(nint window)
        {
            _ = SetForegroundWindow(window);
            await ObserveAsync(() => GetForegroundWindow() == window, "Could not focus the source fixture.", token);
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
