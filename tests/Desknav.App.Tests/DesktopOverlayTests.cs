using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

namespace Desknav.App.Tests;

public sealed partial class DesktopOverlayTests(ITestOutputHelper output)
{
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(5);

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

    private static string DesktopExecutable(string project)
    {
        // UseArtifactsOutput puts each project in a sibling folder with the same configuration pivot.
        var testOutput = new DirectoryInfo(AppContext.BaseDirectory);
        return Path.Combine(testOutput.Parent!.Parent!.FullName, project, testOutput.Name, $"{project}.exe");
    }

    private static Process Start(string project, string? argument = null, bool reportKeys = false) =>
        StartExecutable(DesktopExecutable(project), argument, reportKeys);

    private static Process StartExecutable(string executable, string? argument, bool reportKeys)
    {
        Assert.True(File.Exists(executable), $"Build the desktop smoke dependencies: {executable}");
        var start = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = reportKeys,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (argument is not null)
        {
            start.ArgumentList.Add(argument);
        }

        if (reportKeys)
        {
            start.Environment["DESKNAV_REPORT_KEYS"] = "1";
        }

        return Process.Start(start)
            ?? throw new InvalidOperationException($"Could not start {executable}.");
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

    private void CaptureScreenshot(Rect bounds, string fileName)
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
                Path.Combine(directory, fileName),
                System.Drawing.Imaging.ImageFormat.Png);
            output.WriteLine($"Screenshot next to the TRX: {fileName}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ExternalException or ArgumentException)
        {
            output.WriteLine($"Could not save screenshot {fileName}: {error.Message}");
        }
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
}
