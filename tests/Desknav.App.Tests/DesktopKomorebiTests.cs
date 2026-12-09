using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;

using Desknav.App.DesktopRules;

using Microsoft.Extensions.Logging.Abstractions;

namespace Desknav.App.Tests;

public sealed class DesktopKomorebiTests
{
    private const string ExecutableVariable = "DESKNAV_SMOKE_KOMOREBI_EXE";

    public static bool HasIsolatedKomorebi => !string.IsNullOrWhiteSpace(
        Environment.GetEnvironmentVariable(ExecutableVariable));

    [DesktopFact(Skip = "Set DESKNAV_SMOKE_KOMOREBI_EXE on a desktop without a running Komorebi.",
        SkipUnless = nameof(HasIsolatedKomorebi))]
    public async Task ReadsLiveKomorebiStateAndEventsAndRestoresBorderColours()
    {
        Assert.True(Environment.UserInteractive);
        var running = Process.GetProcessesByName("komorebi");
        try
        {
            Assert.Empty(running);
        }
        finally
        {
            foreach (var process in running)
                process.Dispose();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var wm = Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable(ExecutableVariable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--clean-state" },
        }) ?? throw new InvalidOperationException("Could not start the isolated Komorebi.");

        var client = new KomorebiClient(TimeProvider.System);
        try
        {
            // Startup can take several seconds on the hosted desktop.
            string state;
            while (true)
            {
                try
                {
                    state = await client.RunAsync(token, "state");
                    break;
                }
                catch (InvalidOperationException) when (!wm.HasExited && !token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), token);
                }
            }

            if (Environment.GetEnvironmentVariable("DESKNAV_WIRE_CAPTURE") is { } folder)
            {
                File.WriteAllText(Path.Combine(folder, "state.json"), state);
                File.WriteAllText(Path.Combine(folder, "global-state.json"), await client.RunAsync(token, "global-state"));
            }

            Assert.NotEmpty(KomorebiState.Parse(state).MonitorBounds);

            var events = Channel.CreateUnbounded<KomorebiEvent>();
            var reader = new KomorebiEventReader(client, NullLogger<KomorebiEventReader>.Instance, TimeProvider.System);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var reading = reader.RunAsync((notification, _) =>
            {
                events.Writer.TryWrite(notification);
                return Task.CompletedTask;
            }, () => events.Writer.TryComplete(), stop.Token);
            try
            {
                var seeded = await events.Reader.ReadAsync(token);
                Assert.NotEmpty(Assert.IsType<KomorebiState>(seeded.State).MonitorBounds);
                var testOutput = new DirectoryInfo(AppContext.BaseDirectory);
                var fixturePath = Path.Combine(testOutput.Parent!.Parent!.FullName,
                    "Desknav.UIAutomation.Fixture", testOutput.Name, "Desknav.UIAutomation.Fixture.exe");
                using (var fixture = Process.Start(new ProcessStartInfo(fixturePath) { UseShellExecute = false })
                    ?? throw new InvalidOperationException("Could not start the WPF fixture."))
                {
                    try
                    {
                        KomorebiEvent shown;
                        do
                        {
                            shown = await events.Reader.ReadAsync(token);
                        }
                        while (!string.Equals(shown.Window?.Executable, "Desknav.UIAutomation.Fixture.exe",
                            StringComparison.OrdinalIgnoreCase));

                        Assert.NotEqual(0, shown.Window!.Handle);
                        if (Environment.GetEnvironmentVariable("DESKNAV_WIRE_CAPTURE") is { } capture)
                        {
                            var live = await client.RunAsync(token, "state");
                            File.WriteAllText(Path.Combine(capture, "fixture-state.json"), live);
                        }
                    }
                    finally
                    {
                        if (!fixture.HasExited)
                            fixture.Kill();
                        await fixture.WaitForExitAsync(TestContext.Current.CancellationToken);
                    }
                }

                using var border = new WindowModeBorder(client, NullLogger<WindowModeBorder>.Instance, TimeProvider.System);
                await border.StartAsync(token);
                try
                {
                    await WaitForSingleColour(116, 199, 236);
                    border.Publish(true);
                    await WaitForSingleColour(166, 227, 161);
                }
                finally
                {
                    await border.StopAsync(TestContext.Current.CancellationToken);
                }

                await WaitForSingleColour(116, 199, 236);
            }
            finally
            {
                await stop.CancelAsync();
                await reading.WaitAsync(TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            if (!wm.HasExited)
            {
                wm.Kill();
                await wm.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
        }

        async Task WaitForSingleColour(int red, int green, int blue)
        {
            while (true)
            {
                using var global = JsonDocument.Parse(await client.RunAsync(token, "global-state"));
                var single = global.RootElement.GetProperty("border_colours").GetProperty("single");
                if (single.GetProperty("r").GetInt32() == red &&
                    single.GetProperty("g").GetInt32() == green &&
                    single.GetProperty("b").GetInt32() == blue)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), token);
            }
        }
    }
}
