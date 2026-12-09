using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;

using Akka.Actor;
using Akka.Configuration;
using Akka.Event;

using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;

namespace Desknav.ControlPlane.Tests;

public sealed class NavigationCoordinatorRoutingTests(ITestOutputHelper output)
{
    [Fact]
    public async Task KeyboardMapIsPublishedOnlyOnceForTheMatchingOverlayAcknowledgment()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var start = Stopwatch.GetTimestamp();
        var name = $"keyboard-presentation-{Guid.NewGuid():N}";
        var mode = Environment.GetEnvironmentVariable("ROUTING_PROBE_MODE");
        var events = new ConcurrentQueue<string>();
        void Mark(string value) => events.Enqueue($"{Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms: {value}");
        using var listener = mode == "traced" ? new ActivityListener
        {
            ShouldListenTo = source => source.Name == DesknavTrace.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => Mark($"span {activity.OperationName} trace={activity.TraceId} id={activity.SpanId} parent={activity.ParentSpanId} queue_ms={activity.GetTagItem("desknav.queue.wait_ms")}"),
        } : null;
        if (listener is not null)
            ActivitySource.AddActivityListener(listener);
        var config = listener is null ? null : ConfigurationFactory.ParseString($$"""
            trace-mailbox.mailbox-type = "{{typeof(TraceMailbox).AssemblyQualifiedName}}"
            akka.actor.deployment {
              "/route" { mailbox = trace-mailbox }
              "/route/**" { mailbox = trace-mailbox }
            }
            """);
        using var system = config is null ? ActorSystem.Create(name) : ActorSystem.Create(name, config);
        var observe = mode is "observed" or "traced";
        using var deadline = observe ? timeout.Token.Register(() =>
        {
            ThreadPool.GetAvailableThreads(out var available, out _);
            Mark($"deadline fired (pool threads={ThreadPool.ThreadCount}, available={available}, pending={ThreadPool.PendingWorkItemCount})");
        }) : default;
        if (observe)
        {
            Mark("system created");
            NavigationCoordinator.RoutingProbe = (from, value) => { if (from == name) Mark(value); };
            Action<string> mark = Mark;
            var observer = system.ActorOf(Props.Create(() => new RoutingObserver(mark)));
            system.EventStream.Subscribe(observer, typeof(DeadLetter));
            system.EventStream.Subscribe(observer, typeof(Warning));
            system.EventStream.Subscribe(observer, typeof(Error));
        }
        var discovery = RecordingActor.CreateChannel(2);
        var presentations = RecordingActor.CreateChannel(2);
        var publishedMaps = Channel.CreateUnbounded<TargetMap>();
        var publication = new KeyboardHintPublication();
        var discoveryProps = RecordingActor.CreateProps(discovery.Writer,
            observe ? message => Mark($"discovery probe received {message.GetType().Name}") : null);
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
            new NavigationCoordinator(discoveryProps, overlay, publish)), "route");

        try
        {
            var request = TargetDiscoveryRequestId.New();
            if (observe) Mark("test sends OpenHints");
            using (listener is null ? null : DesknavTrace.StartActivation())
                coordinator.Tell(new KeyboardCommand.OpenHints(request));
            if (observe) Mark("test returned from Tell");
            Assert.Equal(new DiscoverTargets(request), await discovery.Reader.ReadAsync(timeout.Token));
            if (observe) Mark("test read DiscoverTargets");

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
            if (observe) Mark("test left assertions");
            await system.Terminate();
            if (observe)
            {
                NavigationCoordinator.RoutingProbe = null;
                foreach (var item in events)
                    output.WriteLine(item);
            }
        }
    }

    private sealed class RoutingObserver : ReceiveActor
    {
        public RoutingObserver(Action<string> mark)
        {
            Receive<DeadLetter>(message => mark($"dead letter: {message.Message.GetType().Name} to {message.Recipient.Path}"));
            Receive<Warning>(message => mark($"warning: {message.LogSource}: {message.Message}"));
            Receive<Error>(message => mark($"error: {message.LogSource}: {message.Cause}"));
        }
    }
}
