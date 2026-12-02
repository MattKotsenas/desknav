using Akka.Actor;

using Desknav.ControlPlane;

namespace Desknav.ControlPlane.Tests;

public sealed class NavigationCoordinatorTargetDiscoveryTests
{
    private static readonly TimeSpan TestTimeout =
        TimeSpan.FromSeconds(10);

    private static readonly Action<TargetMap?> IgnoreKeyboardHints = _ => { };

    [Fact]
    public async Task RoutesDiscoveryCancellationWhenReplacingOrClosingTheRound()
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var discovery = RecordingActor.CreateChannel(4);
        var system = ActorSystem.Create(
            $"navigation-target-discovery-{Guid.NewGuid():N}");

        try
        {
            var discoveryProps = RecordingActor.CreateProps(discovery.Writer);
            var coordinator = system.ActorOf(Props.Create(() =>
                new NavigationCoordinator(discoveryProps, ActorRefs.Nobody, IgnoreKeyboardHints)));
            var first = TargetDiscoveryRequestId.New();
            var second = TargetDiscoveryRequestId.New();
            Assert.NotEqual(first, second);

            coordinator.Tell(new KeyboardCommand.OpenHints(first));
            Assert.Equal(new DiscoverTargets(first), await discovery.Reader.ReadAsync(timeout.Token));

            coordinator.Tell(new KeyboardCommand.OpenHints(second));
            Assert.Equal(new CancelTargetDiscovery(first), await discovery.Reader.ReadAsync(timeout.Token));
            Assert.Equal(new DiscoverTargets(second), await discovery.Reader.ReadAsync(timeout.Token));

            coordinator.Tell(new KeyboardCommand.CloseHints(second));
            Assert.Equal(new CancelTargetDiscovery(second), await discovery.Reader.ReadAsync(timeout.Token));
        }
        finally
        {
            await TerminateAsync(system);
        }
    }

    [Fact]
    public async Task OwnerConstructionFailureTerminatesActorSystem()
    {
        using var timeout =
            new CancellationTokenSource(TestTimeout);
        var system = ActorSystem.Create(
            $"target-discovery-construction-failure-{Guid.NewGuid():N}");

        try
        {
            system.ActorOf(
                Props.Create(
                    () => new RuntimeFailureTestParent(
                        Props.Create(() => new NavigationCoordinator(
                            Props.Create(() => new FailingConstructionActor()),
                            ActorRefs.Nobody,
                            IgnoreKeyboardHints)))));

            await system.WhenTerminated.WaitAsync(timeout.Token);
        }
        finally
        {
            await TerminateAsync(system);
        }
    }

    [Fact]
    public async Task OwnerFailureTerminatesActorSystem()
    {
        using var timeout =
            new CancellationTokenSource(TestTimeout);
        var system = ActorSystem.Create(
            $"target-discovery-owner-failure-{Guid.NewGuid():N}");

        try
        {
            system.ActorOf(
                Props.Create(
                    () => new RuntimeFailureTestParent(
                        Props.Create(() => new NavigationCoordinator(
                            Props.Create(() => new FailingActor()),
                            ActorRefs.Nobody,
                            IgnoreKeyboardHints)))));

            await system.WhenTerminated.WaitAsync(timeout.Token);
        }
        finally
        {
            await TerminateAsync(system);
        }
    }

    private static async Task TerminateAsync(ActorSystem system)
    {
        using var timeout =
            new CancellationTokenSource(TestTimeout);
        await system.Terminate().WaitAsync(timeout.Token);
    }

    private sealed class FailingActor : ReceiveActor
    {
        public FailingActor()
        {
            ReceiveAny(
                _ => throw new InvalidOperationException(
                    "Target discovery owner failed."));
        }

        protected override void PreStart() =>
            Self.Tell(new object());
    }

    private sealed class FailingConstructionActor : ReceiveActor
    {
        public FailingConstructionActor() =>
            throw new InvalidOperationException(
                "Target discovery owner construction failed.");
    }

    private sealed class RuntimeFailureTestParent : ReceiveActor
    {
        public RuntimeFailureTestParent(Props coordinatorProps)
        {
            Context.ActorOf(coordinatorProps);
            Receive<RuntimeFailure>(_ => Context.System.Terminate());
        }
    }
}