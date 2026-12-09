using Akka.Actor;
using Akka.Event;

using Desknav.ControlPlane;

namespace Desknav.App;

// Rex is optional; keep its worker outside the critical actor restart policy.
internal sealed class RexNavigationSupervisor : ReceiveActor
{
    public RexNavigationSupervisor(Props workerProps)
    {
        var worker = Context.ActorOf(workerProps, "worker");
        Context.Watch(worker);
        var available = true;
        var log = Context.GetLogger();

        Receive<Terminated>(_ =>
        {
            available = false;
            log.Warning("Rex navigation worker stopped. Rex shortcuts are disabled until Desknav restarts.");
        });
        Receive<KeyboardCommand.RexAction>(action =>
        {
            if (available)
                worker.Forward(action);
        });
    }

    protected override SupervisorStrategy SupervisorStrategy() =>
        new OneForOneStrategy(3, TimeSpan.FromMinutes(1), _ => Directive.Restart);
}
