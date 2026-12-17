using System.Collections.Immutable;

namespace Desknav.ControlPlane;

internal enum KeyboardKey
{
    Other = 0,
    Tab = 0x09,
    CapsLock = 0x14,
    Escape = 0x1B,
    Space = 0x20,
    PageUp = 0x21,
    PageDown = 0x22,
    Left = 0x25,
    Up = 0x26,
    Right = 0x27,
    Down = 0x28,
    Zero = '0', One = '1', Two = '2', Three = '3', Four = '4',
    Five = '5', Six = '6', Seven = '7', Eight = '8', Nine = '9',
    A = 'A', B = 'B', C = 'C', D = 'D', E = 'E', F = 'F', G = 'G', H = 'H', I = 'I',
    J = 'J', K = 'K', L = 'L', M = 'M', N = 'N', O = 'O', P = 'P',
    Q = 'Q', R = 'R', S = 'S', T = 'T', U = 'U', V = 'V', W = 'W', X = 'X', Y = 'Y', Z = 'Z',
    LeftWin = 0x5B,
    RightWin = 0x5C,
    F5 = 0x74, F7 = 0x76, F8 = 0x77, F11 = 0x7A, F12 = 0x7B,
    LeftShift = 0xA0,
    RightShift = 0xA1,
    LeftControl = 0xA2,
    RightControl = 0xA3,
    LeftAlt = 0xA4,
    RightAlt = 0xA5,
    Semicolon = 0xBA,
    Comma = 0xBC,
    Minus = 0xBD,
    Period = 0xBE,
    Slash = 0xBF,
    OpenBracket = 0xDB,
    Backslash = 0xDC,
    CloseBracket = 0xDD,
    Apostrophe = 0xDE,
}

internal enum DesktopApp { Other, Edge, Teams, CodeFlow, Rex }
internal enum DesktopSound { Hiyo, Horns }

[Flags]
internal enum ShortcutModifiers { None = 0, Control = 1, Alt = 2, Shift = 4 }

internal readonly record struct ShortcutChord(KeyboardKey Key, ShortcutModifiers Modifiers = ShortcutModifiers.None);

internal readonly record struct ForegroundWindow(nint Handle, DesktopApp App);

internal readonly record struct KeyboardDecision(bool Swallow, KeyboardCommand? Command = null);

[Flags]
internal enum PointerControl
{
    None = 0,
    Left = 1, Down = 2, Up = 4, Right = 8,
    WheelUp = 16, WheelDown = 32, WheelLeft = 64, WheelRight = 128,
    Slow = 256, Fine = 512,
    LeftButton = 1024, RightButton = 2048,
    Movement = Left | Down | Up | Right,
    Wheel = WheelUp | WheelDown | WheelLeft | WheelRight,
}

internal abstract record KeyboardCommand
{
    internal sealed record Scroll(PointerControl Direction) : KeyboardCommand;
    internal sealed record Click(bool Right) : KeyboardCommand;
    internal sealed record JoinTeamsCall(nint EntryWindow) : KeyboardCommand;
    internal sealed record LeaveTeamsCall : KeyboardCommand;
    internal sealed record ReacquireWindows : KeyboardCommand;
    internal sealed record PlaySound(DesktopSound Sound) : KeyboardCommand;
    internal sealed record OpenKeymap : KeyboardCommand;
    internal sealed record Komorebi(string Verb, string? Argument = null, string? Option = null) : KeyboardCommand;
    internal sealed record RexAction(nint Window, string Action) : KeyboardCommand;
    internal sealed record AppShortcut(nint Window, ShortcutChord First, params ImmutableArray<ShortcutChord> Remaining) : KeyboardCommand;
    internal sealed record OpenHints(TargetDiscoveryRequestId RequestId) : KeyboardCommand;
    internal sealed record CloseHints(TargetDiscoveryRequestId RequestId) : KeyboardCommand;
    internal sealed record PointAtHint(TargetDiscoveryRequestId RequestId, PhysicalPoint Point) : KeyboardCommand;
}

// One input thread owns mode and key lifetimes. The returned commands are
// carried out after this method returns, not as part of the transition.
internal sealed class KeyboardInput
{
    private readonly Dictionary<int, (KeyboardKey Key, bool Swallow)> _held = new();
    private readonly Dictionary<int, PointerControl> _pointerKeys = new();
    private Mode _mode;

    public bool IsActive => _mode != Mode.Typing;

    internal bool InWindowMode => _mode is not (Mode.Typing or Mode.Pointer or Mode.Hints);

    internal bool InPointerMode => _mode is Mode.Pointer or Mode.Hints;

    internal PointerControl PointerHeld { get; private set; }
    private bool _sticky;
    private ForegroundWindow _entryWindow;
    private TargetDiscoveryRequestId? _hintRound;
    private string _hintPrefix = string.Empty;

    public KeyboardDecision Handle(
        KeyboardKey key,
        bool down,
        Func<ForegroundWindow>? readForeground = null,
        int? physicalKey = null,
        char label = default,
        TargetMap? confirmedHints = null)
    {
        var identity = physicalKey ?? (int)key;
        if (!down)
        {
            if (!_held.Remove(identity, out var released))
                return default;
            if (!_pointerKeys.Remove(identity, out var control))
                return new KeyboardDecision(released.Swallow);

            PointerHeld = PointerControl.None;
            foreach (var held in _pointerKeys.Values)
                PointerHeld |= held;

            return control switch
            {
                PointerControl.LeftButton => new KeyboardDecision(true, new KeyboardCommand.Click(Right: false)),
                PointerControl.RightButton => new KeyboardDecision(true, new KeyboardCommand.Click(Right: true)),
                _ => new KeyboardDecision(true),
            };
        }

        if (_held.TryGetValue(identity, out var alreadyHeld))
            return new KeyboardDecision(alreadyHeld.Swallow);

        var decision = Press(key, identity, readForeground, label, confirmedHints);
        _held.Add(identity, (key, decision.Swallow));
        return decision;
    }

    private KeyboardDecision Press(
        KeyboardKey key, int identity, Func<ForegroundWindow>? readForeground, char label, TargetMap? confirmedHints)
    {
        if (_mode == Mode.Typing)
        {
            if (key != KeyboardKey.CapsLock)
                return default;

            _entryWindow = readForeground?.Invoke() ?? default;
            _mode = Mode.Window;
            return new KeyboardDecision(true);
        }

        if (IsModifier(key))
            return default;

        if (key == KeyboardKey.Escape)
            return Finish(_hintRound is { } round ? new KeyboardCommand.CloseHints(round) : null);

        if (_mode == Mode.Hints)
            return SelectHint(label, confirmedHints);

        if (_mode == Mode.Pointer)
            return PressPointer(key, identity);

        if (key == KeyboardKey.CapsLock)
        {
            if (_mode == Mode.Window)
                _sticky = !_sticky;
            else if (_sticky)
                return Finish();

            return new KeyboardDecision(true);
        }

        var next = key switch
        {
            KeyboardKey.A => Mode.Admin,
            KeyboardKey.D => Mode.Move,
            KeyboardKey.E => Mode.Resize,
            KeyboardKey.F => Mode.Focus,
            KeyboardKey.S => Mode.Stack,
            KeyboardKey.W => Mode.Workspace,
            KeyboardKey.Space => Mode.Pointer,
            _ => _mode,
        };
        if (next != _mode)
        {
            _mode = next;
            return new KeyboardDecision(true);
        }

        // The root and the sticky sub-modes expose the common bindings.
        if (_mode == Mode.Window || _sticky)
        {
            if (key == KeyboardKey.Tab)
                return CompleteWindowCommand(new KeyboardCommand.Komorebi("focus-last-workspace"));
            if (key == KeyboardKey.Slash)
                return CompleteWindowCommand(new KeyboardCommand.OpenKeymap());
            if (key is KeyboardKey.Left or KeyboardKey.Down or KeyboardKey.Up or KeyboardKey.Right)
            {
                if (!_sticky)
                    Finish();
                return default;
            }
        }

        if (_mode == Mode.Admin)
        {
            if (key == KeyboardKey.J)
                return CompleteWindowCommand(new KeyboardCommand.JoinTeamsCall(_entryWindow.Handle));
            if (key == KeyboardKey.R)
                return CompleteWindowCommand(new KeyboardCommand.ReacquireWindows());
            if (key == KeyboardKey.H)
                return CompleteWindowCommand(new KeyboardCommand.PlaySound(DesktopSound.Hiyo));
            if (key == KeyboardKey.O)
                return CompleteWindowCommand(new KeyboardCommand.PlaySound(DesktopSound.Horns));
        }

        if (KomorebiBinding(key) is { } command)
            return CompleteWindowCommand(command);

        if (_mode == Mode.Window && AppKeyboardBindings.Find(_entryWindow, key) is { } binding)
            return binding is KeyboardCommand.RexAction { Action: "session.switch" or "client.tab.switch" }
                ? Finish(binding)
                : CompleteWindowCommand(binding);

        return new KeyboardDecision(true);
    }

    private KeyboardDecision PressPointer(KeyboardKey key, int identity)
    {
        if (key == KeyboardKey.CapsLock)
            return Finish();

        var button = key is KeyboardKey.Semicolon or KeyboardKey.Apostrophe;
        var shift = false;
        foreach (var held in _held.Values)
        {
            if (held.Key is KeyboardKey.LeftAlt or KeyboardKey.RightAlt or KeyboardKey.LeftWin or KeyboardKey.RightWin
                or KeyboardKey.RightControl || (!button && held.Key == KeyboardKey.LeftControl))
            {
                return default;
            }

            shift |= held.Key is KeyboardKey.LeftShift or KeyboardKey.RightShift;
        }

        if (key == KeyboardKey.F && !shift)
        {
            StopPointer();
            _mode = Mode.Hints;
            var opening = TargetDiscoveryRequestId.New();
            _hintRound = opening;
            return new KeyboardDecision(true, new KeyboardCommand.OpenHints(opening));
        }

        if (button && shift)
            return default;

        var control = key switch
        {
            KeyboardKey.H => PointerControl.Left,
            KeyboardKey.J => PointerControl.Down,
            KeyboardKey.K => PointerControl.Up,
            KeyboardKey.L => PointerControl.Right,
            KeyboardKey.D => PointerControl.Slow,
            KeyboardKey.S => PointerControl.Fine,
            KeyboardKey.Comma => PointerControl.WheelUp,
            KeyboardKey.M => PointerControl.WheelDown,
            KeyboardKey.U => PointerControl.WheelLeft,
            KeyboardKey.O => PointerControl.WheelRight,
            KeyboardKey.Semicolon => PointerControl.LeftButton,
            KeyboardKey.Apostrophe => PointerControl.RightButton,
            _ => PointerControl.None,
        };
        if (control == PointerControl.None)
            return new KeyboardDecision(true);

        _pointerKeys.Add(identity, control);
        PointerHeld |= control;
        return new KeyboardDecision(true, (control & PointerControl.Wheel) != 0
            ? new KeyboardCommand.Scroll(control)
            : null);
    }

    private void StopPointer()
    {
        _pointerKeys.Clear();
        PointerHeld = PointerControl.None;
    }

    private KeyboardDecision CompleteWindowCommand(KeyboardCommand command) =>
        _sticky ? new KeyboardDecision(true, command) : Finish(command);

    private KeyboardCommand.Komorebi? KomorebiBinding(KeyboardKey key)
    {
        var direction = key switch
        {
            KeyboardKey.H => "left",
            KeyboardKey.J => "down",
            KeyboardKey.K => "up",
            KeyboardKey.L => "right",
            _ => null,
        };
        if (direction is not null && _mode is Mode.Focus or Mode.Move or Mode.Stack)
        {
            var verb = _mode switch
            {
                Mode.Focus => "focus",
                Mode.Move => "move",
                _ => "stack",
            };
            return new KeyboardCommand.Komorebi(verb, direction);
        }

        if (key is >= KeyboardKey.One and <= KeyboardKey.Eight && _mode is Mode.Workspace or Mode.Move)
        {
            var index = ((int)key - (int)KeyboardKey.One).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new KeyboardCommand.Komorebi(
                _mode == Mode.Workspace ? "focus-workspaces" : "move-to-workspace", index);
        }

        return (_mode, key) switch
        {
            (Mode.Focus, KeyboardKey.G) => new("cycle-focus", "next"),
            (Mode.Move, KeyboardKey.Q) => new("promote"),
            (Mode.Move, KeyboardKey.T) => new("toggle-float"),
            (Mode.Move, KeyboardKey.M) => new("toggle-monocle"),
            (Mode.Stack, KeyboardKey.N) => new("cycle-stack", "next"),
            (Mode.Stack, KeyboardKey.P) => new("cycle-stack", "previous"),
            (Mode.Stack, KeyboardKey.U) => new("unstack"),
            (Mode.Resize, KeyboardKey.H) => new("resize-axis", "horizontal", "decrease"),
            (Mode.Resize, KeyboardKey.J) => new("resize-axis", "vertical", "decrease"),
            (Mode.Resize, KeyboardKey.K) => new("resize-axis", "vertical", "increase"),
            (Mode.Resize, KeyboardKey.L) => new("resize-axis", "horizontal", "increase"),
            (Mode.Admin, KeyboardKey.M) => new("manage"),
            (Mode.Admin, KeyboardKey.P) => new("toggle-pause"),
            (Mode.Admin, KeyboardKey.X) => new("flip-layout", "horizontal"),
            (Mode.Admin, KeyboardKey.Y) => new("flip-layout", "vertical"),
            _ => null,
        };
    }

    private static bool IsModifier(KeyboardKey key) => key is
        KeyboardKey.LeftShift or KeyboardKey.RightShift or KeyboardKey.LeftControl or KeyboardKey.RightControl
        or KeyboardKey.LeftAlt or KeyboardKey.RightAlt or KeyboardKey.LeftWin or KeyboardKey.RightWin;

    private KeyboardDecision SelectHint(char label, TargetMap? confirmedHints)
    {
        if (confirmedHints is null || confirmedHints.RequestId != _hintRound
            || !TargetLabel.Alphabet.Contains(label, StringComparison.Ordinal))
        {
            return new KeyboardDecision(true);
        }

        var prefix = _hintPrefix + label;
        _hintPrefix = string.Empty;
        foreach (var target in confirmedHints.Targets)
        {
            var candidate = target.Label.Value;
            if (!candidate.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            if (candidate.Length != prefix.Length)
            {
                // TargetMap guarantees that no complete label prefixes another.
                _hintPrefix = prefix;
                break;
            }

            var bounds = target.Target.Bounds;
            var point = new PhysicalPoint(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            _mode = Mode.Pointer;
            _hintRound = default;
            _hintPrefix = string.Empty;
            return new KeyboardDecision(true, new KeyboardCommand.PointAtHint(confirmedHints.RequestId, point));
        }

        return new KeyboardDecision(true);
    }

    private KeyboardDecision Finish(KeyboardCommand? command = null)
    {
        if (_mode == Mode.Pointer)
            StopPointer();
        _mode = Mode.Typing;
        _sticky = false;
        _entryWindow = default;
        _hintRound = default;
        _hintPrefix = string.Empty;
        return new KeyboardDecision(true, command);
    }

    private enum Mode
    {
        Typing,
        Window,
        Focus,
        Move,
        Stack,
        Resize,
        Workspace,
        Admin,
        Pointer,
        Hints,
    }
}
