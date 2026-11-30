using Akka.Actor;
using Akka.Event;

using Desknav.ControlPlane;

namespace Desknav.App;

internal sealed class KeyboardCommandActor : ReceiveActor
{
    public KeyboardCommandActor(KeyboardDesktop desktop)
    {
        var log = Context.GetLogger();
        ReceiveAsync<KeyboardCommand>(async command =>
        {
            try
            {
                if (command is KeyboardCommand.PointAtHint point)
                    desktop.PointAt(point.Point);
                else
                    await KeyboardCommandDispatch.Run(
                        command, desktop.ForegroundHandle, desktop.RunKomorebi, desktop.SendTerminalPrefix);
            }
            catch (Exception error)
            {
                log.Error(error, "Keyboard command {0} failed.", command.GetType().Name);
            }
        });
    }
}
