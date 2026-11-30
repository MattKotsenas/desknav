namespace Desknav.ControlPlane;

internal enum KeyboardKey
{
    Other,
    CapsLock,
    Escape,
    Space,
    F,
    H,
    L,
    X,
}

internal readonly record struct ForegroundWindow(nint Handle, bool IsTerminal);

internal readonly record struct KeyboardDecision(bool Swallow, KeyboardCommand? Command = null);

internal abstract record KeyboardCommand
{
    internal sealed record FocusLeft : KeyboardCommand;
    internal sealed record TerminalPrefix(nint Window, char Key) : KeyboardCommand;
    internal sealed record OpenHints(TargetDiscoveryRequestId RequestId) : KeyboardCommand;
    internal sealed record CloseHints(TargetDiscoveryRequestId RequestId) : KeyboardCommand;
    internal sealed record PointAtHint(TargetDiscoveryRequestId RequestId, PhysicalPoint Point) : KeyboardCommand;
}

// One input thread owns mode and key lifetimes. The returned commands are
// carried out after this method returns, not as part of the transition.
internal sealed class KeyboardInput
{
    private readonly Dictionary<int, bool> _held = new();
    private Mode _mode;
    private ForegroundWindow _entryWindow;
    private TargetDiscoveryRequestId? _hintRound;
    private string _hintPrefix = string.Empty;

    public KeyboardDecision Handle(
        KeyboardKey key,
        bool down,
        ForegroundWindow foreground = default,
        int? physicalKey = null,
        char label = default,
        TargetMap? confirmedHints = null)
    {
        var identity = physicalKey ?? (int)key;
        if (!down)
            return new KeyboardDecision(_held.Remove(identity, out var swallowed) && swallowed);

        if (_held.TryGetValue(identity, out var alreadySwallowed))
            return new KeyboardDecision(alreadySwallowed);

        var decision = Press(key, foreground, label, confirmedHints);
        _held.Add(identity, decision.Swallow);
        return decision;
    }

    private KeyboardDecision Press(
        KeyboardKey key, ForegroundWindow foreground, char label, TargetMap? confirmedHints)
    {
        switch (_mode, key)
        {
            case (Mode.Typing, KeyboardKey.CapsLock):
                _entryWindow = foreground;
                _mode = Mode.Window;
                break;
            case (Mode.Typing, _):
                return default;
            case (Mode.Hints, KeyboardKey.Escape) when _hintRound is { } closing:
                return Finish(new KeyboardCommand.CloseHints(closing));
            case (_, KeyboardKey.Escape):
                return Finish();
            case (Mode.Window, KeyboardKey.F):
                _mode = Mode.Focus;
                break;
            case (Mode.Window, KeyboardKey.Space):
                _mode = Mode.PointerPrefix;
                break;
            case (Mode.PointerPrefix, KeyboardKey.F):
                _mode = Mode.Hints;
                var opening = TargetDiscoveryRequestId.New();
                _hintRound = opening;
                return new KeyboardDecision(true, new KeyboardCommand.OpenHints(opening));
            case (Mode.Hints, _):
                return SelectHint(label, confirmedHints);
            case (Mode.Focus, KeyboardKey.H):
                return Finish(new KeyboardCommand.FocusLeft());
            case (Mode.Window, KeyboardKey.L)
                when _entryWindow is { IsTerminal: true, Handle: not 0 }:
                return Finish(new KeyboardCommand.TerminalPrefix(_entryWindow.Handle, 'l'));
        }

        return new KeyboardDecision(true);
    }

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
            return Finish(new KeyboardCommand.PointAtHint(confirmedHints.RequestId, point));
        }

        return new KeyboardDecision(true);
    }

    private KeyboardDecision Finish(KeyboardCommand? command = null)
    {
        _mode = Mode.Typing;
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
        PointerPrefix,
        Hints,
    }
}
