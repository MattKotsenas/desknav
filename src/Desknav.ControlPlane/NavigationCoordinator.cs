using Akka.Actor;

using Desknav.ControlPlane.Diagnostics;

namespace Desknav.ControlPlane;

public sealed class NavigationCoordinator : TraceableActor
{
    internal static Action<string, string>? RoutingProbe { get; set; }

    private readonly IActorRef _targetDiscovery;
    private readonly IActorRef _overlayOwner;
    private readonly Action<TargetMap?> _publishKeyboardHints;
    private NavigationWorkflowState _state =
        NavigationWorkflowState.Initial;

    public NavigationCoordinator(
        Props targetDiscoveryProps,
        IActorRef overlayOwner,
        Action<TargetMap?> publishKeyboardHints)
    {
        _publishKeyboardHints = publishKeyboardHints;
        _targetDiscovery = Context.ActorOf(
            targetDiscoveryProps,
            "target-discovery");
        Context.Watch(_targetDiscovery);
        _overlayOwner = overlayOwner;

        Receive<TargetDiscoveryCompleted>(Handle);
        Receive<TargetPresentationApplied>(Handle);
        Receive<KeyboardCommand.OpenHints>(command =>
        {
            RoutingProbe?.Invoke(Context.System.Name, "coordinator received OpenHints");
            using var span = RoutingProbe is null ? null : DesknavTrace.Start("desknav.probe.hints.route");
            Apply(NavigationWorkflow.OpenKeyboardHints(_state, command.RequestId));
        });
        Receive<KeyboardCommand.CloseHints>(command =>
            Apply(NavigationWorkflow.CloseKeyboardHints(_state, command.RequestId)));

        Receive<RuntimeFailure>(
            failure => Context.Parent.Forward(failure));
        Receive<Terminated>(Handle);
    }

    protected override SupervisorStrategy SupervisorStrategy() =>
        new OneForOneStrategy(
            exception =>
            {
                Context.Parent.Tell(new RuntimeFailure(exception));
                return Directive.Stop;
            });

    private void Handle(Terminated terminated)
    {
        if (!terminated.ActorRef.Equals(_targetDiscovery))
        {
            return;
        }

        Context.Parent.Tell(
            new RuntimeFailure(
                new InvalidOperationException(
                    "The target discovery actor stopped unexpectedly.")));
        Context.Stop(Self);
    }

    private void Handle(TargetDiscoveryCompleted completed)
        => Apply(NavigationWorkflow.Decide(_state, completed));

    private void Handle(TargetPresentationApplied applied)
    {
        var confirmingKeyboardMap = _state.Presentation is PresentationLifecycle.Applying
            {
                Presentation: TargetPresentation.Visible,
            } applying
            && applying.Revision == applied.Revision;

        Apply(NavigationWorkflow.Decide(_state, applied));

        if (confirmingKeyboardMap
            && _state.Presentation is PresentationLifecycle.Stable
            {
                Presentation: TargetPresentation.Visible visible,
            })
        {
            _publishKeyboardHints(visible.Map);
        }
    }

    private void Apply(NavigationDecision decision)
    {
        _state = decision.State;
        foreach (var effect in decision.Effects)
        {
            switch (effect)
            {
                case NavigationEffect.CancelDiscovery cancel:
                    _targetDiscovery.Tell(
                        new CancelTargetDiscovery(cancel.RequestId));
                    break;
                case NavigationEffect.RequestTargetDiscovery request:
                    RoutingProbe?.Invoke(Context.System.Name, "coordinator tells DiscoverTargets");
                    _targetDiscovery.Tell(
                        new DiscoverTargets(request.RequestId));
                    RoutingProbe?.Invoke(Context.System.Name, "coordinator returned from Tell");
                    break;
                case NavigationEffect.ApplyTargetPresentation apply:
                    _publishKeyboardHints(null);
                    _overlayOwner.Tell(
                        new ApplyTargetPresentation(
                            apply.Revision,
                            apply.Presentation));
                    break;
                default:
                    throw new InvalidOperationException($"Unknown navigation effect: {effect}.");
            }
        }
    }
}
