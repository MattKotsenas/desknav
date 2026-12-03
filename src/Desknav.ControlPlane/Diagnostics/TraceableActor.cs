using Akka.Actor;

namespace Desknav.ControlPlane.Diagnostics;

public abstract class TraceableActor : ReceiveActor
{
    protected override bool AroundReceive(Receive receive, object message)
    {
        if (!DesknavTrace.Enabled)
            return base.AroundReceive(receive, message);

        var previous = DesknavTrace.SetDelivery(TraceMessageQueue.Take(Self, message));
        try
        {
            return base.AroundReceive(receive, message);
        }
        catch (Exception error)
        {
            using var failure = DesknavTrace.Start("desknav.actor.failure");
            failure?.SetTag("desknav.actor", Self.Path.Name);
            DesknavTrace.Fail(failure, error);
            throw;
        }
        finally
        {
            DesknavTrace.SetDelivery(previous);
        }
    }
}
