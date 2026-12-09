using System.Threading.Channels;

using Akka.Actor;

using Desknav.ControlPlane;

namespace Desknav.ControlPlane.Tests;

public sealed class NavigationCoordinatorRoutingTests
{
    [Fact]
    public async Task KeyboardMapIsPublishedOnlyOnceForTheMatchingOverlayAcknowledgment()
    {
        using var system = ActorSystem.Create($"keyboard-presentation-{Guid.NewGuid():N}");
        var discovery = RecordingActor.CreateChannel(2);
        var presentations = RecordingActor.CreateChannel(2);
        var publishedMaps = Channel.CreateUnbounded<TargetMap>();
        var publication = new KeyboardHintPublication();
        var discoveryProps = RecordingActor.CreateProps(discovery.Writer);
        var overlay = system.ActorOf(RecordingActor.CreateProps(presentations.Writer));

        Action<TargetMap?> publish = map =>
        {
            publication.Publish(map);
            if (map is not null)
            {
                publishedMaps.Writer.TryWrite(map);
            }
        };

        var coordinator = system.ActorOf(Props.Create(() =>
            new NavigationCoordinator(discoveryProps, overlay, publish)));

        try
        {
            // Wait for the actors to be ready so startup doesn't consume the routing deadline.
            using (var startup = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                await ActorTestHelpers.ResolveTargetDiscoveryAsync(system, coordinator, startup.Token);
                await ActorTestHelpers.FlushAsync(overlay, startup.Token);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var request = TargetDiscoveryRequestId.New();
            coordinator.Tell(new KeyboardCommand.OpenHints(request));
            Assert.Equal(new DiscoverTargets(request), await discovery.Reader.ReadAsync(timeout.Token));

            var target = new DesktopTarget(TargetId.New(), new PhysicalRect(100, 200, 800, 600));
            coordinator.Tell(new TargetDiscoveryCompleted(request, new TargetDiscoveryResult.Succeeded([target])));
            var visible = Assert.IsType<ApplyTargetPresentation>(await presentations.Reader.ReadAsync(timeout.Token));
            var map = Assert.IsType<TargetPresentation.Visible>(visible.Presentation).Map;
            Assert.Equal(request, map.RequestId);
            Assert.Null(publication.Read());

            coordinator.Tell(new TargetPresentationApplied(visible.Revision.Increment()));
            await ActorTestHelpers.FlushAsync(coordinator, timeout.Token);
            Assert.Null(publication.Read());
            Assert.False(publishedMaps.Reader.TryRead(out _));

            coordinator.Tell(new TargetPresentationApplied(visible.Revision));
            await ActorTestHelpers.FlushAsync(coordinator, timeout.Token);
            Assert.True(publishedMaps.Reader.TryRead(out var confirmed));
            Assert.Same(map, confirmed);
            Assert.False(publishedMaps.Reader.TryRead(out _));
            Assert.Same(map, publication.Read());

            coordinator.Tell(new TargetPresentationApplied(visible.Revision));
            await ActorTestHelpers.FlushAsync(coordinator, timeout.Token);
            Assert.False(publishedMaps.Reader.TryRead(out _));

            var otherRequest = TargetDiscoveryRequestId.New();
            Assert.NotEqual(request, otherRequest);
            coordinator.Tell(new KeyboardCommand.CloseHints(otherRequest));
            await ActorTestHelpers.FlushAsync(coordinator, timeout.Token);
            await ActorTestHelpers.FlushAsync(overlay, timeout.Token);
            Assert.False(presentations.Reader.TryRead(out _));
            Assert.Same(map, publication.Read());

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
}
