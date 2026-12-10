using System.Diagnostics;

using Akka.Actor;
using Akka.Hosting;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Desknav.App.DesktopRules;
using Desknav.App.Diagnostics;
using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;

using SharpHook;
using SharpHook.Data;

using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Desknav.App;

internal sealed partial class SharpHookKeyboardService(
    IRequiredActor<RuntimeGuardian> runtime,
    RuntimeOutcome outcome,
    KeyboardDesktop desktop,
    KeyboardHintPublication hints,
    WindowModeBorder border,
    PointerModeCursor pointerCursor,
    IHostApplicationLifetime applicationLifetime,
    ILogger<SharpHookKeyboardService> log,
    TimeProvider time,
    TracingOptions trace)
    : BackgroundService
{
    private readonly TaskCompletionSource _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Ready => _ready.Task;

    protected override async Task ExecuteAsync(CancellationToken serviceStopping)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(
            serviceStopping, applicationLifetime.ApplicationStopping);
        var stoppingToken = stopping.Token;
        var recipient = runtime.ActorRef;
        var input = new KeyboardInput();
        Activity? activation = null;
        Activity? hintRound = null;
        TargetDiscoveryRequestId? selectedHint = null;
        var readForeground = desktop.ReadForeground;
        var pointer = new PointerOutput(desktop, log, time, DismissHint);
        using var pointerStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var pointerRun = pointer.RunAsync(pointerStop.Token);
        using var hook = new SimpleGlobalHook();
        hook.HookEnabled += (_, _) => _ready.TrySetResult();
        hook.KeyPressed += (_, args) => Handle(args, down: true);
        hook.KeyReleased += (_, args) => Handle(args, down: false);

        try
        {
            var running = hook.RunAsync(GlobalHookType.Keyboard, useBackgroundThread: true);
            if (await Task.WhenAny(Ready, running).WaitAsync(TimeSpan.FromSeconds(5), time, CancellationToken.None)
                    .ConfigureAwait(false) == Ready)
            {
                using var registration = stoppingToken.Register(hook.Stop);
                var ended = await Task.WhenAny(running, pointerRun).ConfigureAwait(false);
                if (ended == pointerRun && !stoppingToken.IsCancellationRequested)
                    await pointerRun.ConfigureAwait(false);
                await running.ConfigureAwait(false);
            }
            else
            {
                await running.ConfigureAwait(false);
            }

            if (!stoppingToken.IsCancellationRequested)
                throw new InvalidOperationException("The keyboard hook stopped unexpectedly.");
        }
        catch (Exception error)
        {
            _ready.TrySetException(error);
            outcome.RecordFailure(error);
            throw;
        }
        finally
        {
            End(ref hintRound, "shutdown");
            End(ref activation, "shutdown");
            await pointerStop.CancelAsync().ConfigureAwait(false);
            try
            {
                await pointerRun.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (pointerStop.IsCancellationRequested)
            {
            }
        }

        static void End(ref Activity? activity, string outcome)
        {
            activity?.SetTag("desknav.outcome", outcome);
            activity?.Stop();
            activity = null;
        }

        void DismissHint(TargetDiscoveryRequestId requestId) =>
            recipient.Tell(new KeyboardCommand.CloseHints(requestId), ActorRefs.NoSender);

        void Handle(KeyboardHookEventArgs args, bool down)
        {
            if (stoppingToken.IsCancellationRequested
                || (args.IsEventSimulated && !desktop.AcceptSimulatedInput))
            {
                return;
            }

            var key = (KeyboardKey)args.Data.RawCode;
            // Native raw codes distinguish keys for which SharpHook has no portable key code.
            var identity = args.Data.KeyCode == KeyCode.VcUndefined
                ? 0x10000 + args.Data.RawCode
                : (int)args.Data.KeyCode;
            var label = args.Data.RawCode is >= 'A' and <= 'Z'
                ? (char)(args.Data.RawCode + ('a' - 'A'))
                : default;
            var wasWindowMode = input.InWindowMode;
            var wasPointerMode = input.InPointerMode;
            var wasActive = trace.Enabled && input.IsActive;
            var confirmedHints = hints.Read();
            var decision = input.Handle(key, down, readForeground, identity, label, confirmedHints);
            args.SuppressEvent = decision.Swallow;
            if (!trace.Enabled)
            {
                Dispatch();
                return;
            }

            var previous = Activity.Current;
            try
            {
                if (!wasActive && input.IsActive)
                    activation = DesknavTrace.StartActivation();

                Activity.Current = activation;
                if (decision.Command is KeyboardCommand.OpenHints)
                    hintRound = DesknavTrace.Start("desknav.hints.round");

                Activity.Current = hintRound ?? activation;
                if (log.IsEnabled(LogLevel.Debug))
                {
                    var observedAt = time.GetUtcNow();
                    LogKey(log, args.Data.RawCode, down, decision.Swallow, observedAt);
                }
                Dispatch();
            }
            finally
            {
                if (wasActive && !input.IsActive)
                {
                    var outcome = down && key == KeyboardKey.Escape ? "canceled" : "finished";
                    End(ref hintRound, outcome);
                    End(ref activation, outcome);
                }

                Activity.Current = previous;
            }

            void Dispatch()
            {
                if (wasWindowMode != input.InWindowMode)
                    border.Publish(input.InWindowMode);
                if (wasPointerMode != input.InPointerMode)
                    pointerCursor.Publish(input.InPointerMode);
                if (decision.Command is KeyboardCommand.PointAtHint point)
                    selectedHint = point.RequestId;
                else if (decision.Command is KeyboardCommand.OpenHints)
                    selectedHint = null;

                var gesture = decision.Command is KeyboardCommand.Click or KeyboardCommand.Scroll or KeyboardCommand.PointAtHint
                    ? decision.Command
                    : null;
                pointer.Publish(input.PointerHeld, gesture);

                if (gesture is not null)
                    return;

                if (decision.Command is { } command)
                {
                    recipient.Tell(command, ActorRefs.NoSender);
                }
                // Selection returns to typing before the point completes. Escape can
                // still dismiss that visual without changing how the key is handled.
                else if (down && key == KeyboardKey.Escape
                    && selectedHint is { } requestId && confirmedHints?.RequestId == requestId)
                {
                    selectedHint = null;
                    DismissHint(requestId);
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, SkipEnabledCheck = true,
        Message = "Key {Key} down={Down} swallowed={Swallowed} at {ObservedAt}")]
    private static partial void LogKey(ILogger logger, int key, bool down, bool swallowed, DateTimeOffset observedAt);
}
