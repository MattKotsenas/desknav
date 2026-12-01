using Akka.Actor;
using Akka.Event;

using Microsoft.Extensions.Hosting;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;
using Desknav.UI;

namespace Desknav.App;

/// <summary>
/// Owns the critical local actor graph and translates unrecoverable component
/// loss into host shutdown.
/// </summary>
internal sealed class RuntimeGuardian : ReceiveActor
{
    private static readonly TimeSpan TargetDiscoveryTimeout =
        TimeSpan.FromSeconds(5);

    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly RuntimeOutcome _outcome;
    private readonly ILoggingAdapter _log = Context.GetLogger();

    public RuntimeGuardian(
        ITargetDiscovery targetDiscovery,
        IOverlayRenderer overlayRenderer,
        IHostApplicationLifetime applicationLifetime,
        RuntimeOutcome outcome,
        KeyboardDesktop? keyboardDesktop = null,
        KeyboardHintPublication? keyboardHints = null,
        TeamsCallSurface? teamsSurface = null,
        WindowReacquisition? reacquisition = null,
        LocalDesktopActions? localActions = null,
        KomorebiClient? komorebiClient = null,
        SweepFocusGate? sweepFocusGate = null)
    {
        _applicationLifetime = applicationLifetime;
        _outcome = outcome;

        var overlay = Context.ActorOf(
            OverlayActor.CreateProps(overlayRenderer),
            "overlay");
        var discovery = TargetDiscoveryActor.CreateProps(targetDiscovery, TargetDiscoveryTimeout);
        var coordinator = Context.ActorOf(
            keyboardHints is null
                ? NavigationCoordinator.CreateProps(discovery, ActorRefs.Nobody, overlay)
                : Props.Create(() => new NavigationCoordinator(
                    discovery, ActorRefs.Nobody, overlay, keyboardHints.Publish)),
            "coordinator");
        Context.Watch(overlay);
        Context.Watch(coordinator);

        Receive<RuntimeFailure>(failure => StopApplication(failure.Cause));
        Receive<Terminated>(Handle);
        if (keyboardDesktop is null)
        {
            var kanata = Context.ActorOf(KanataActor.CreateProps(coordinator), "kanata");
            Context.Watch(kanata);
            ReceiveAny(kanata.Forward);
        }
        else
        {
            ArgumentNullException.ThrowIfNull(reacquisition);
            ArgumentNullException.ThrowIfNull(localActions);
            ArgumentNullException.ThrowIfNull(komorebiClient);
            ArgumentNullException.ThrowIfNull(sweepFocusGate);
            var stopping = applicationLifetime.ApplicationStopping;
            var commands = Context.ActorOf(
                Props.Create(() => new KeyboardCommandActor(
                    keyboardDesktop, localActions, komorebiClient, sweepFocusGate, stopping)),
                "keyboard-commands");
            Context.Watch(commands);
            var sweep = Context.ActorOf(
                Props.Create(() => new WindowReacquisitionActor(reacquisition, stopping)),
                "window-reacquisition");
            Context.Watch(sweep);
            Receive<KeyboardCommand.ReacquireWindows>(sweep.Forward);
            ArgumentNullException.ThrowIfNull(teamsSurface);
            var teams = Context.ActorOf(
                Props.Create(() => new TeamsCallActor(teamsSurface, keyboardDesktop, stopping)),
                "teams-call");
            Context.Watch(teams);
            Receive<KeyboardCommand.LeaveTeamsCall>(teams.Forward);
            Receive<KeyboardCommand.JoinTeamsCall>(teams.Forward);
            Receive<KeyboardCommand.OpenHints>(command => coordinator.Tell(command, Self));
            Receive<KeyboardCommand.CloseHints>(command => coordinator.Tell(command, Self));
            Receive<KeyboardCommand>(commands.Forward);
        }
    }

    protected override SupervisorStrategy SupervisorStrategy() =>
        new OneForOneStrategy(
            exception =>
            {
                StopApplication(exception);
                return Directive.Stop;
            });

    private void Handle(Terminated terminated)
        => StopApplication(
            new InvalidOperationException(
                $"{terminated.ActorRef.Path.Name} stopped unexpectedly."));

    private void StopApplication(Exception cause)
    {
        _outcome.RecordFailure(cause);
        _log.Error(cause, "A critical Desknav component failed.");
        _applicationLifetime.StopApplication();
    }
}
