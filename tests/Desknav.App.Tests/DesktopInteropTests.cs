using System.Globalization;

using Desknav.App.DesktopRules;

namespace Desknav.App.Tests;

public sealed partial class DesktopOverlayTests
{
    [DesktopFact]
    public async Task NativeWindowRulesReadUnicodeTitleAndCloseTheFixture()
    {
        Assert.True(Environment.UserInteractive, "Run desktop smoke in a logged-in Windows session.");
        const string title = "Desknav fixture — Écran 日本語";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var fixture = Start("Desknav.UIAutomation.Fixture", "call:" + title, reportKeys: true);

        try
        {
            var ready = await fixture.StandardOutput.ReadLineAsync(token);
            Assert.NotNull(ready);
            var identity = ready.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, identity.Length);
            var handle = (nint)long.Parse(identity[0], CultureInfo.InvariantCulture);
            Assert.NotEqual(nint.Zero, handle);
            Assert.False(fixture.HasExited);

            var desktop = new WindowRuleDesktop(new KeyboardDesktop());
            var window = Assert.IsType<KomorebiWindow>(desktop.ReadWindow(handle));
            Assert.Equal(new KomorebiWindow(handle, "Desknav.UIAutomation.Fixture.exe", title), window);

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
        finally
        {
            await StopAsync(fixture);
        }
    }
}
