using System.ComponentModel;
using System.IO;
using System.Text.Json;

using Akka.Actor;
using Akka.Event;

using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;

namespace Desknav.App;

internal sealed class RexNavigationActor : TraceableActor
{
    private readonly RexDispatch _dispatch;

    public RexNavigationActor(RexDispatch dispatch, CancellationToken stopping)
    {
        _dispatch = dispatch;
        var log = Context.GetLogger();
        ReceiveAsync<KeyboardCommand.RexAction>(async command =>
        {
            if (stopping.IsCancellationRequested)
                return;

            using var operation = DesknavTrace.Start("desknav.rex.command");
            operation?.SetTag("desknav.action", command.Action);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                if (!await _dispatch.TryRunAsync(command, deadline.Token))
                {
                    operation?.SetTag("desknav.outcome", "no_target");
                    log.Info("Skipped Rex action {0}: no unambiguous foreground target.", command.Action);
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                operation?.SetTag("desknav.outcome", stopping.IsCancellationRequested ? "canceled" : "timed_out");
                if (!stopping.IsCancellationRequested)
                    log.Warning("Rex action {0} timed out; it may still execute.", command.Action);
            }
            catch (Exception error) when (error is Win32Exception or IOException or RexDispatch.RexCommandException or JsonException)
            {
                DesknavTrace.Fail(operation, error);
                log.Error(error, "Rex action {0} failed.", command.Action);
            }
        });
    }

    protected override void PostStop()
    {
        _dispatch.Reset();
        base.PostStop();
    }
}
