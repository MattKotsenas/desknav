using System.Collections.Immutable;

namespace Desknav.ControlPlane;

/// <summary>
/// Determines each navigation transition before boundary work is dispatched.
/// </summary>
internal static class NavigationWorkflow
{
    public static NavigationDecision Decide(
        NavigationWorkflowState state,
        TargetDiscoveryCompleted completed)
    {
        if (state.TargetDiscovery is not TargetDiscoveryLifecycle.Active active
            || active.RequestId != completed.RequestId)
        {
            return Decision(state);
        }

        return completed.Result switch
        {
            TargetDiscoveryResult.Succeeded succeeded =>
                CompleteTargetDiscovery(
                    state,
                    new TargetSnapshot(
                        completed.RequestId,
                        succeeded.Targets)),
            TargetDiscoveryResult.Failed =>
                Decision(state with { TargetDiscovery = new TargetDiscoveryLifecycle.Idle() }),
            _ => throw new ArgumentOutOfRangeException(
                nameof(completed),
                completed,
                "Unknown target discovery result."),
        };
    }

    private static NavigationDecision CompleteTargetDiscovery(
        NavigationWorkflowState state,
        TargetSnapshot snapshot)
    {
        var idle = new TargetDiscoveryLifecycle.Idle();
        if (snapshot.Targets.IsEmpty)
        {
            return Decision(
                state with
                {
                    TargetDiscovery = idle,
                });
        }

        var nextRevision = state.Presentation.Revision.Increment();
        var presentation = new TargetPresentation.Visible(
            TargetLabelAllocator.Create(snapshot));
        return Decision(
            state with
            {
                TargetDiscovery = idle,
                Presentation = new PresentationLifecycle.Applying(
                    nextRevision,
                    presentation),
            },
            new NavigationEffect.ApplyTargetPresentation(
                nextRevision,
                presentation));
    }

    public static NavigationDecision Decide(
        NavigationWorkflowState state,
        TargetPresentationApplied applied)
    {
        if (state.Presentation is not PresentationLifecycle.Applying applying
            || applying.Revision != applied.Revision)
        {
            return Decision(state);
        }

        return Decision(
            state with
            {
                Presentation = new PresentationLifecycle.Stable(
                    applying.Revision,
                    applying.Presentation),
            });
    }

    internal static NavigationDecision OpenKeyboardHints(
        NavigationWorkflowState state, TargetDiscoveryRequestId requestId)
    {
        var invalidated = InvalidatePresentation(state.Presentation);
        var effects = invalidated.Effects.ToBuilder();
        if (state.TargetDiscovery is TargetDiscoveryLifecycle.Active active)
            effects.Add(new NavigationEffect.CancelDiscovery(active.RequestId));

        effects.Add(new NavigationEffect.RequestTargetDiscovery(requestId));
        return new NavigationDecision(
            new NavigationWorkflowState(new TargetDiscoveryLifecycle.Active(requestId), invalidated.Presentation),
            effects.ToImmutable());
    }

    internal static NavigationDecision CloseKeyboardHints(
        NavigationWorkflowState state, TargetDiscoveryRequestId requestId)
    {
        var pending = state.TargetDiscovery is TargetDiscoveryLifecycle.Active active
            && active.RequestId == requestId;
        var visible = state.Presentation.Presentation is TargetPresentation.Visible presentation
            && presentation.Map.RequestId == requestId;
        if (!pending && !visible)
            return Decision(state);

        var invalidated = InvalidatePresentation(state.Presentation);
        var effects = invalidated.Effects;
        if (pending)
            effects = effects.Add(new NavigationEffect.CancelDiscovery(requestId));

        return new NavigationDecision(
            new NavigationWorkflowState(new TargetDiscoveryLifecycle.Idle(), invalidated.Presentation),
            effects);
    }

    private static PresentationInvalidation InvalidatePresentation(
        PresentationLifecycle presentation)
    {
        if (presentation.Presentation is TargetPresentation.Hidden)
        {
            return new PresentationInvalidation(presentation, []);
        }

        if (presentation.Presentation is not TargetPresentation.Visible)
        {
            throw new InvalidOperationException(
                "Unknown target presentation.");
        }

        var revision = presentation.Revision.Increment();
        var hidden = new TargetPresentation.Hidden();
        return new PresentationInvalidation(
            new PresentationLifecycle.Applying(revision, hidden),
            [new NavigationEffect.ApplyTargetPresentation(revision, hidden)]);
    }

    private static NavigationDecision Decision(
        NavigationWorkflowState state,
        params NavigationEffect[] effects) =>
        new(state, [.. effects]);

    private sealed record PresentationInvalidation(
        PresentationLifecycle Presentation,
        ImmutableArray<NavigationEffect> Effects);
}

/// <summary>
/// Applies the current deterministic label policy without coupling that policy
/// to the presentation contract or renderer.
/// </summary>
internal static class TargetLabelAllocator
{
    public static TargetMap Create(TargetSnapshot snapshot)
    {
        var orderedTargets = snapshot.Targets
            .OrderBy(static target => target.Bounds, PhysicalRect.LayoutOrder)
            .ThenBy(static target => target.Id.Value)
            .ToArray();
        var length = RequiredLabelLength(orderedTargets.Length);
        var labeledTargets = ImmutableArray.CreateBuilder<LabeledTarget>(
            orderedTargets.Length);
        for (var index = 0; index < orderedTargets.Length; index++)
        {
            labeledTargets.Add(
                new LabeledTarget(
                    TargetLabel.From(LabelFor(index, length)),
                    orderedTargets[index]));
        }

        return new TargetMap(snapshot.RequestId, labeledTargets.MoveToImmutable());
    }

    private static int RequiredLabelLength(int targetCount)
    {
        var length = 1;
        long capacity = TargetLabel.Alphabet.Length;
        while (capacity < targetCount)
        {
            length++;
            capacity *= TargetLabel.Alphabet.Length;
        }

        return length;
    }

    private static string LabelFor(int index, int length)
    {
        return string.Create(
            length,
            index,
            static (characters, value) =>
            {
                for (var position = characters.Length - 1;
                     position >= 0;
                     position--)
                {
                    characters[position] =
                        TargetLabel.Alphabet[
                            value % TargetLabel.Alphabet.Length];
                    value /= TargetLabel.Alphabet.Length;
                }
            });
    }
}