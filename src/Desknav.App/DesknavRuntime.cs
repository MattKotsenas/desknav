using System.Windows.Threading;

using Akka.Actor;
using Akka.DependencyInjection;
using Akka.Hosting;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Desknav.App.DesktopRules;
using Desknav.App.Diagnostics;
using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;
using Desknav.UI;
using Desknav.UI.Wpf;
using Desknav.UIAutomation;

namespace Desknav.App;

internal static class DesknavRuntime
{
    public static IHostBuilder CreateHostBuilder(
        string[] args,
        Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(dispatcher);

        var tracing = args.Contains("--trace", StringComparer.Ordinal);
        return Host
            .CreateDefaultBuilder(args.Where(arg => arg != "--trace").ToArray())
            .UseConsoleLifetime()
            .ConfigureServices(
                services =>
                {
#pragma warning disable RS0030 // Bind the production clock at the composition root.
                    services.AddSingleton(TimeProvider.System);
#pragma warning restore RS0030
                    services.AddSingleton(new TracingOptions(tracing));
                    if (tracing)
                        services.AddDesknavTelemetry();
                    services.AddSingleton<KeyboardDesktop>();
                    services.AddSingleton<TeamsCallSurface>();
                    services.AddSingleton<KomorebiClient>();
                    services.AddSingleton<KomorebiEventReader>();
                    services.AddSingleton<LocalDesktopActions>();
                    services.AddSingleton<WindowModeBorder>();
                    services.AddSingleton<SweepFocusGate>();
                    services.AddSingleton<IWindowSweepSurface, WindowsSweepSurface>();
                    services.AddSingleton<IRexTransport, RexProcessTransport>();
                    services.AddSingleton<RexDispatch>();
                    services.AddSingleton(provider => new WindowReacquisition(
                        provider.GetRequiredService<KomorebiClient>(),
                        provider.GetRequiredService<ILogger<WindowReacquisition>>(),
                        provider.GetRequiredService<SweepFocusGate>(),
                        provider.GetRequiredService<TimeProvider>()));
                    services.AddSingleton<KeyboardHintPublication>();

                    services.AddSingleton(dispatcher);
                    services.AddSingleton<
                        ITargetDiscovery,
                        WindowsTargetDiscovery>();
                    services.AddSingleton<IOverlayRenderer>(
                        provider => new WpfOverlayRenderer(
                            provider.GetRequiredService<Dispatcher>()));
                    services.AddSingleton<RuntimeOutcome>();
                    services.AddAkka(
                        "desknav",
                        (builder, _) =>
                        {
                            builder.AddHocon(
                                """
                                akka.coordinated-shutdown {
                                  run-by-clr-shutdown-hook = off
                                }
                                """,
                                HoconAddMode.Prepend);
                            if (tracing)
                            {
                                builder.AddHocon(
                                    $$"""
                                    desknav-trace-mailbox {
                                      mailbox-type = "{{typeof(TraceMailbox).AssemblyQualifiedName}}"
                                    }
                                    akka.actor.deployment {
                                      "/runtime" { mailbox = desknav-trace-mailbox }
                                      "/runtime/**" { mailbox = desknav-trace-mailbox }
                                    }
                                    """,
                                    HoconAddMode.Prepend);
                            }
                            builder.WithActors(
                                (system, registry, resolver) =>
                                {
                                    var runtime = system.ActorOf(
                                        resolver.Props<RuntimeGuardian>(),
                                        "runtime");
                                    registry.Register<RuntimeGuardian>(
                                        runtime);
                                });
                        });
                    services.AddHostedService(provider => provider.GetRequiredService<WindowModeBorder>());
                    services.AddHostedService<KomorebiWindowRules>();
                    services.AddSingleton<PointerModeCursor>();
                    services.AddHostedService(provider => provider.GetRequiredService<PointerModeCursor>());
                    services.AddHostedService<SharpHookKeyboardService>();
                });
    }
}
