using System.Collections.Immutable;

namespace Desknav.ControlPlane;

/// <summary>
/// Lets one decision compute a complete replacement for workflow state.
/// </summary>
internal sealed record NavigationWorkflowState(
    TargetDiscoveryLifecycle TargetDiscovery,
    PresentationLifecycle Presentation)
{
    public static NavigationWorkflowState Initial { get; } =
        new(
            new TargetDiscoveryLifecycle.Idle(),
            new PresentationLifecycle.Stable(
                PresentationRevision.Initial,
                new TargetPresentation.Hidden()));
}

/// <summary>
/// Lets each discovery phase carry only the identities valid in that phase.
/// </summary>
internal abstract record TargetDiscoveryLifecycle
{
    internal sealed record Idle : TargetDiscoveryLifecycle;

    internal sealed record Active(TargetDiscoveryRequestId RequestId) : TargetDiscoveryLifecycle;
}

/// <summary>
/// Tracks whether the overlay has applied the current desired presentation.
/// </summary>
internal abstract record PresentationLifecycle(
    PresentationRevision Revision,
    TargetPresentation Presentation)
{
    /// <summary>
    /// Holds the presentation the workflow treats as applied by the overlay.
    /// </summary>
    internal sealed record Stable(
        PresentationRevision Revision,
        TargetPresentation Presentation)
        : PresentationLifecycle(Revision, Presentation);

    /// <summary>
    /// Holds the presentation awaiting confirmation from the overlay.
    /// </summary>
    internal sealed record Applying(
        PresentationRevision Revision,
        TargetPresentation Presentation)
        : PresentationLifecycle(Revision, Presentation);
}

/// <summary>
/// Delays effect dispatch until the full state transition has been computed.
/// </summary>
internal sealed record NavigationDecision(
    NavigationWorkflowState State,
    ImmutableArray<NavigationEffect> Effects);

/// <summary>
/// Provides a typed vocabulary for work emitted by transition policy.
/// </summary>
internal abstract record NavigationEffect
{
    /// <summary>
    /// Retires a discovery request the workflow no longer owns.
    /// </summary>
    internal sealed record CancelDiscovery(
        TargetDiscoveryRequestId RequestId)
        : NavigationEffect;

    /// <summary>
    /// Provides the request ID that discovery must echo in its snapshot.
    /// </summary>
    internal sealed record RequestTargetDiscovery(
        TargetDiscoveryRequestId RequestId)
        : NavigationEffect;

    /// <summary>
    /// Carries the newer desired state that the overlay must apply.
    /// </summary>
    internal sealed record ApplyTargetPresentation(
        PresentationRevision Revision,
        TargetPresentation Presentation)
        : NavigationEffect;
}
