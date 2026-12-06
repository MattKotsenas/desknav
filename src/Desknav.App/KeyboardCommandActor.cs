using Akka.Actor;
using Akka.Event;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;

namespace Desknav.App;

internal sealed class KeyboardCommandActor : TraceableActor
{
    public KeyboardCommandActor(
        KeyboardDesktop desktop,
        LocalDesktopActions localActions,
        KomorebiClient client,
        SweepFocusGate focusGate,
        CancellationToken stopping)
    {
        var log = Context.GetLogger();
        ReceiveAsync<KeyboardCommand>(async command =>
        {
            if (stopping.IsCancellationRequested)
                return;

            using var operation = DesknavTrace.Start("desknav.keyboard.command");
            operation?.SetTag("desknav.action", command.GetType().Name);
            try
            {
                switch (command)
                {
                    case KeyboardCommand.Komorebi komorebi:
                        if (!focusGate.TryEnter())
                        {
                            operation?.SetTag("desknav.outcome", "focus_owned_by_sweep");
                            log.Info("Skipped Komorebi {0} while window reacquisition owns focus.", komorebi.Verb);
                            break;
                        }

                        try
                        {
                            string[] arguments =
                                [komorebi.Verb, .. new[] { komorebi.Argument, komorebi.Option }.OfType<string>()];
                            using var transport = DesknavTrace.Start("desknav.komorebi.command");
                            transport?.SetTag("desknav.action", komorebi.Verb);
                            try
                            {
                                await client.RunAsync(stopping, arguments);
                            }
                            catch (Exception failure)
                            {
                                if (failure is OperationCanceledException && stopping.IsCancellationRequested)
                                    transport?.SetTag("desknav.outcome", "canceled");
                                else
                                {
                                    if (failure is TimeoutException)
                                        transport?.SetTag("desknav.outcome", "timed_out");
                                    DesknavTrace.Fail(transport, failure);
                                }
                                throw;
                            }
                        }
                        finally
                        {
                            focusGate.Exit();
                        }
                        break;
                    case KeyboardCommand.AppShortcut shortcut:
                        desktop.SendShortcut(shortcut, cancellationToken: stopping);
                        break;
                    case KeyboardCommand.PlaySound sound:
                        localActions.PlaySound(sound.Sound);
                        break;
                    case KeyboardCommand.OpenKeymap:
                        localActions.OpenKeymap();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(command));
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                operation?.SetTag("desknav.outcome", "canceled");
            }
            catch (Exception error)
            {
                DesknavTrace.Fail(operation, error);
                log.Error(error, "Keyboard command {0} failed.", command.GetType().Name);
            }
        });
    }
}
