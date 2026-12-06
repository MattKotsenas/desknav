using System.Globalization;

using Desknav.ControlPlane;

namespace Desknav.ControlPlane.Tests;

public sealed class NavigationWorkflowTests
{
    private static readonly TargetDiscoveryRequestId FirstRequestId =
        TargetDiscoveryRequestId.Parse("00000000-0000-0000-0000-000000000001", CultureInfo.InvariantCulture);

    private static readonly TargetDiscoveryRequestId SecondRequestId =
        TargetDiscoveryRequestId.Parse("00000000-0000-0000-0000-000000000002", CultureInfo.InvariantCulture);

    private static readonly DesktopTarget Target =
        new(
            TargetId.Parse("00000000-0000-0000-0000-000000000003", CultureInfo.InvariantCulture),
            new PhysicalRect(10, 20, 300, 400));

    [Fact]
    public void OpeningNewRoundCancelsAndReplacesActiveDiscovery()
    {
        var state = ActiveState(FirstRequestId);

        var decision = NavigationWorkflow.OpenKeyboardHints(state, SecondRequestId);

        Assert.Equal(ActiveState(SecondRequestId), decision.State);
        Assert.Collection(
            decision.Effects,
            effect => Assert.Equal(
                new NavigationEffect.CancelDiscovery(FirstRequestId),
                effect),
            effect => Assert.Equal(
                new NavigationEffect.RequestTargetDiscovery(SecondRequestId),
                effect));
    }

    [Fact]
    public void OnlyMatchingRoundCloseCancelsActiveDiscovery()
    {
        var state = ActiveState(SecondRequestId);

        var obsoleteClose = NavigationWorkflow.CloseKeyboardHints(state, FirstRequestId);

        Assert.Equal(state, obsoleteClose.State);
        Assert.Empty(obsoleteClose.Effects);

        var currentClose = NavigationWorkflow.CloseKeyboardHints(
            obsoleteClose.State,
            SecondRequestId);

        Assert.Equal(NavigationWorkflowState.Initial, currentClose.State);
        Assert.Equal(
            new NavigationEffect.CancelDiscovery(SecondRequestId),
            Assert.Single(currentClose.Effects));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleDiscoveryResultLeavesCurrentRoundUnchanged(bool failed)
    {
        var state = ActiveState(SecondRequestId);
        TargetDiscoveryResult result = failed
            ? new TargetDiscoveryResult.Failed()
            : new TargetDiscoveryResult.Succeeded([Target]);

        var decision = NavigationWorkflow.Decide(
            state,
            new TargetDiscoveryCompleted(FirstRequestId, result));

        Assert.Equal(state, decision.State);
        Assert.Empty(decision.Effects);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyOrFailedCurrentResultEndsDiscoveryWithoutPresenting(bool failed)
    {
        var state = ActiveState(FirstRequestId) with
        {
            Presentation = new PresentationLifecycle.Stable(
                PresentationRevision.From(4),
                new TargetPresentation.Hidden()),
        };
        TargetDiscoveryResult result = failed
            ? new TargetDiscoveryResult.Failed()
            : new TargetDiscoveryResult.Succeeded([]);

        var decision = NavigationWorkflow.Decide(
            state,
            new TargetDiscoveryCompleted(FirstRequestId, result));

        Assert.Equal(
            state with { TargetDiscovery = new TargetDiscoveryLifecycle.Idle() },
            decision.State);
        Assert.Empty(decision.Effects);
    }

    [Fact]
    public void CurrentResultRequestsPresentationAndDuplicateIsIgnored()
    {
        var state = ActiveState(FirstRequestId);
        var completed = DiscoverySucceeded(FirstRequestId);

        var accepted = NavigationWorkflow.Decide(state, completed);

        var apply = Assert.IsType<NavigationEffect.ApplyTargetPresentation>(
            Assert.Single(accepted.Effects));
        var visible = Assert.IsType<TargetPresentation.Visible>(apply.Presentation);
        Assert.Equal(FirstRequestId, visible.Map.RequestId);
        Assert.Equal(Target, Assert.Single(visible.Map.Targets).Target);
        Assert.IsType<TargetDiscoveryLifecycle.Idle>(accepted.State.TargetDiscovery);
        Assert.Equal(
            new PresentationLifecycle.Applying(apply.Revision, visible),
            accepted.State.Presentation);

        var duplicate = NavigationWorkflow.Decide(accepted.State, completed);

        Assert.Equal(accepted.State, duplicate.State);
        Assert.Empty(duplicate.Effects);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchingAcknowledgmentStabilizesPresentationOnce(bool visible)
    {
        var revision = PresentationRevision.From(3);
        TargetPresentation presentation = visible
            ? Visible(FirstRequestId)
            : new TargetPresentation.Hidden();
        var state = NavigationWorkflowState.Initial with
        {
            Presentation = new PresentationLifecycle.Applying(revision, presentation),
        };

        var stale = NavigationWorkflow.Decide(
            state,
            new TargetPresentationApplied(PresentationRevision.From(2)));

        Assert.Equal(state, stale.State);
        Assert.Empty(stale.Effects);

        var confirmed = NavigationWorkflow.Decide(
            stale.State,
            new TargetPresentationApplied(revision));

        Assert.Equal(
            state with { Presentation = new PresentationLifecycle.Stable(revision, presentation) },
            confirmed.State);
        Assert.Empty(confirmed.Effects);

        var duplicate = NavigationWorkflow.Decide(
            confirmed.State,
            new TargetPresentationApplied(revision));

        Assert.Equal(confirmed.State, duplicate.State);
        Assert.Empty(duplicate.Effects);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReplacingVisibleHintsUsesNewerHiddenAndVisibleRevisions(
        bool confirmed,
        bool closeBeforeOpening)
    {
        var revision = PresentationRevision.From(3);
        var visible = Visible(FirstRequestId);
        var state = NavigationWorkflowState.Initial with
        {
            Presentation = confirmed
                ? new PresentationLifecycle.Stable(revision, visible)
                : new PresentationLifecycle.Applying(revision, visible),
        };

        var invalidated = closeBeforeOpening
            ? NavigationWorkflow.CloseKeyboardHints(state, FirstRequestId)
            : NavigationWorkflow.OpenKeyboardHints(state, SecondRequestId);

        var hide = Assert.Single(
            invalidated.Effects.OfType<NavigationEffect.ApplyTargetPresentation>());
        Assert.IsType<TargetPresentation.Hidden>(hide.Presentation);
        Assert.True(hide.Revision.Value > revision.Value);
        Assert.Equal(
            new PresentationLifecycle.Applying(hide.Revision, hide.Presentation),
            invalidated.State.Presentation);

        var next = closeBeforeOpening
            ? NavigationWorkflow.OpenKeyboardHints(invalidated.State, SecondRequestId)
            : invalidated;
        var presented = NavigationWorkflow.Decide(next.State, DiscoverySucceeded(SecondRequestId));

        var show = Assert.IsType<NavigationEffect.ApplyTargetPresentation>(
            Assert.Single(presented.Effects));
        Assert.Equal(
            SecondRequestId,
            Assert.IsType<TargetPresentation.Visible>(show.Presentation).Map.RequestId);
        Assert.True(show.Revision.Value > hide.Revision.Value);
    }

    private static NavigationWorkflowState ActiveState(TargetDiscoveryRequestId requestId) =>
        NavigationWorkflowState.Initial with
        {
            TargetDiscovery = new TargetDiscoveryLifecycle.Active(requestId),
        };

    private static TargetDiscoveryCompleted DiscoverySucceeded(TargetDiscoveryRequestId requestId) =>
        new(requestId, new TargetDiscoveryResult.Succeeded([Target]));

    private static TargetPresentation.Visible Visible(TargetDiscoveryRequestId requestId) =>
        new(new TargetMap(requestId, [new LabeledTarget(TargetLabel.From("a"), Target)]));
}
