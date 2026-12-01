using System.Net;
using System.Windows.Threading;

using Akka.Actor;
using Akka.DependencyInjection;
using Akka.Hosting;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;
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

        return Host
            .CreateDefaultBuilder(args)
            .UseConsoleLifetime()
            .ConfigureServices(
                (context, services) =>
                {
                    var useSharpHook = context.Configuration.GetValue<bool>("Keyboard:UseSharpHook");
                    if (useSharpHook)
                    {
                        services.AddSingleton<KeyboardDesktop>();
                        services.AddSingleton<TeamsCallSurface>();
                        services.AddSingleton<KomorebiClient>();
                        services.AddSingleton(provider => new KomorebiEventReader(
                            provider.GetRequiredService<KomorebiClient>(),
                            provider.GetRequiredService<ILogger<KomorebiEventReader>>()));
                        services.AddSingleton<LocalDesktopActions>();
                        services.AddSingleton<WindowModeBorder>();
                        services.AddSingleton<SweepFocusGate>();
                        services.AddSingleton(provider => new WindowReacquisition(
                            provider.GetRequiredService<KomorebiClient>(),
                            provider.GetRequiredService<ILogger<WindowReacquisition>>(),
                            provider.GetRequiredService<SweepFocusGate>()));
                        services.AddSingleton<KeyboardHintPublication>();
                        services.AddSingleton<SharpHookKeyboardService>();
                    }
                    else
                    {
                        services
                            .AddOptionsWithValidateOnStart<KanataOptions, KanataOptionsValidator>()
                            .BindConfiguration(KanataOptions.SectionName);
                        services.AddSingleton(
                            provider => IPEndPoint.Parse(
                                provider.GetRequiredService<IOptions<KanataOptions>>().Value.Endpoint));
                        services.AddSingleton<IKanataFrameParser, KanataFrameParser>();
                        services.AddSingleton<KanataTcpIngress>();
                    }

                    services.AddSingleton(dispatcher);
                    services.AddSingleton<ITargetScanner, WindowsTargetScanner>();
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
                    if (useSharpHook)
                    {
                        services.AddHostedService(provider => provider.GetRequiredService<WindowModeBorder>());
                        services.AddHostedService<KomorebiWindowRules>();
                        services.AddHostedService(provider => provider.GetRequiredService<SharpHookKeyboardService>());
                    }
                    else
                    {
                        services.AddHostedService<KanataIngressService>();
                    }
                });
    }
}
