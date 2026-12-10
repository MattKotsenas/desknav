using Akka.Actor;
using Akka.Event;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Desknav.App.DesktopRules;
using Desknav.App.Diagnostics;
using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;
using Desknav.UI;

namespace Desknav.App;

/// <summary>
/// Owns the critical local actor graph and translates unrecoverable component
/// loss into host shutdown.
/// </summary>
internal sealed partial class RuntimeGuardian : TraceableActor
{
    private static readonly TimeSpan TargetDiscoveryTimeout =
        TimeSpan.FromSeconds(5);

    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly RuntimeOutcome _outcome;
    private readonly TracingOptions _trace;
    private readonly ILogger<RuntimeGuardian> _diagnostics;
    private readonly ILoggingAdapter _log = Context.GetLogger();

    public RuntimeGuardian(
        ITargetDiscovery targetDiscovery,
        IOverlayRenderer overlayRenderer,
        IHostApplicationLifetime applicationLifetime,
        RuntimeOutcome outcome,
        KeyboardDesktop keyboardDesktop,
        KeyboardHintPublication keyboardHints,
        TeamsCallSurface teamsSurface,
        WindowReacquisition reacquisition,
        LocalDesktopActions localActions,
        KomorebiClient komorebiClient,
        SweepFocusGate sweepFocusGate,
        RexDispatch rexDispatch,
        TimeProvider time,
        TracingOptions trace,
        ILogger<RuntimeGuardian> diagnostics)
    {
        _applicationLifetime = applicationLifetime;
        _outcome = outcome;
        _trace = trace;
        _diagnostics = diagnostics;

        var overlay = Context.ActorOf(
            OverlayActor.CreateProps(overlayRenderer),
            "overlay");
        var discovery = TargetDiscoveryActor.CreateProps(targetDiscovery, TargetDiscoveryTimeout);
        var coordinator = Context.ActorOf(
            Props.Create(() => new NavigationCoordinator(discovery, overlay, keyboardHints.Publish)),
            "coordinator");
        Context.Watch(overlay);
        Context.Watch(coordinator);

        Receive<RuntimeFailure>(failure => StopApplication(failure.Cause, Sender.Path.Name));
        Receive<Terminated>(Handle);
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
        var teams = Context.ActorOf(
            Props.Create(() => new TeamsCallActor(teamsSurface, keyboardDesktop, time, stopping)),
            "teams-call");
        Context.Watch(teams);
        Receive<KeyboardCommand.LeaveTeamsCall>(teams.Forward);
        Receive<KeyboardCommand.JoinTeamsCall>(teams.Forward);
        Receive<KeyboardCommand.OpenHints>(command => coordinator.Tell(command, Self));
        Receive<KeyboardCommand.CloseHints>(command => coordinator.Tell(command, Self));
        var rex = Context.ActorOf(
            Props.Create(() => new RexNavigationSupervisor(
                Props.Create(() => new RexNavigationActor(rexDispatch, stopping)))),
            "rex-navigation");
        Receive<KeyboardCommand.RexAction>(rex.Forward);
        Receive<KeyboardCommand>(commands.Forward);
    }

    protected override SupervisorStrategy SupervisorStrategy() =>
        new OneForOneStrategy(
            exception =>
            {
                StopApplication(exception, Sender.Path.Name);
                return Directive.Stop;
            });

    private void Handle(Terminated terminated)
        => StopApplication(
            new InvalidOperationException(
                $"{terminated.ActorRef.Path.Name} stopped unexpectedly."),
            terminated.ActorRef.Path.Name);

    private void StopApplication(Exception cause, string stoppedActor)
    {
        if (_trace.Enabled && _outcome.Failure is null)
            LogActorFailure(_diagnostics, stoppedActor, "stop_host", cause.GetType().FullName);
        _outcome.RecordFailure(cause);
        _log.Error(cause, "A critical Desknav component failed.");
        _applicationLifetime.StopApplication();
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "Actor {Actor} supervision: {Decision} ({ErrorType})")]
    private static partial void LogActorFailure(ILogger logger, string actor, string decision, string? errorType);
}
