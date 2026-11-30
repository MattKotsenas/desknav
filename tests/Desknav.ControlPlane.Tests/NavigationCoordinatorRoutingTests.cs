using Akka.Actor;
using Akka.Event;

using Desknav.ControlPlane;

namespace Desknav.ControlPlane.Tests;

public sealed class NavigationCoordinatorRoutingTests
{
    [Fact]
    public async Task KeyboardMapIsPublishedOnlyAfterTheMatchingOverlayAcknowledgment()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var system = ActorSystem.Create($"keyboard-presentation-{Guid.NewGuid():N}");
        var discovery = RecordingActor.CreateChannel(2);
        var presentations = RecordingActor.CreateChannel(2);
        var publication = new KeyboardHintPublication();
        var discoveryProps = RecordingActor.CreateProps(discovery.Writer);
        var overlay = system.ActorOf(RecordingActor.CreateProps(presentations.Writer));
        var coordinator = system.ActorOf(Props.Create(() =>
            new NavigationCoordinator(discoveryProps, ActorRefs.Nobody, overlay, publication.Publish)));

        try
        {
            var request = TargetDiscoveryRequestId.New();
            coordinator.Tell(new KeyboardCommand.OpenHints(request));
            Assert.Equal(new DiscoverTargets(request), await discovery.Reader.ReadAsync(timeout.Token));

            coordinator.Tell(new TargetDiscoveryCompleted(request, new TargetDiscoveryResult.Succeeded([Target()])));
            var visible = Assert.IsType<ApplyTargetPresentation>(await presentations.Reader.ReadAsync(timeout.Token));
            Assert.Null(publication.Read());

            coordinator.Tell(new TargetPresentationApplied(visible.Revision.Increment()));
            await ActorTestHelpers.FlushAsync(coordinator, timeout.Token);
            Assert.Null(publication.Read());

            coordinator.Tell(new TargetPresentationApplied(visible.Revision));
            await ActorTestHelpers.FlushAsync(coordinator, timeout.Token);
            Assert.Same(Assert.IsType<TargetPresentation.Visible>(visible.Presentation).Map, publication.Read());

            coordinator.Tell(new KeyboardCommand.CloseHints(request));
            var hidden = Assert.IsType<ApplyTargetPresentation>(await presentations.Reader.ReadAsync(timeout.Token));
            Assert.IsType<TargetPresentation.Hidden>(hidden.Presentation);
            Assert.Null(publication.Read());
        }
        finally
        {
            await system.Terminate();
        }
    }


    [Fact]
    public async Task RoutesPresentationRevisionsAndDiscoveryFailure()
    {
        using var timeout =
            new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var targetDiscovery = RecordingActor.CreateChannel(2);
        var presentations = RecordingActor.CreateChannel(4);
        var unhandledMessages = RecordingActor.CreateChannel(1);
        var system = ActorSystem.Create(
            $"navigation-routing-{Guid.NewGuid():N}");

        try
        {
            var overlayOwner = system.ActorOf(
                Props.Create(
                    () => new RecordingActor(presentations.Writer)));
            var unhandledObserver = system.ActorOf(
                RecordingActor.CreateProps(unhandledMessages.Writer));
            system.EventStream.Subscribe(
                unhandledObserver,
                typeof(UnhandledMessage));
            var coordinator = system.ActorOf(
                NavigationCoordinator.CreateProps(
                    RecordingActor.CreateProps(
                        targetDiscovery.Writer),
                    ActorRefs.Nobody,
                    overlayOwner));
            var connectionId = KanataConnectionId.New();

            coordinator.Tell(
                new GestureObserved(
                    connectionId,
                    KanataFrameSequence.From(1),
                    new GestureToken("command", "spc")));
            coordinator.Tell(
                new GestureObserved(
                    connectionId,
                    KanataFrameSequence.From(2),
                    new GestureToken("pointer", "f")));

            var discovery = Assert.IsType<DiscoverTargets>(
                await targetDiscovery.Reader.ReadAsync(timeout.Token));
            coordinator.Tell(
                new TargetDiscoveryCompleted(
                    discovery.RequestId,
                    new TargetDiscoveryResult.Succeeded(
                        [Target()])));

            var presentation = Assert.IsType<ApplyTargetPresentation>(
                await presentations.Reader.ReadAsync(timeout.Token));
            var visible = Assert.IsType<TargetPresentation.Visible>(
                presentation.Presentation);
            Assert.Equal(
                discovery.RequestId,
                visible.Map.RequestId);
            Assert.Equal(
                PresentationRevision.From(1),
                presentation.Revision);

            coordinator.Tell(
                new TargetPresentationApplied(presentation.Revision));
            await ActorTestHelpers.FlushAsync(coordinator, timeout.Token);
            await ActorTestHelpers.FlushAsync(
                unhandledObserver,
                timeout.Token);
            Assert.False(unhandledMessages.Reader.TryRead(out _));

            coordinator.Tell(
                new GestureObserved(
                    connectionId,
                    KanataFrameSequence.From(3),
                    new GestureToken("command", "spc")));
            coordinator.Tell(
                new GestureObserved(
                    connectionId,
                    KanataFrameSequence.From(4),
                    new GestureToken("pointer", "f")));
            var nextDiscovery = Assert.IsType<DiscoverTargets>(
                await targetDiscovery.Reader.ReadAsync(timeout.Token));
            Assert.NotEqual(discovery.RequestId, nextDiscovery.RequestId);
            var cleanup = Assert.IsType<ApplyTargetPresentation>(
                await presentations.Reader.ReadAsync(timeout.Token));
            Assert.IsType<TargetPresentation.Hidden>(
                cleanup.Presentation);
            Assert.Equal(
                PresentationRevision.From(2),
                cleanup.Revision);

            coordinator.Tell(
                new TargetDiscoveryCompleted(
                    nextDiscovery.RequestId,
                    new TargetDiscoveryResult.Succeeded(
                        [Target()])));
            var nextPresentation = Assert.IsType<ApplyTargetPresentation>(
                await presentations.Reader.ReadAsync(timeout.Token));
            var nextVisible = Assert.IsType<TargetPresentation.Visible>(
                nextPresentation.Presentation);
            Assert.Equal(
                nextDiscovery.RequestId,
                nextVisible.Map.RequestId);
            Assert.Equal(
                PresentationRevision.From(3),
                nextPresentation.Revision);
            coordinator.Tell(
                new TargetPresentationApplied(cleanup.Revision));
            coordinator.Tell(
                new TargetPresentationApplied(nextPresentation.Revision));
            await ActorTestHelpers.FlushAsync(coordinator, timeout.Token);
            await ActorTestHelpers.FlushAsync(
                unhandledObserver,
                timeout.Token);
            Assert.False(unhandledMessages.Reader.TryRead(out _));

            coordinator.Tell(
                new GestureObserved(
                    connectionId,
                    KanataFrameSequence.From(5),
                    new GestureToken("command", "spc")));
            coordinator.Tell(
                new GestureObserved(
                    connectionId,
                    KanataFrameSequence.From(6),
                    new GestureToken("pointer", "f")));
            var failedDiscovery = Assert.IsType<DiscoverTargets>(
                await targetDiscovery.Reader.ReadAsync(timeout.Token));
            var nextCleanup = Assert.IsType<ApplyTargetPresentation>(
                await presentations.Reader.ReadAsync(timeout.Token));
            Assert.IsType<TargetPresentation.Hidden>(
                nextCleanup.Presentation);
            Assert.Equal(
                PresentationRevision.From(4),
                nextCleanup.Revision);
            coordinator.Tell(
                new TargetDiscoveryCompleted(
                    failedDiscovery.RequestId,
                    new TargetDiscoveryResult.Failed()));

            coordinator.Tell(
                new GestureObserved(
                    connectionId,
                    KanataFrameSequence.From(7),
                    new GestureToken("command", "spc")));
            coordinator.Tell(
                new GestureObserved(
                    connectionId,
                    KanataFrameSequence.From(8),
                    new GestureToken("pointer", "f")));
            Assert.IsType<DiscoverTargets>(
                await targetDiscovery.Reader.ReadAsync(timeout.Token));
            await ActorTestHelpers.FlushAsync(coordinator, timeout.Token);
            await ActorTestHelpers.FlushAsync(overlayOwner, timeout.Token);
            Assert.False(presentations.Reader.TryRead(out _));

            await ActorTestHelpers.PoisonTargetDiscoveryAsync(
                system,
                coordinator,
                timeout.Token);
            overlayOwner.Tell(PoisonPill.Instance);
            unhandledObserver.Tell(PoisonPill.Instance);
            await targetDiscovery.Reader.Completion.WaitAsync(timeout.Token);
            await presentations.Reader.Completion.WaitAsync(timeout.Token);
            await unhandledMessages.Reader.Completion.WaitAsync(timeout.Token);
        }
        finally
        {
            await system.Terminate();
        }
    }

    private static DesktopTarget Target() =>
        new(
            TargetId.New(),
            new PhysicalRect(100, 200, 800, 600));
}