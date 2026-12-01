using Akka.Actor;
using Akka.Event;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

namespace Desknav.App;

internal sealed class KeyboardCommandActor : ReceiveActor
{
    public KeyboardCommandActor(KeyboardDesktop desktop, LocalDesktopActions localActions)
    {
        var log = Context.GetLogger();
        ReceiveAsync<KeyboardCommand>(async command =>
        {
            try
            {
                switch (command)
                {
                    case KeyboardCommand.Komorebi komorebi:
                        await desktop.RunKomorebi(komorebi);
                        break;
                    case KeyboardCommand.AppShortcut shortcut:
                        desktop.SendShortcut(shortcut);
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
            catch (Exception error)
            {
                log.Error(error, "Keyboard command {0} failed.", command.GetType().Name);
            }
        });
    }
}
