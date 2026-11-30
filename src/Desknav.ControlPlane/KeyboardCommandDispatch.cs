namespace Desknav.ControlPlane;

internal static class KeyboardCommandDispatch
{
    public static Task Run(
        KeyboardCommand command,
        Func<nint> foreground,
        Func<KeyboardCommand.Komorebi, Task> runKomorebi,
        Func<KeyboardKey, Task> sendTerminalPrefix) =>
        command switch
        {
            KeyboardCommand.Komorebi komorebi => runKomorebi(komorebi),
            KeyboardCommand.TerminalPrefix terminal =>
                foreground() == terminal.Window ? sendTerminalPrefix(terminal.Key) : Task.CompletedTask,
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
}
