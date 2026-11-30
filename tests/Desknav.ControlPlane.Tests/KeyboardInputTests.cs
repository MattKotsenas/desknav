using Desknav.ControlPlane;

namespace Desknav.ControlPlane.Tests;

public sealed class KeyboardInputTests
{
    [Fact]
    public async Task OneShotReturnsToTypingBeforeTheWindowCommandFinishes()
    {
        var keyboard = new KeyboardInput();

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.F).Swallow);
        var decision = keyboard.Handle(KeyboardKey.H, down: true);
        Assert.True(decision.Swallow);
        var command = Assert.IsType<KeyboardCommand.Komorebi>(decision.Command);
        Assert.Equal(new KeyboardCommand.Komorebi("focus", "left"), command);

        var effect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stillRunning = KeyboardCommandDispatch.Run(
            command, () => 1, _ => effect.Task, UnexpectedPrefix);
        Assert.False(stillRunning.IsCompleted);

        Assert.False(Tap(keyboard, KeyboardKey.X).Swallow);
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.H, down: true));
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.H, down: false));
        Assert.False(Tap(keyboard, KeyboardKey.H).Swallow);
        effect.SetResult();
        await stillRunning;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalBindingUsesEntryContextButOutputRequiresTheOriginalWindow(bool moveBeforeKey)
    {
        var terminal = new ForegroundWindow(1, DesktopApp.Terminal);
        // Before L, change both window and app. After L, another Terminal
        // window must still not receive a prefix intended for the first.
        var destination = new ForegroundWindow(2, moveBeforeKey ? DesktopApp.Other : DesktopApp.Terminal);
        var foreground = terminal;
        var keyboard = new KeyboardInput();
        var injected = new List<KeyboardKey>();

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, foreground).Swallow);
        if (moveBeforeKey)
            foreground = destination;

        var decision = Tap(keyboard, KeyboardKey.L, foreground);
        Assert.True(decision.Swallow);
        var command = Assert.IsType<KeyboardCommand.AppShortcut>(decision.Command);
        Assert.Equal(terminal.Handle, command.Window);
        if (!moveBeforeKey)
            foreground = destination;

        await KeyboardCommandDispatch.Run(command, () => foreground.Handle, UnexpectedFocus, Send);
        Assert.Empty(injected);
        Assert.False(Tap(keyboard, KeyboardKey.X).Swallow);

        foreground = terminal;
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, foreground).Swallow);
        var fresh = Assert.IsType<KeyboardCommand.AppShortcut>(
            Tap(keyboard, KeyboardKey.L, foreground).Command);
        await KeyboardCommandDispatch.Run(fresh, () => foreground.Handle, UnexpectedFocus, Send);
        Assert.Equal([KeyboardKey.L], injected);

        Task Send(KeyboardCommand.AppShortcut shortcut)
        {
            injected.Add(shortcut.Second!.Value.Key);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void EscapeRestoresTypingWithoutReleasingKeysDesknavNeverForwarded()
    {
        var keyboard = new KeyboardInput();

        Assert.False(keyboard.Handle(KeyboardKey.X, down: true).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.False(keyboard.Handle(KeyboardKey.X, down: true).Swallow);
        Assert.False(keyboard.Handle(KeyboardKey.X, down: false).Swallow);
        Assert.True(keyboard.Handle(KeyboardKey.F, down: true).Swallow);
        Assert.True(keyboard.Handle(KeyboardKey.Escape, down: true).Swallow);

        Assert.False(Tap(keyboard, KeyboardKey.X).Swallow);
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.F, down: false));
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.Escape, down: false));
        Assert.False(Tap(keyboard, KeyboardKey.F).Swallow);
    }

    [Fact]
    public void StickySubModeKeepsCapturingAcrossCommandsAndClosesWithCaps()
    {
        var keyboard = new KeyboardInput();

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.F).Swallow);
        Assert.Equal(new KeyboardCommand.Komorebi("focus", "left"), Tap(keyboard, KeyboardKey.H).Command);
        Assert.Equal(new KeyboardCommand.Komorebi("focus", "down"), Tap(keyboard, KeyboardKey.J).Command);
        Assert.True(Tap(keyboard, KeyboardKey.D).Swallow);
        Assert.Equal(new KeyboardCommand.Komorebi("move", "up"), Tap(keyboard, KeyboardKey.K).Command);

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.False(Tap(keyboard, KeyboardKey.X).Swallow);
    }

    [Fact]
    public void StickyTopLevelCapsReturnsToOneShotAndModifierPressesPassThrough()
    {
        var keyboard = new KeyboardInput();
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.False(Tap(keyboard, KeyboardKey.LeftAlt).Swallow);
        Assert.False(Tap(keyboard, KeyboardKey.Left).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.Equal(new KeyboardCommand.Komorebi("focus-last-workspace"), Tap(keyboard, KeyboardKey.Tab).Command);
        Assert.False(Tap(keyboard, KeyboardKey.X).Swallow);
    }

    [Theory]
    [InlineData((int)KeyboardKey.F, (int)KeyboardKey.G, "cycle-focus", "next", null)]
    [InlineData((int)KeyboardKey.D, (int)KeyboardKey.Eight, "move-to-workspace", "7", null)]
    [InlineData((int)KeyboardKey.S, (int)KeyboardKey.P, "cycle-stack", "previous", null)]
    [InlineData((int)KeyboardKey.E, (int)KeyboardKey.J, "resize-axis", "vertical", "decrease")]
    [InlineData((int)KeyboardKey.W, (int)KeyboardKey.One, "focus-workspaces", "0", null)]
    [InlineData((int)KeyboardKey.A, (int)KeyboardKey.M, "manage", null, null)]
    public void ExistingWindowCommandsAreOneShots(
        int mode, int key, string verb, string? argument, string? option)
    {
        var keyboard = new KeyboardInput();
        Assert.False(Tap(keyboard, (KeyboardKey)key).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, (KeyboardKey)mode).Swallow);
        Assert.Equal(
            new KeyboardDecision(true, new KeyboardCommand.Komorebi(verb, argument, option)),
            Tap(keyboard, (KeyboardKey)key));
        Assert.False(Tap(keyboard, KeyboardKey.X).Swallow);
    }

    [Theory]
    [InlineData(0x48)] // h: psmux pane left
    [InlineData(0x31)] // 1: psmux select window
    [InlineData(0xDC)] // backslash: psmux split
    public void TerminalPrefixForwardsTheExistingKeyInOneShotAndStickyMode(int virtualKey)
    {
        var terminal = new ForegroundWindow(1, DesktopApp.Terminal);
        var keyboard = new KeyboardInput();
        var key = (KeyboardKey)virtualKey;

        Assert.False(Tap(keyboard, key).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, terminal).Swallow);
        Assert.Equal(new KeyboardCommand.AppShortcut(terminal.Handle, new(KeyboardKey.B, ShortcutModifiers.Control), new(key)), Tap(keyboard, key).Command);
        Assert.False(Tap(keyboard, key).Swallow);

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, terminal).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, terminal).Swallow);
        Assert.Equal(new KeyboardCommand.AppShortcut(terminal.Handle, new(KeyboardKey.B, ShortcutModifiers.Control), new(key)), Tap(keyboard, key).Command);
        Assert.Equal(new KeyboardCommand.AppShortcut(terminal.Handle, new(KeyboardKey.B, ShortcutModifiers.Control), new(key)), Tap(keyboard, key).Command);
        Assert.True(Tap(keyboard, KeyboardKey.Escape).Swallow);
        Assert.False(Tap(keyboard, key).Swallow);
    }

    [Theory]
    [InlineData((int)KeyboardKey.Escape)]
    [InlineData((int)KeyboardKey.CapsLock)]
    [InlineData((int)KeyboardKey.F)]
    public void LeavingPointerModeStopsHeldMovementAndDoesNotRestartItOnRepeat(int exitKey)
    {
        var exit = (KeyboardKey)exitKey;
        var keyboard = new KeyboardInput();
        EnterPointer(keyboard);
        Assert.True(keyboard.Handle(KeyboardKey.H, down: true).Swallow);
        Assert.Equal(PointerControl.Left, keyboard.PointerHeld);

        Assert.True(Tap(keyboard, exit).Swallow);
        Assert.Equal(PointerControl.None, keyboard.PointerHeld);
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.H, down: true));
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.H, down: false));
        Assert.Equal(PointerControl.None, keyboard.PointerHeld);
    }

    [Fact]
    public void PointerKeepsOtherDirectionsAndSpeedWhenOneKeyIsReleased()
    {
        var keyboard = new KeyboardInput();
        EnterPointer(keyboard);
        Assert.True(keyboard.Handle(KeyboardKey.S, down: true).Swallow);
        Assert.True(keyboard.Handle(KeyboardKey.L, down: true).Swallow);
        Assert.True(keyboard.Handle(KeyboardKey.K, down: true).Swallow);
        Assert.Equal(PointerControl.Fine | PointerControl.Right | PointerControl.Up, keyboard.PointerHeld);

        Assert.True(keyboard.Handle(KeyboardKey.L, down: false).Swallow);
        Assert.Equal(PointerControl.Fine | PointerControl.Up, keyboard.PointerHeld);
        Assert.True(keyboard.Handle(KeyboardKey.K, down: false).Swallow);
        Assert.Equal(PointerControl.Fine, keyboard.PointerHeld);
        Assert.True(keyboard.Handle(KeyboardKey.S, down: false).Swallow);
        Assert.Equal(PointerControl.None, keyboard.PointerHeld);
        Assert.True(keyboard.Handle(KeyboardKey.H, down: true).Swallow);
        Assert.Equal(PointerControl.Left, keyboard.PointerHeld);
    }

    [Fact]
    public void PointerWheelStartsOncePerPressAndAButtonTapsOnlyOnRelease()
    {
        var keyboard = new KeyboardInput();
        EnterPointer(keyboard);
        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.Scroll(PointerControl.WheelLeft)),
            keyboard.Handle(KeyboardKey.U, down: true));
        Assert.Equal(PointerControl.WheelLeft, keyboard.PointerHeld);
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.U, down: true));
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.U, down: false));
        Assert.Equal(PointerControl.None, keyboard.PointerHeld);

        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.Semicolon, down: true));
        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.Click(Right: false)),
            keyboard.Handle(KeyboardKey.Semicolon, down: false));

        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.Apostrophe, down: true));
        Assert.True(Tap(keyboard, KeyboardKey.Escape).Swallow);
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.Apostrophe, down: false));
    }

    [Fact]
    public void PointerDoesNotCaptureAControlChordOrReinterpretItWhenControlIsReleased()
    {
        var keyboard = new KeyboardInput();
        EnterPointer(keyboard);
        Assert.False(keyboard.Handle(KeyboardKey.LeftControl, down: true).Swallow);
        Assert.False(keyboard.Handle(KeyboardKey.L, down: true).Swallow);
        Assert.False(keyboard.Handle(KeyboardKey.LeftControl, down: false).Swallow);
        Assert.False(keyboard.Handle(KeyboardKey.L, down: true).Swallow);
        Assert.False(keyboard.Handle(KeyboardKey.L, down: false).Swallow);
        Assert.Equal(PointerControl.None, keyboard.PointerHeld);
        Assert.True(keyboard.Handle(KeyboardKey.L, down: true).Swallow);
        Assert.Equal(PointerControl.Right, keyboard.PointerHeld);
    }

    private static void EnterPointer(KeyboardInput keyboard)
    {
        Assert.False(Tap(keyboard, KeyboardKey.H).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.Space).Swallow);
        Assert.Equal(PointerControl.None, keyboard.PointerHeld);
    }

    [Theory]
    [InlineData((int)DesktopApp.Edge, (int)KeyboardKey.OpenBracket, (int)KeyboardKey.OpenBracket, 1)]
    [InlineData((int)DesktopApp.Edge, (int)KeyboardKey.T, (int)KeyboardKey.T, 1)]
    [InlineData((int)DesktopApp.Teams, (int)KeyboardKey.C, (int)KeyboardKey.O, 5)]
    [InlineData((int)DesktopApp.Teams, (int)KeyboardKey.J, (int)KeyboardKey.PageDown, 2)]
    [InlineData((int)DesktopApp.Teams, (int)KeyboardKey.Eight, (int)KeyboardKey.Eight, 1)]
    [InlineData((int)DesktopApp.CodeFlow, (int)KeyboardKey.L, (int)KeyboardKey.F8, 1)]
    [InlineData((int)DesktopApp.CodeFlow, (int)KeyboardKey.T, (int)KeyboardKey.T, 6)]
    public void AppShortcutsUseEntryContextAndKeepStickyLifetime(int app, int trigger, int key, int modifiers)
    {
        var keyboard = new KeyboardInput();
        var entry = new ForegroundWindow(1, (DesktopApp)app);
        var later = new ForegroundWindow(2, DesktopApp.Other);
        var binding = (KeyboardKey)trigger;
        var expected = new KeyboardCommand.AppShortcut(
            entry.Handle, new ShortcutChord((KeyboardKey)key, (ShortcutModifiers)modifiers));

        Assert.False(Tap(keyboard, binding, later).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, entry).Swallow);
        Assert.Equal(expected, Tap(keyboard, binding, later).Command);
        Assert.False(Tap(keyboard, binding, later).Swallow);

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, entry).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, later).Swallow);
        Assert.Equal(expected, Tap(keyboard, binding, later).Command);
        Assert.Equal(expected, Tap(keyboard, binding, later).Command);
        Assert.True(Tap(keyboard, KeyboardKey.Escape, later).Swallow);
        Assert.False(Tap(keyboard, binding, later).Swallow);
    }

    [Fact]
    public void CodeFlowReviewFocusesTheTreeMarksTheFileAndReturnsToTheDiff()
    {
        var keyboard = new KeyboardInput();
        var app = new ForegroundWindow(1, DesktopApp.CodeFlow);
        Assert.False(Tap(keyboard, KeyboardKey.R, app).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, app).Swallow);
        const ShortcutModifiers AltShift = ShortcutModifiers.Alt | ShortcutModifiers.Shift;

        Assert.Equal(new KeyboardCommand.AppShortcut(app.Handle, new(KeyboardKey.T, AltShift),
            new(KeyboardKey.Space), new(KeyboardKey.D, AltShift)),
            Tap(keyboard, KeyboardKey.R, app).Command);
        Assert.False(Tap(keyboard, KeyboardKey.X, app).Swallow);
    }

    private static KeyboardDecision Tap(
        KeyboardInput keyboard,
        KeyboardKey key,
        ForegroundWindow foreground = default)
    {
        var press = keyboard.Handle(key, down: true, () => foreground);
        Assert.Equal(new KeyboardDecision(press.Swallow), keyboard.Handle(key, down: false));
        return press;
    }

    private static Task UnexpectedFocus(KeyboardCommand.Komorebi _) => throw new InvalidOperationException("Unexpected focus command.");
    private static Task UnexpectedPrefix(KeyboardCommand.AppShortcut shortcut) => throw new InvalidOperationException($"Unexpected app shortcut: {shortcut}.");
}
