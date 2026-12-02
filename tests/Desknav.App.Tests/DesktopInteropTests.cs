using System.Globalization;
using System.IO;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

namespace Desknav.App.Tests;

public sealed partial class DesktopOverlayTests
{
    [DesktopFact]
    public async Task NativeWindowRulesRecognizeReadAndCloseTheFixture()
    {
        Assert.True(Environment.UserInteractive, "Run desktop smoke in a logged-in Windows session.");
        const string title = "Desknav fixture — Écran 日本語";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var source = DesktopExecutable("Desknav.UIAutomation.Fixture");
        var staging = Directory.CreateTempSubdirectory("desknav-interop-");
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(staging.FullName, "Écran 日本語"));
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!))
                File.Copy(file, Path.Combine(folder.FullName, Path.GetFileName(file)));

            // Keep the apphost's embedded DLL name, but give its process image an identity
            // the production keyboard classifier recognizes.
            var executable = Path.Combine(folder.FullName, "codeflow.exe");
            File.Move(Path.Combine(folder.FullName, Path.GetFileName(source)), executable);
            using var fixture = StartExecutable(executable, "call:" + title, reportKeys: true);
            try
            {
                await CheckWindowAsync(fixture);
            }
            finally
            {
                await StopAsync(fixture);
            }
        }
        finally
        {
            staging.Delete(recursive: true);
        }

        async Task CheckWindowAsync(System.Diagnostics.Process fixture)
        {
            var ready = await fixture.StandardOutput.ReadLineAsync(token);
            Assert.NotNull(ready);
            var identity = ready.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, identity.Length);
            var handle = (nint)long.Parse(identity[0], CultureInfo.InvariantCulture);
            Assert.NotEqual(nint.Zero, handle);
            Assert.False(fixture.HasExited);

            var keyboard = new KeyboardDesktop();
            Assert.Equal(DesktopApp.CodeFlow, keyboard.ClassifyWindow(handle));
            var desktop = new WindowRuleDesktop(keyboard);
            var window = Assert.IsType<KomorebiWindow>(desktop.ReadWindow(handle));
            Assert.Equal(new KomorebiWindow(handle, "codeflow.exe", title), window);

            var sweep = new WindowsSweepSurface();
            var entry = Assert.Single(sweep.Enumerate(), item => item.Identity.Handle == handle);
            Assert.Equal((uint)fixture.Id, entry.Identity.ProcessId);
            Assert.Equal(title, entry.Title);
            Assert.True(entry.Visible);
            Assert.True(entry.Width > 0 && entry.Height > 0);
            Assert.NotNull(desktop.WindowMonitorBounds(handle));

            desktop.PostClose(handle);
            await fixture.WaitForExitAsync(token);
            Assert.Equal(0, fixture.ExitCode);
        }
    }
}
