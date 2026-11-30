namespace Desknav.ControlPlane;

internal static class KeyboardCommandDispatch
{
    public static Task Run(
        KeyboardCommand command,
        Func<nint> foreground,
        Func<Task> focusLeft,
        Func<char, Task> sendTerminalPrefix) =>
        command switch
        {
            KeyboardCommand.FocusLeft => focusLeft(),
            KeyboardCommand.TerminalPrefix terminal =>
                foreground() == terminal.Window ? sendTerminalPrefix(terminal.Key) : Task.CompletedTask,
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
}
