using System.Collections.Immutable;

namespace Desknav.ControlPlane;

/// <summary>
/// Determines each navigation transition before boundary work is dispatched.
/// </summary>
internal static class NavigationWorkflow
{
    public static NavigationDecision Decide(
        NavigationWorkflowState state,
        KeyboardLayerObserved observed)
    {
        var report = new NavigationEffect.ReportKeyboardLayer(observed);
        return observed.Layer.Value switch
        {
            "base" => EndCommandSession(state, report),
            "command" => Decision(
                state with
                {
                    CommandProgress = CommandProgress.Command,
                },
                report),
            _ => Decision(state, report),
        };
    }

    public static NavigationDecision Decide(
        NavigationWorkflowState state,
        KeyboardLayerUnavailable unavailable) =>
        EndCommandSession(
            state,
            new NavigationEffect.ReportKeyboardLayerUnavailable(unavailable));

    public static NavigationDecision Decide(
        NavigationWorkflowState state,
        GestureObserved observed,
        Func<TargetDiscoveryRequestId> nextRequestId)
    {
        var reportInput =
            new NavigationEffect.ReportCommandInput(observed.Token);

        if (observed.Token.Key == "esc")
        {
            return EndCommandSession(state, reportInput);
        }

        if (observed.Token is { Context: "command", Key: "spc" })
        {
            return Decision(
                state with
                {
                    CommandProgress = CommandProgress.PointerPrefix,
                },
                reportInput);
        }

        if (observed.Token is not { Context: "pointer", Key: "f" }
            || state.CommandProgress != CommandProgress.PointerPrefix)
        {
            return Decision(state, reportInput);
        }

        return StartTargetDiscovery(
            state,
            nextRequestId(),
            reportInput);
    }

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
                    active,
                    new TargetSnapshot(
                        completed.RequestId,
                        succeeded.Targets)),
            TargetDiscoveryResult.Failed =>
                FailTargetDiscovery(state, active),
            _ => throw new ArgumentOutOfRangeException(
                nameof(completed),
                completed,
                "Unknown target discovery result."),
        };
    }

    private static NavigationDecision CompleteTargetDiscovery(
        NavigationWorkflowState state,
        TargetDiscoveryLifecycle.Active active,
        TargetSnapshot snapshot)
    {
        var idle = new TargetDiscoveryLifecycle.Idle(active.Generation);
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

    private static NavigationDecision FailTargetDiscovery(
        NavigationWorkflowState state,
        TargetDiscoveryLifecycle.Active active)
    {
        return Decision(
            state with
            {
                TargetDiscovery =
                    new TargetDiscoveryLifecycle.Idle(active.Generation),
            });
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
        NavigationWorkflowState state, TargetDiscoveryRequestId requestId) =>
        StartTargetDiscovery(state, requestId, null);

    internal static NavigationDecision CloseKeyboardHints(
        NavigationWorkflowState state, TargetDiscoveryRequestId requestId)
    {
        var pending = state.TargetDiscovery is TargetDiscoveryLifecycle.Active active
            && active.RequestId == requestId;
        var visible = state.Presentation.Presentation is TargetPresentation.Visible visiblePresentation
            && visiblePresentation.Map.RequestId == requestId;

        return pending || visible ? EndCommandSession(state, null) : Decision(state);
    }

    private static NavigationDecision StartTargetDiscovery(
        NavigationWorkflowState state,
        TargetDiscoveryRequestId nextRequestId,
        NavigationEffect.ReportCommandInput? reportInput)
    {
        var previousRequestId = state.TargetDiscovery
            is TargetDiscoveryLifecycle.Active active
                ? active.RequestId
                : (TargetDiscoveryRequestId?)null;
        var invalidated = InvalidatePresentation(state.Presentation);
        var highWatermark = GenerationHighWatermark(
            state.TargetDiscovery,
            invalidated.Presentation);
        var nextGeneration = highWatermark is { } previousGeneration
            ? WorkflowGeneration.From(previousGeneration.Value + 1)
            : WorkflowGeneration.From(1);
        var nextState = state with
        {
            CommandProgress = CommandProgress.Command,
            TargetDiscovery = new TargetDiscoveryLifecycle.Active(
                nextGeneration,
                nextRequestId),
            Presentation = invalidated.Presentation,
        };

        var effects = ImmutableArray.CreateBuilder<NavigationEffect>();
        if (reportInput is not null)
            effects.Add(reportInput);

        effects.AddRange(invalidated.Effects);
        if (previousRequestId is { } previous)
            effects.Add(new NavigationEffect.CancelDiscovery(previous));

        effects.Add(new NavigationEffect.RequestTargetDiscovery(nextRequestId));
        return new NavigationDecision(nextState, effects.ToImmutable());
    }

    private static NavigationDecision EndCommandSession(
        NavigationWorkflowState state,
        NavigationEffect? report)
    {
        var effects = ImmutableArray.CreateBuilder<NavigationEffect>();
        if (report is not null)
            effects.Add(report);
        if (state.CommandProgress == CommandProgress.Inactive)
            return new NavigationDecision(state, effects.ToImmutable());

        var invalidated = InvalidatePresentation(state.Presentation);
        var ended = state with
        {
            CommandProgress = CommandProgress.Inactive,
            TargetDiscovery = new TargetDiscoveryLifecycle.Idle(
                GenerationHighWatermark(
                    state.TargetDiscovery,
                    invalidated.Presentation)),
            Presentation = invalidated.Presentation,
        };

        effects.AddRange(invalidated.Effects);
        if (state.TargetDiscovery is TargetDiscoveryLifecycle.Active active)
            effects.Add(new NavigationEffect.CancelDiscovery(active.RequestId));

        effects.Add(new NavigationEffect.ReportCommandSessionEnded());
        return new NavigationDecision(ended, effects.ToImmutable());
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

    private static WorkflowGeneration? GenerationHighWatermark(
        TargetDiscoveryLifecycle discovery,
        PresentationLifecycle presentation)
    {
        var discoveryValue = discovery switch
        {
            TargetDiscoveryLifecycle.Active active =>
                active.Generation.Value,
            TargetDiscoveryLifecycle.Idle
            { LastGeneration: { } generation } =>
                generation.Value,
            TargetDiscoveryLifecycle.Idle => 0,
            _ => throw new InvalidOperationException(
                "Unknown target discovery lifecycle."),
        };
        var lastValue = Math.Max(
            discoveryValue,
            presentation.Revision.Value);
        return lastValue == 0
            ? null
            : WorkflowGeneration.From(lastValue);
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
            .OrderBy(static target => target.Bounds)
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