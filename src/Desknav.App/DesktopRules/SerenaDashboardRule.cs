using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed class SerenaDashboardRule(WindowRuleDesktop desktop, ILogger logger)
{
    internal void Observe(KomorebiEvent notification)
    {
        if (notification is not { Kind: "Show", Window: { } shown } || !IsDashboard(shown))
            return;

        try
        {
            if (desktop.ReadWindow(shown.Handle) is { } current && IsDashboard(current))
                desktop.PostClose(shown.Handle);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to close Serena Dashboard window {Window}", shown.Handle);
        }
    }

    private static bool IsDashboard(KomorebiWindow window) =>
        string.Equals(window.Executable, "python.exe", StringComparison.OrdinalIgnoreCase) &&
        window.Title == "Serena Dashboard";
}
