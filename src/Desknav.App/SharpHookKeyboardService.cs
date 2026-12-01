using Akka.Actor;
using Akka.Hosting;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

using SharpHook;
using SharpHook.Data;

namespace Desknav.App;

internal sealed class SharpHookKeyboardService(
    IRequiredActor<RuntimeGuardian> runtime,
    RuntimeOutcome outcome,
    KeyboardDesktop desktop,
    KeyboardHintPublication hints,
    WindowModeBorder border,
    ILogger<SharpHookKeyboardService> log)
    : BackgroundService
{
    private readonly TaskCompletionSource _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Ready => _ready.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recipient = runtime.ActorRef;
        var input = new KeyboardInput();
        var readForeground = desktop.ReadForeground;
        var pointer = new PointerOutput(desktop, log, TimeProvider.System);
        using var pointerStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var pointerRun = pointer.RunAsync(pointerStop.Token);
        using var hook = new SimpleGlobalHook();
        hook.HookEnabled += (_, _) => _ready.TrySetResult();
        hook.KeyPressed += (_, args) => Handle(args, down: true);
        hook.KeyReleased += (_, args) => Handle(args, down: false);

        try
        {
            var running = hook.RunAsync(GlobalHookType.Keyboard, useBackgroundThread: true);
            if (await Task.WhenAny(Ready, running).WaitAsync(TimeSpan.FromSeconds(5))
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
            await pointerStop.CancelAsync().ConfigureAwait(false);
            try
            {
                await pointerRun.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (pointerStop.IsCancellationRequested)
            {
            }
        }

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
            var decision = input.Handle(key, down, readForeground, identity, label, hints.Read());
            args.SuppressEvent = decision.Swallow;
            if (wasWindowMode != input.InWindowMode)
                border.Publish(input.InWindowMode);
            var gesture = decision.Command is KeyboardCommand.Click or KeyboardCommand.Scroll or KeyboardCommand.PointAtHint
                ? decision.Command
                : null;
            pointer.Publish(input.PointerHeld, gesture);

            var command = decision.Command switch
            {
                KeyboardCommand.Click or KeyboardCommand.Scroll => null,
                KeyboardCommand.PointAtHint point => new KeyboardCommand.CloseHints(point.RequestId),
                _ => decision.Command,
            };
            if (command is not null)
                recipient.Tell(command, ActorRefs.NoSender);
        }
    }
}
