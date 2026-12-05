using Akka.Actor;
using Akka.Event;

using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;

namespace Desknav.App.DesktopRules;

internal sealed class WindowReacquisitionActor : TraceableActor
{
    private bool _running;

    public WindowReacquisitionActor(WindowReacquisition sweep, CancellationToken stopping)
    {
        var log = Context.GetLogger();
        Receive<KeyboardCommand.ReacquireWindows>(command =>
        {
            if (_running || stopping.IsCancellationRequested)
                return;

            // Native activation can block. Keep one sweep in flight without
            // stalling other keyboard effects or admitting a competing sweep.
            _running = true;
            _ = Task.Run(() => sweep.RunAsync(stopping), stopping).PipeTo(
                Self, success: () => new Finished(null), failure: error => new Finished(error));
        });

        Receive<Finished>(finished =>
        {
            _running = false;
            if (finished.Error is { } error && !stopping.IsCancellationRequested)
                log.Warning(error, "Window reacquisition could not finish.");
        });
    }

    private sealed record Finished(Exception? Error);
}
