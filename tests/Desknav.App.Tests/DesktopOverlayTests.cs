using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

using Xunit;

namespace Desknav.App.Tests;

public sealed partial class DesktopOverlayTests(ITestOutputHelper output)
{
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(5);

    [DesktopFact]
    public async Task HintGestureShowsLabelsAndEscapeReturnsToTyping()
    {
        Assert.True(Environment.UserInteractive, "Run desktop smoke in a logged-in Windows session.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var cancellationToken = timeout.Token;

        using var fixture = Start(
            "Desknav.UIAutomation.Fixture",
            reportTab: true);
        var fixtureErrors = fixture.StandardError.ReadToEndAsync();
        var failed = false;
        try
        {
            var ready = await fixture.StandardOutput.ReadLineAsync(cancellationToken);
            var window = fixture.MainWindowHandle;
            Assert.Equal($"{window.ToInt64()} {fixture.Id}", ready);
            Assert.NotEqual(nint.Zero, window);
            _ = SetForegroundWindow(window);
            await ObserveAsync(
                () => GetForegroundWindow() == window,
                "The WPF fixture could not take foreground focus.",
                cancellationToken);
            var fixtureBounds = await ReadDesktopAsync(
                () => AutomationElement.FromHandle(window).Current.BoundingRectangle,
                cancellationToken);
            Assert.True(fixtureBounds.Width > 0 && fixtureBounds.Height > 0);

            await ExerciseOverlayAsync(fixture, window, fixtureBounds, cancellationToken);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            await CleanUpAsync(failed, async () =>
            {
                try
                {
                    fixture.StandardInput.Close();
                    await fixture.WaitForExitAsync().WaitAsync(ObservationTimeout);
                }
                catch (TimeoutException)
                {
                    await StopAsync(fixture);
                }

                await WriteOutputAsync("Fixture stderr", fixtureErrors);
            });
        }
    }

    private async Task ExerciseOverlayAsync(
        Process fixture,
        nint window,
        Rect fixtureBounds,
        CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var app = Start("Desknav.App", $"Kanata:Endpoint={listener.LocalEndpoint}");
        var appOutput = app.StandardOutput.ReadToEndAsync();
        var appErrors = app.StandardError.ReadToEndAsync();
        var failed = false;

        try
        {
            using var connection = await listener
                .AcceptTcpClientAsync(cancellationToken);
            await using var writer = new StreamWriter(connection.GetStream())
            {
                NewLine = "\n",
                AutoFlush = true,
            };

            Assert.Equal(window, GetForegroundWindow());
            Assert.Empty(await ReadDesktopAsync(
                () => VisibleText(app.Id, fixtureBounds), cancellationToken));

            // Scripted Kanata frames. This scenario does not exercise the hook.
            await writer.WriteAsync("""
                {"LayerChange":{"new":"base"}}
                {"LayerChange":{"new":"command"}}
                {"MessagePush":{"message":["gesture","command","spc"]}}
                {"LayerChange":{"new":"pointer"}}
                {"MessagePush":{"message":["gesture","pointer","f"]}}
                {"LayerChange":{"new":"command"}}
                """ + "\n");

            await ObserveAsync(
                () => VisibleText(app.Id, fixtureBounds).Count >= 2,
                "The hint gesture did not expose multiple on-screen target labels over the fixture.",
                cancellationToken);
            Assert.Equal(window, GetForegroundWindow());
            Capture(fixtureBounds, "labels");

            await writer.WriteLineAsync(
                """{"MessagePush":{"message":["gesture","command","esc"]}}""");
            await ObserveAsync(
                () => VisibleText(app.Id, fixtureBounds).Count == 0,
                "On-screen target labels remained after Escape.",
                cancellationToken);
            Assert.False(app.HasExited, "Desknav exited while dismissing hints.");

            // Sending base earlier could hide a broken Escape path.
            await writer.WriteLineAsync("""{"LayerChange":{"new":"base"}}""");
            Assert.Equal(window, GetForegroundWindow());
            await Task.Run(
                () => System.Windows.Forms.SendKeys.SendWait("{TAB}"), cancellationToken)
                .WaitAsync(ObservationTimeout, cancellationToken);
            var received = await fixture.StandardOutput
                .ReadLineAsync(cancellationToken).AsTask().WaitAsync(
                    ObservationTimeout, cancellationToken);
            Assert.Equal("received-tab", received);
            Assert.False(app.HasExited, "Desknav exited before the replay connection closed.");

            connection.Client.Shutdown(SocketShutdown.Send);
            await app.WaitForExitAsync(cancellationToken);
            Assert.Equal(0, app.ExitCode);
        }
        catch
        {
            failed = true;
            if (GetForegroundWindow() == window)
            {
                Capture(fixtureBounds, "failure");
            }

            throw;
        }
        finally
        {
            await CleanUpAsync(failed, () => StopAsync(app));
            await CleanUpAsync(failed, () => WriteOutputAsync("Desknav stdout", appOutput));
            await CleanUpAsync(failed, () => WriteOutputAsync("Desknav stderr", appErrors));
        }
    }

    private static HashSet<string> VisibleText(int processId, Rect fixtureBounds)
    {
        var process = new PropertyCondition(AutomationElement.ProcessIdProperty, processId);
        var text = new PropertyCondition(
            AutomationElement.ControlTypeProperty, ControlType.Text);
        HashSet<string> labels = new(StringComparer.Ordinal);

        foreach (AutomationElement surface in AutomationElement.RootElement.FindAll(
            TreeScope.Children, process))
        {
            foreach (AutomationElement element in surface.FindAll(TreeScope.Descendants, text))
            {
                var current = element.Current;
                if (!current.IsOffscreen
                    && current.BoundingRectangle.IntersectsWith(fixtureBounds)
                    && !string.IsNullOrWhiteSpace(current.Name))
                {
                    labels.Add(current.Name);
                }
            }
        }

        return labels;
    }

    private static async Task ObserveAsync(
        Func<bool> condition,
        string failure,
        CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            try
            {
                if (await ReadDesktopAsync(condition, cancellationToken))
                {
                    return;
                }
            }
            catch (ElementNotAvailableException)
            {
                // The overlay can disappear while UI Automation enumerates it.
            }

            await Task.Delay(50, cancellationToken);
        }
        while (clock.Elapsed < ObservationTimeout);

        Assert.Fail(failure);
    }

    private static Task<T> ReadDesktopAsync<T>(Func<T> query, CancellationToken cancellationToken) =>
        Task.Run(query, cancellationToken).WaitAsync(ObservationTimeout, cancellationToken);

    private async Task CleanUpAsync(bool testFailed, Func<Task> cleanUp)
    {
        try
        {
            await cleanUp();
        }
        catch (Exception error) when (testFailed)
        {
            output.WriteLine($"Cleanup after failed assertion: {error}");
        }
    }

    private static Process Start(
        string project, string? argument = null, bool reportTab = false, bool reportKeys = false)
    {
        // UseArtifactsOutput puts each project in a sibling folder with the same configuration pivot.
        var testOutput = new DirectoryInfo(AppContext.BaseDirectory);
        var executable = Path.Combine(
            testOutput.Parent!.Parent!.FullName, project, testOutput.Name, $"{project}.exe");

        Assert.True(File.Exists(executable), $"Build the desktop smoke dependencies: {executable}");
        var start = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = reportTab || reportKeys,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (argument is not null)
        {
            start.ArgumentList.Add(argument);
        }

        if (reportTab)
        {
            start.Environment["DESKNAV_REPORT_TAB"] = "1";
        }

        if (reportKeys)
        {
            start.Environment["DESKNAV_REPORT_KEYS"] = "1";
        }

        return Process.Start(start)
            ?? throw new InvalidOperationException($"Could not start {project}.");
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }
        }

        await process.WaitForExitAsync().WaitAsync(ObservationTimeout);
    }

    private async Task WriteOutputAsync(string name, Task<string> stream)
    {
        var text = await stream.WaitAsync(ObservationTimeout);
        if (!string.IsNullOrWhiteSpace(text))
        {
            output.WriteLine($"{name}:{Environment.NewLine}{text}");
        }
    }

    private void Capture(Rect bounds, string stage)
    {
        var directory = Environment.GetEnvironmentVariable("DESKNAV_DESKTOP_SMOKE_ARTIFACTS");
        if (directory is null || bounds.IsEmpty)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(directory);
            using var bitmap = new System.Drawing.Bitmap((int)bounds.Width, (int)bounds.Height);
            using var graphics = System.Drawing.Graphics.FromImage(bitmap);
            graphics.CopyFromScreen((int)bounds.X, (int)bounds.Y, 0, 0, bitmap.Size);
            bitmap.Save(
                Path.Combine(directory, $"overlay-{stage}.png"),
                System.Drawing.Imaging.ImageFormat.Png);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ExternalException or ArgumentException)
        {
            output.WriteLine($"Could not save {stage} screenshot: {error.Message}");
        }
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
}
