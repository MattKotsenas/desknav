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
        var command = Assert.IsType<KeyboardCommand.FocusLeft>(decision.Command);

        var effect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stillRunning = KeyboardCommandDispatch.Run(
            command, () => 1, () => effect.Task, UnexpectedPrefix);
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
        var terminal = new ForegroundWindow(1, true);
        // Before L, change both window and app. After L, another Terminal
        // window must still not receive a prefix intended for the first.
        var destination = new ForegroundWindow(2, IsTerminal: !moveBeforeKey);
        var foreground = terminal;
        var keyboard = new KeyboardInput();
        var injected = new List<char>();

        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, foreground).Swallow);
        if (moveBeforeKey)
            foreground = destination;

        var decision = Tap(keyboard, KeyboardKey.L, foreground);
        Assert.True(decision.Swallow);
        var command = Assert.IsType<KeyboardCommand.TerminalPrefix>(decision.Command);
        Assert.Equal(terminal.Handle, command.Window);
        if (!moveBeforeKey)
            foreground = destination;

        await KeyboardCommandDispatch.Run(command, () => foreground.Handle, UnexpectedFocus, Send);
        Assert.Empty(injected);
        Assert.False(Tap(keyboard, KeyboardKey.X).Swallow);

        foreground = terminal;
        Assert.True(Tap(keyboard, KeyboardKey.CapsLock, foreground).Swallow);
        var fresh = Assert.IsType<KeyboardCommand.TerminalPrefix>(
            Tap(keyboard, KeyboardKey.L, foreground).Command);
        await KeyboardCommandDispatch.Run(fresh, () => foreground.Handle, UnexpectedFocus, Send);
        Assert.Equal(['l'], injected);

        Task Send(char key)
        {
            injected.Add(key);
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

    private static KeyboardDecision Tap(
        KeyboardInput keyboard,
        KeyboardKey key,
        ForegroundWindow foreground = default)
    {
        var press = keyboard.Handle(key, down: true, foreground);
        Assert.Equal(new KeyboardDecision(press.Swallow), keyboard.Handle(key, down: false));
        return press;
    }

    private static Task UnexpectedFocus() => throw new InvalidOperationException("Unexpected focus command.");
    private static Task UnexpectedPrefix(char key) => throw new InvalidOperationException($"Unexpected terminal prefix: {key}.");
}
