namespace Desknav.ControlPlane;

internal static class AppKeyboardBindings
{
    private const ShortcutModifiers Control = ShortcutModifiers.Control;
    private const ShortcutModifiers Alt = ShortcutModifiers.Alt;
    private const ShortcutModifiers ControlShift = ShortcutModifiers.Control | ShortcutModifiers.Shift;
    private const ShortcutModifiers AltShift = ShortcutModifiers.Alt | ShortcutModifiers.Shift;

    internal static KeyboardCommand? Find(ForegroundWindow window, KeyboardKey key)
    {
        if (window.Handle == 0)
            return null;

        if (window.App == DesktopApp.Teams && key == KeyboardKey.X)
            return new KeyboardCommand.LeaveTeamsCall();

        var handle = window.Handle;
        if (window.App == DesktopApp.Rex)
        {
            var action = key switch
            {
                KeyboardKey.B => "client.tab.previous",
                KeyboardKey.N => "client.tab.next",
                KeyboardKey.C => "client.tab.new",
                KeyboardKey.H => "pane.focus.left",
                KeyboardKey.J => "pane.focus.down",
                KeyboardKey.K => "pane.focus.up",
                KeyboardKey.L => "pane.focus.right",
                KeyboardKey.Minus => "pane.split.down",
                KeyboardKey.Backslash => "pane.split.right",
                KeyboardKey.T => "session.switch",
                KeyboardKey.V => "client.tab.switch",
                KeyboardKey.X => "pane.close",
                KeyboardKey.Z => "pane.zoom",
                _ => null,
            };
            return action is null ? null : new KeyboardCommand.RexAction(handle, action);
        }
        if (window.App == DesktopApp.CodeFlow && key == KeyboardKey.R)
            return new KeyboardCommand.AppShortcut(handle, new(KeyboardKey.T, AltShift), new ShortcutChord(KeyboardKey.Space), new ShortcutChord(KeyboardKey.D, AltShift));

        ShortcutChord? chord = (window.App, key) switch
        {
            (DesktopApp.Edge, KeyboardKey.OpenBracket or KeyboardKey.T) => new(key, Control),
            (DesktopApp.Teams, >= KeyboardKey.One and <= KeyboardKey.Eight) => new(key, Control),
            (DesktopApp.Teams, KeyboardKey.M) => new(KeyboardKey.M, ControlShift),
            (DesktopApp.Teams, KeyboardKey.C) => new(KeyboardKey.O, ControlShift),
            (DesktopApp.Teams, KeyboardKey.U) => new(KeyboardKey.K, ControlShift),
            (DesktopApp.Teams, KeyboardKey.G) => new(KeyboardKey.E, Control),
            (DesktopApp.Teams, KeyboardKey.H) => new(KeyboardKey.Left, Alt),
            (DesktopApp.Teams, KeyboardKey.L) => new(KeyboardKey.Right, Alt),
            (DesktopApp.Teams, KeyboardKey.J) => new(KeyboardKey.PageDown, Alt),
            (DesktopApp.Teams, KeyboardKey.K) => new(KeyboardKey.PageUp, Alt),
            (DesktopApp.Teams, KeyboardKey.N) => new(KeyboardKey.J, ControlShift),
            (DesktopApp.Teams, KeyboardKey.Y) => new(KeyboardKey.A, ControlShift),
            (DesktopApp.CodeFlow, KeyboardKey.J) => new(KeyboardKey.F8),
            (DesktopApp.CodeFlow, KeyboardKey.K) => new(KeyboardKey.F7),
            (DesktopApp.CodeFlow, KeyboardKey.H) => new(KeyboardKey.F7, Control),
            (DesktopApp.CodeFlow, KeyboardKey.L) => new(KeyboardKey.F8, Control),
            (DesktopApp.CodeFlow, KeyboardKey.B) => new(KeyboardKey.F11, Control),
            (DesktopApp.CodeFlow, KeyboardKey.N) => new(KeyboardKey.F12, Control),
            (DesktopApp.CodeFlow, KeyboardKey.C) => new(KeyboardKey.C, Alt),
            (DesktopApp.CodeFlow, KeyboardKey.G) => new(KeyboardKey.G, Control),
            (DesktopApp.CodeFlow, KeyboardKey.T or KeyboardKey.O) => new(key, AltShift),
            (DesktopApp.CodeFlow, KeyboardKey.V) => new(KeyboardKey.D, AltShift),
            (DesktopApp.CodeFlow, KeyboardKey.U) => new(KeyboardKey.F5),
            _ => null,
        };

        return chord is { } single ? new KeyboardCommand.AppShortcut(handle, single) : null;
    }

}
