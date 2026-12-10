using Desknav.App.DesktopRules;
using Microsoft.Extensions.Logging.Abstractions;
using static Desknav.App.DesktopRules.KomorebiNotificationJson;

namespace Desknav.App.Tests;

public sealed class SerenaDashboardRuleTests
{
    [Theory]
    [InlineData("Show", "PYTHON.EXE", "Serena Dashboard", "python.exe", "Serena Dashboard", true)]
    [InlineData("FocusChange", "python.exe", "Serena Dashboard", "python.exe", "Serena Dashboard", false)]
    [InlineData("Show", "msedge.exe", "Serena Dashboard", "python.exe", "Serena Dashboard", false)]
    [InlineData("Show", "python.exe", "serena dashboard", "python.exe", "Serena Dashboard", false)]
    [InlineData("Show", "python.exe", "Serena Dashboard", "msedge.exe", "Serena Dashboard", false)]
    [InlineData("Show", "python.exe", "Serena Dashboard", "python.exe", "Another window", false)]
    [InlineData("Show", "python.exe", "Serena Dashboard", null, null, false)]
    public void ClosesOnlyAnExactDashboardShownAndStillLive(
        string kind, string exe, string title, string? liveExe, string? liveTitle, bool closes)
    {
        var desktop = new TeamsWindowPlacementTests.TestDesktop();
        var rule = new SerenaDashboardRule(desktop, NullLogger.Instance);
        var shown = new KomorebiWindow(27, exe, title);
        if (liveExe is not null)
            desktop.LiveWindows.Add(shown.Handle, new KomorebiWindow(shown.Handle, liveExe, liveTitle!));

        rule.Observe(kind switch
        {
            "Show" => new Show(shown),
            "FocusChange" => new FocusChange(shown),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        });

        Assert.Equal(closes ? [shown.Handle] : Array.Empty<nint>(), desktop.Closed);
    }
}
