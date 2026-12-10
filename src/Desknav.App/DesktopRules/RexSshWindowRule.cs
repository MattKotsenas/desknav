using Microsoft.Extensions.Logging;
using static Desknav.App.DesktopRules.KomorebiNotificationJson;

namespace Desknav.App.DesktopRules;

internal sealed partial class RexSshWindowRule(WindowRuleDesktop desktop, ILogger logger)
{
    internal void Observe(EventMessage message)
    {
        if (message is not (Show or TitleUpdate) || message is not WindowEvent { Window: var window } || !IsTransport(window))
            return;

        try
        {
            // The window can change between the event and the hide request.
            if (desktop.ReadWindow(window.Handle) is { } current && IsTransport(current) && desktop.RequestHide(window.Handle))
                LogHideRequested(logger, window.Handle);
        }
        catch (Exception ex)
        {
            LogHideFailed(logger, window.Handle, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Requested hide for Rex SSH window {Window}")]
    private static partial void LogHideRequested(ILogger logger, nint window);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to hide Rex SSH window {Window}")]
    private static partial void LogHideFailed(ILogger logger, nint window, Exception error);

    private static bool IsTransport(KomorebiWindow window) =>
        string.Equals(window.Executable, "WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase) &&
        window.Title == "Rex SSH transport";
}
