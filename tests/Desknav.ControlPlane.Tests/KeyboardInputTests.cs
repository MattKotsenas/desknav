using Desknav.ControlPlane;

namespace Desknav.ControlPlane.Tests;

public sealed class KeyboardInputTests
{
    [Theory]
    [InlineData((int)KeyboardKey.Escape)]
    [InlineData((int)KeyboardKey.CapsLock)]
    public void PointerCueTracksModeEvenWithoutHeldControls(int exit)
    {
        var keyboard = new KeyboardInput();

        Assert.False(keyboard.InPointerMode);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.False(keyboard.InPointerMode);
        Assert.True(Tap(keyboard, KeyboardKey.Space).Swallow);
        Assert.True(keyboard.InPointerMode);
        Assert.Equal(PointerControl.None, keyboard.PointerHeld);

        Assert.True(Tap(keyboard, (KeyboardKey)exit).Swallow);
        Assert.False(keyboard.InPointerMode);
    }

    [Fact]
    public void PointerCueStaysActiveThroughHintModeAndHintSelection()
    {
        var keyboard = new KeyboardInput();
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.Space).Swallow);
        Assert.True(keyboard.InPointerMode);

        var open = Assert.IsType<KeyboardCommand.OpenHints>(Tap(keyboard, KeyboardKey.F).Command);
        Assert.True(keyboard.InPointerMode);

        var map = new TargetMap(open.RequestId,
        [
            new LabeledTarget(TargetLabel.From("a"), new DesktopTarget(TargetId.New(), new PhysicalRect(10, 20, 40, 20))),
        ]);
        var selected = keyboard.Handle(KeyboardKey.A, down: true, label: 'a', confirmedHints: map);
        Assert.IsType<KeyboardCommand.PointAtHint>(selected.Command);
        Assert.True(keyboard.Handle(KeyboardKey.A, down: false).Swallow);
        Assert.True(keyboard.InPointerMode);

        Assert.True(keyboard.Handle(KeyboardKey.H, down: true).Swallow);
        Assert.Equal(PointerControl.Left, keyboard.PointerHeld);
        Assert.True(keyboard.Handle(KeyboardKey.H, down: false).Swallow);

        Assert.True(Tap(keyboard, KeyboardKey.Escape).Swallow);
        Assert.False(keyboard.InPointerMode);
    }


    [Fact]
    public void FinishingOneShotRestoresTypingButStillSwallowsRepeatAndRelease()
    {
        var keyboard = new KeyboardInput();

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.F).Swallow);
        var decision = keyboard.Handle(KeyboardKey.H, down: true);
        Assert.True(decision.Swallow);
        var command = Assert.IsType<KeyboardCommand.Komorebi>(decision.Command);
        Assert.Equal(new KeyboardCommand.Komorebi("focus", "left"), command);

        Assert.False(Tap(keyboard, KeyboardKey.X).Swallow);
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.H, down: true));
        Assert.Equal(new KeyboardDecision(true), keyboard.Handle(KeyboardKey.H, down: false));
        Assert.False(Tap(keyboard, KeyboardKey.H).Swallow);
    }

    [Fact]
    public void AppBindingUsesTheWindowCapturedAtEntry()
    {
        var codeFlow = new ForegroundWindow(1, DesktopApp.CodeFlow);
        var destination = new ForegroundWindow(2, DesktopApp.Other);
        var keyboard = new KeyboardInput();

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, codeFlow).Swallow);
        var decision = Tap(keyboard, KeyboardKey.L, destination);
        Assert.True(decision.Swallow);
        AssertShortcut(new KeyboardCommand.AppShortcut(codeFlow.Handle,
            new(KeyboardKey.F8, ShortcutModifiers.Control)), decision);
        Assert.False(Tap(keyboard, KeyboardKey.X).Swallow);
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
    [InlineData(0x42, "client.tab.previous")]
    [InlineData(0x4E, "client.tab.next")]
    [InlineData(0x43, "client.tab.new")]
    [InlineData(0x48, "pane.focus.left")]
    [InlineData(0x4A, "pane.focus.down")]
    [InlineData(0x4B, "pane.focus.up")]
    [InlineData(0x4C, "pane.focus.right")]
    [InlineData(0xBD, "pane.split.down")]
    [InlineData(0xDC, "pane.split.right")]
    [InlineData(0x54, "session.switch")]
    [InlineData(0x56, "client.tab.switch")]
    [InlineData(0x58, "pane.close")]
    [InlineData(0x5A, "pane.zoom")]
    public void RexUsesSemanticNavigationWithoutSendingAKey(int virtualKey, string action)
    {
        var rex = new ForegroundWindow(1, DesktopApp.Rex);
        var keyboard = new KeyboardInput();
        var key = (KeyboardKey)virtualKey;

        Assert.False(Tap(keyboard, key).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, rex).Swallow);
        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.RexAction(rex.Handle, action)), Tap(keyboard, key));
        Assert.False(Tap(keyboard, key).Swallow);
    }

    [Theory]
    [InlineData(0x54, "session.switch")]
    [InlineData(0x56, "client.tab.switch")]
    public void OpeningARexPickerReturnsToTypingEvenInStickyMode(int virtualKey, string action)
    {
        var rex = new ForegroundWindow(1, DesktopApp.Rex);
        var keyboard = new KeyboardInput();
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, rex).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, rex).Swallow);
        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.RexAction(rex.Handle, "pane.focus.left")),
            Tap(keyboard, KeyboardKey.H));

        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.RexAction(rex.Handle, action)),
            Tap(keyboard, (KeyboardKey)virtualKey));
        Assert.False(Tap(keyboard, KeyboardKey.H).Swallow);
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
        AssertShortcut(expected, Tap(keyboard, binding, later));
        Assert.False(Tap(keyboard, binding, later).Swallow);

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, entry).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, later).Swallow);
        AssertShortcut(expected, Tap(keyboard, binding, later));
        AssertShortcut(expected, Tap(keyboard, binding, later));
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

        AssertShortcut(new KeyboardCommand.AppShortcut(app.Handle, new(KeyboardKey.T, AltShift),
            new ShortcutChord(KeyboardKey.Space), new ShortcutChord(KeyboardKey.D, AltShift)), Tap(keyboard, KeyboardKey.R, app));
        Assert.False(Tap(keyboard, KeyboardKey.X, app).Swallow);
    }

    [Fact]
    public void LeaveCallRequiresTeamsAtEntryAndFinishesTheOneShot()
    {
        var keyboard = new KeyboardInput();
        var teams = new ForegroundWindow(1, DesktopApp.Teams);
        var other = new ForegroundWindow(2, DesktopApp.Other);
        Assert.False(Tap(keyboard, KeyboardKey.X, teams).Swallow);

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, other).Swallow);
        Assert.Null(Tap(keyboard, KeyboardKey.X, teams).Command);
        Assert.True(Tap(keyboard, KeyboardKey.Escape).Swallow);

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, teams).Swallow);
        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.LeaveTeamsCall()),
            Tap(keyboard, KeyboardKey.X, other));
        Assert.False(Tap(keyboard, KeyboardKey.X, other).Swallow);
    }

    [Fact]
    public void AdminJoinUsesEntryWindowThenImmediatelyReturnsToTyping()
    {
        var keyboard = new KeyboardInput();
        var entry = new ForegroundWindow(1, DesktopApp.Other);
        Assert.Null(Tap(keyboard, KeyboardKey.J, entry).Command);

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, entry).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.A).Swallow);
        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.JoinTeamsCall(entry.Handle)),
            Tap(keyboard, KeyboardKey.J, new ForegroundWindow(2, DesktopApp.Teams)));
        Assert.False(Tap(keyboard, KeyboardKey.J).Swallow);
    }

    [Fact]
    public void AdminReacquireDispatchesOnlyInAdminModeAndReturnsToTyping()
    {
        var keyboard = new KeyboardInput();
        Assert.False(Tap(keyboard, KeyboardKey.R).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.Null(Tap(keyboard, KeyboardKey.R).Command);
        Assert.True(Tap(keyboard, KeyboardKey.A).Swallow);
        var decision = Tap(keyboard, KeyboardKey.R);
        Assert.True(decision.Swallow);
        Assert.IsType<KeyboardCommand.ReacquireWindows>(decision.Command);
        Assert.False(Tap(keyboard, KeyboardKey.R).Swallow);
    }

    [Theory]
    [InlineData('H', "Hiyo")]
    [InlineData('O', "Horns")]
    public void AdminSoundReturnsToTyping(char letter, string sound)
    {
        var key = (KeyboardKey)letter;
        var keyboard = new KeyboardInput();
        Assert.False(Tap(keyboard, key).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.A).Swallow);
        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.PlaySound(Enum.Parse<DesktopSound>(sound))),
            Tap(keyboard, key));
        Assert.False(Tap(keyboard, key).Swallow);
    }

    [Fact]
    public void KeymapReturnsToTypingInOneShotModeAndKeepsStickyMode()
    {
        var keyboard = new KeyboardInput();
        const KeyboardKey slash = KeyboardKey.Slash;
        Assert.False(Tap(keyboard, slash).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.OpenKeymap()), Tap(keyboard, slash));
        Assert.False(Tap(keyboard, slash).Swallow);

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock).Swallow);
        Assert.True(Tap(keyboard, KeyboardKey.D).Swallow);
        Assert.Equal(new KeyboardDecision(true, new KeyboardCommand.OpenKeymap()), Tap(keyboard, slash));
        Assert.Equal(new KeyboardCommand.Komorebi("move", "left"), Tap(keyboard, KeyboardKey.H).Command);
    }

    [Fact]
    public void WindowModeBorderStateTracksWindowSubmodesButNotPointerOrHints()
    {
        var keyboard = new KeyboardInput();
        Assert.False(keyboard.InWindowMode);
        Tap(keyboard, KeyboardKey.CapsLock);
        Assert.True(keyboard.InWindowMode);
        Tap(keyboard, KeyboardKey.F);
        Assert.True(keyboard.InWindowMode);
        Tap(keyboard, KeyboardKey.H);
        Assert.False(keyboard.InWindowMode);

        Tap(keyboard, KeyboardKey.CapsLock);
        Tap(keyboard, KeyboardKey.CapsLock);
        Tap(keyboard, KeyboardKey.F);
        Tap(keyboard, KeyboardKey.H);
        Assert.True(keyboard.InWindowMode);
        Tap(keyboard, KeyboardKey.Space);
        Assert.False(keyboard.InWindowMode);
        Tap(keyboard, KeyboardKey.F);
        Assert.False(keyboard.InWindowMode);
        Tap(keyboard, KeyboardKey.Escape);
        Assert.False(keyboard.InWindowMode);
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

    private static void AssertShortcut(KeyboardCommand.AppShortcut expected, KeyboardDecision decision)
    {
        Assert.True(decision.Swallow);
        var actual = Assert.IsType<KeyboardCommand.AppShortcut>(decision.Command);
        Assert.Equal(expected.Window, actual.Window);
        Assert.Equal(expected.First, actual.First);
        Assert.Equal(expected.Remaining.AsEnumerable(), actual.Remaining.AsEnumerable());
    }
}
