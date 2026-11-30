using Akka.Actor;

namespace Desknav.ControlPlane;

public sealed class NavigationCoordinator : ReceiveActor
{
    private readonly IActorRef _targetDiscovery;
    private readonly IActorRef _inputObserver;
    private readonly IActorRef _overlayOwner;
    private readonly Action<TargetMap?>? _publishKeyboardHints;
    private NavigationWorkflowState _state =
        NavigationWorkflowState.Initial;

    public NavigationCoordinator(
        Props targetDiscoveryProps,
        IActorRef inputObserver,
        IActorRef overlayOwner)
        : this(targetDiscoveryProps, inputObserver, overlayOwner, null)
    {
    }

    public NavigationCoordinator(
        Props targetDiscoveryProps,
        IActorRef inputObserver,
        IActorRef overlayOwner,
        Action<TargetMap?>? publishKeyboardHints)
    {
        _publishKeyboardHints = publishKeyboardHints;
        _targetDiscovery = Context.ActorOf(
            targetDiscoveryProps,
            "target-discovery");
        Context.Watch(_targetDiscovery);
        _inputObserver = inputObserver;
        _overlayOwner = overlayOwner;

        Receive<KeyboardLayerObserved>(Handle);
        Receive<KeyboardLayerUnavailable>(Handle);
        Receive<GestureObserved>(Handle);
        Receive<TargetDiscoveryCompleted>(Handle);
        Receive<TargetPresentationApplied>(Handle);
        if (publishKeyboardHints is not null)
        {
            Receive<KeyboardCommand.OpenHints>(command =>
                Apply(NavigationWorkflow.OpenKeyboardHints(_state, command.RequestId)));
            Receive<KeyboardCommand.CloseHints>(command =>
                Apply(NavigationWorkflow.CloseKeyboardHints(_state, command.RequestId)));
        }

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

    public static Props CreateProps(
        Props targetDiscoveryProps,
        IActorRef inputObserver,
        IActorRef overlayOwner)
    {
        ArgumentNullException.ThrowIfNull(targetDiscoveryProps);
        ArgumentNullException.ThrowIfNull(inputObserver);
        ArgumentNullException.ThrowIfNull(overlayOwner);
        return Akka.Actor.Props.Create(
            () => new NavigationCoordinator(
                targetDiscoveryProps,
                inputObserver,
                overlayOwner));
    }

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

    private void Handle(KeyboardLayerObserved observed)
        => Apply(NavigationWorkflow.Decide(_state, observed));

    private void Handle(KeyboardLayerUnavailable unavailable)
        => Apply(NavigationWorkflow.Decide(_state, unavailable));

    private void Handle(GestureObserved observed)
        => Apply(
            NavigationWorkflow.Decide(
                _state,
                observed,
                TargetDiscoveryRequestId.New));

    private void Handle(TargetDiscoveryCompleted completed)
        => Apply(NavigationWorkflow.Decide(_state, completed));

    private void Handle(TargetPresentationApplied applied)
    {
        var confirmingKeyboardMap = _publishKeyboardHints is not null
            && _state.Presentation is PresentationLifecycle.Applying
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
            _publishKeyboardHints!(visible.Map);
        }
    }

    private void Apply(NavigationDecision decision)
    {
        _state = decision.State;
        foreach (var effect in decision.Effects)
        {
            switch (effect)
            {
                case NavigationEffect.ReportKeyboardLayer report:
                    _inputObserver.Tell(report.Observation);
                    break;
                case NavigationEffect.ReportKeyboardLayerUnavailable report:
                    _inputObserver.Tell(report.Observation);
                    break;
                case NavigationEffect.ReportCommandInput report:
                    _inputObserver.Tell(
                        new CommandInputObserved(report.Token));
                    break;
                case NavigationEffect.ReportCommandSessionEnded:
                    _inputObserver.Tell(new CommandSessionEnded());
                    break;
                case NavigationEffect.CancelDiscovery cancel:
                    _targetDiscovery.Tell(
                        new CancelTargetDiscovery(cancel.RequestId));
                    break;
                case NavigationEffect.RequestTargetDiscovery request:
                    _targetDiscovery.Tell(
                        new DiscoverTargets(request.RequestId));
                    break;
                case NavigationEffect.ApplyTargetPresentation apply:
                    _publishKeyboardHints?.Invoke(null);
                    _overlayOwner.Tell(
                        new ApplyTargetPresentation(
                            apply.Revision,
                            apply.Presentation));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(effect),
                        effect,
                        "Unknown navigation effect.");
            }
        }
    }
}
