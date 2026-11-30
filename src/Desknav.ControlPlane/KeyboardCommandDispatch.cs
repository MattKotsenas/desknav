namespace Desknav.ControlPlane;

internal static class KeyboardCommandDispatch
{
    public static Task Run(
        KeyboardCommand command,
        Func<nint> foreground,
        Func<KeyboardCommand.Komorebi, Task> runKomorebi,
        Func<KeyboardCommand.AppShortcut, Task> sendShortcut) =>
        command switch
        {
            KeyboardCommand.Komorebi komorebi => runKomorebi(komorebi),
            KeyboardCommand.AppShortcut shortcut =>
                foreground() == shortcut.Window ? sendShortcut(shortcut) : Task.CompletedTask,
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
}
