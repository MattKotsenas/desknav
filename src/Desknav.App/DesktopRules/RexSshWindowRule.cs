using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed class RexSshWindowRule(WindowRuleDesktop desktop, ILogger logger)
{
    internal void Observe(KomorebiEvent notification)
    {
        if (notification is not { Kind: "Show" or "TitleUpdate", Window: { } window } || !IsTransport(window))
            return;

        try
        {
            // The window can change between the event and the hide request.
            if (desktop.ReadWindow(window.Handle) is { } current && IsTransport(current) && desktop.RequestHide(window.Handle))
                logger.LogInformation("Requested hide for Rex SSH window {Window}", window.Handle);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to hide Rex SSH window {Window}", window.Handle);
        }
    }

    private static bool IsTransport(KomorebiWindow window) =>
        string.Equals(window.Executable, "WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase) &&
        window.Title == "Rex SSH transport";
}
