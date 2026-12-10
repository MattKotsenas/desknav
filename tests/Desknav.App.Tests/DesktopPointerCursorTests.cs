using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Desknav.App.DesktopRules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Win32;

namespace Desknav.App.Tests;

public sealed class DesktopPointerCursorTests
{
    [Fact(Explicit = true)]
    public async Task StartupGeneratesAnOutlineForTheConfiguredWindowsPointer()
    {
        var probe = Environment.GetEnvironmentVariable("DESKNAV_POINTER_PROBE");
        var directory = Environment.GetEnvironmentVariable("DESKNAV_POINTER_CAPTURE");
        Assert.True(File.Exists(probe), "The isolated native cursor capture probe is required.");
        Assert.True(Directory.Exists(directory), "A dedicated capture directory is required.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        using var host = DesknavRuntime.CreateHostBuilder([], Dispatcher.CurrentDispatcher)
            .ConfigureServices((_, services) =>
            {
                services.AddSingleton<KeyboardDesktop, ProbeKeyboardDesktop>();
                services.AddSingleton<KomorebiClient, ProbeKomorebiClient>();
                services.AddSingleton(provider => new WindowModeBorder(
                    new WindowModeBorderTests.RecordingClient(),
                    provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<WindowModeBorder>>(),
                    provider.GetRequiredService<TimeProvider>()));
            }).Build();

        string[] ReadCursorFiles() => Directory.GetFiles(Path.GetTempPath(), "desknav-pointer-*");
        var schemeBeforeStartup = ReadCursorRegistry();
        Assert.Empty(ReadCursorFiles());
        await host.StartAsync(token);
        var stopped = false;
        try
        {
            var keyboard = host.Services.GetServices<IHostedService>().OfType<SharpHookKeyboardService>().Single();
            await keyboard.Ready.WaitAsync(token);

            var start = new ProcessStartInfo(probe!)
            {
                WorkingDirectory = directory!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("--desknav");
            using var capture = Process.Start(start) ?? throw new InvalidOperationException("Could not start cursor capture.");
            try
            {
                var stdout = capture.StandardOutput.ReadToEndAsync(token);
                var stderr = capture.StandardError.ReadToEndAsync(token);
                var exited = capture.WaitForExitAsync(token);
                var request = Path.Combine(directory!, "stop-requested");
                while (!File.Exists(request) && !exited.IsCompleted)
                    await Task.WhenAny(exited, Task.Delay(50, token)).WaitAsync(token);
                if (File.Exists(request))
                {
                    Assert.Empty(ReadCursorFiles());
                    Assert.Equal(schemeBeforeStartup, ReadCursorRegistry());
                    if (Environment.GetEnvironmentVariable("DESKNAV_EXPECT_STATIC") is null)
                        Assert.Throws<NotSupportedException>(() => WindowsPointerCursor.CaptureNormalArrow());
                    else
                        Assert.NotNull(WindowsPointerCursor.CaptureNormalArrow());
                    await host.StopAsync(token);
                    stopped = true;
                    Assert.Empty(ReadCursorFiles());
                    Assert.Equal(schemeBeforeStartup, ReadCursorRegistry());
                }
                await exited;
                var report = await stdout + await stderr;
                await File.WriteAllTextAsync(Path.Combine(directory!, "probe.txt"), report, token);
                Assert.True(capture.ExitCode == 0, report);
            }
            finally
            {
                if (!capture.HasExited)
                    capture.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            if (!stopped)
                await host.StopAsync(CancellationToken.None);
        }
    }

    private static string ReadCursorRegistry()
    {
        using var cursors = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
        Assert.NotNull(cursors);
        return string.Join("\n", cursors.GetValueNames().Order(StringComparer.Ordinal)
            .Select(name => $"{name}: {cursors.GetValueKind(name)} = {cursors.GetValue(name)}"));
    }

    private sealed class ProbeKomorebiClient(TimeProvider time) : KomorebiClient(time)
    {
        internal override Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments) =>
            Task.FromResult(string.Empty);
    }

    private sealed class ProbeKeyboardDesktop : KeyboardDesktop
    {
        internal override bool AcceptSimulatedInput => true;
    }
}
