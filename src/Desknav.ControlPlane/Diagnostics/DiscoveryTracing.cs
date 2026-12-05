using System.Diagnostics;

namespace Desknav.ControlPlane.Diagnostics;

internal static class DiscoveryTracing
{
    internal static Action<string>? BindTimeoutReporter()
    {
        var parent = DesknavTrace.Parent;
        if (parent == default)
            return null;

        return phase =>
        {
            using var span = DesknavTrace.Start("desknav.hints.discovery.timeout", parent);
            span?.SetTag("desknav.phase", phase);
            span?.SetTag("desknav.outcome", "timed_out");
            span?.SetStatus(ActivityStatusCode.Error);
        };
    }
}
