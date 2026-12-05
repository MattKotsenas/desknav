using Akka.Actor;

using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;
using Desknav.UI;

namespace Desknav.App.Tests.Diagnostics;

public sealed class ActorTracingConventionsTests
{
    [Fact]
    public void RuntimeActorsUseTheTracingReceiveAdapter()
    {
        var runtimeAssemblies = new[]
        {
            typeof(RuntimeGuardian).Assembly,
            typeof(TargetDiscoveryActor).Assembly,
            typeof(OverlayActor).Assembly,
        };

        var untracedActors = runtimeAssemblies.SelectMany(assembly => assembly.GetTypes())
            .Where(type => !type.IsAbstract
                && type.IsSubclassOf(typeof(ActorBase))
                && !type.IsSubclassOf(typeof(TraceableActor)))
            .Select(type => type.FullName)
            .OrderBy(name => name, StringComparer.Ordinal);

        Assert.Empty(untracedActors);
    }
}
