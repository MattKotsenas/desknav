using Akka.Actor;
using Akka.Event;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

namespace Desknav.App;

internal sealed class KeyboardCommandActor : ReceiveActor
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

            try
            {
                switch (command)
                {
                    case KeyboardCommand.Komorebi komorebi:
                        if (!focusGate.TryEnter())
                        {
                            log.Info("Skipped Komorebi {0} while window reacquisition owns focus.", komorebi.Verb);
                            break;
                        }

                        try
                        {
                            string[] arguments =
                                [komorebi.Verb, .. new[] { komorebi.Argument, komorebi.Option }.OfType<string>()];
                            await client.RunAsync(stopping, arguments);
                        }
                        finally
                        {
                            focusGate.Exit();
                        }
                        break;
                    case KeyboardCommand.AppShortcut shortcut:
                        desktop.SendShortcut(shortcut, stopping);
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
            }
            catch (Exception error)
            {
                log.Error(error, "Keyboard command {0} failed.", command.GetType().Name);
            }
        });
    }
}
