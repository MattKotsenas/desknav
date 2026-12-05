using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed partial class SerenaDashboardRule(WindowRuleDesktop desktop, ILogger logger)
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
            CloseFailed(ex, shown.Handle);
        }
    }

    private static bool IsDashboard(KomorebiWindow window) =>
        string.Equals(window.Executable, "python.exe", StringComparison.OrdinalIgnoreCase) &&
        window.Title == "Serena Dashboard";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to close Serena Dashboard window {Window}")]
    private partial void CloseFailed(Exception error, nint window);
}
