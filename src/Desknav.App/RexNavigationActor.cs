using System.ComponentModel;
using System.IO;
using System.Text.Json;

using Akka.Actor;
using Akka.Event;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

namespace Desknav.App;

internal sealed class RexNavigationActor : ReceiveActor
{
    public RexNavigationActor(IWindowSweepSurface desktop, CancellationToken stopping)
    {
        var dispatch = new RexDispatch(desktop);
        var log = Context.GetLogger();
        ReceiveAsync<KeyboardCommand.RexAction>(async command =>
        {
            if (stopping.IsCancellationRequested)
                return;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                if (!await dispatch.TryRunAsync(command, deadline.Token))
                    log.Info("Skipped Rex action {0}: no unambiguous foreground target.", command.Action);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                if (!stopping.IsCancellationRequested)
                    log.Warning("Rex action {0} timed out; it may still execute.", command.Action);
            }
            catch (Exception error) when (error is Win32Exception or IOException or RexDispatch.RexCommandException or JsonException)
            {
                log.Error(error, "Rex action {0} failed.", command.Action);
            }
        });
    }
}
