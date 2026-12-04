using System.IO;
using System.IO.Pipes;
using System.Threading.Channels;
using Desknav.App.DesktopRules;
using Desknav.ControlPlane;
using Microsoft.Extensions.Logging.Abstractions;

namespace Desknav.App.Tests;

public sealed class KomorebiWindowRulesTests
{
    [Fact]
    public async Task DrainsPipeWhileMovingAndDoesNotQueueAnotherPlacement()
    {
        using var deadline = TeamsWindowPlacementTests.TestDeadline();
        var token = deadline.Token;
        var client = new RecordingClient();
        var desktop = new TestDesktop { Foreground = 42 };
        var reader = new KomorebiEventReader(client, NullLogger<KomorebiEventReader>.Instance, TimeProvider.System);
        using var service = new KomorebiWindowRules(
            reader, client, desktop, TimeProvider.System, NullLogger<KomorebiWindowRules>.Instance);

        await service.StartAsync(token);
        try
        {
            var subscription = await client.Commands.Reader.ReadAsync(token);
            Assert.Equal("subscribe-pipe", subscription[0]);

            await using var pipe = new NamedPipeClientStream(".", subscription[1],
                PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(token);
            await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };

            await Send($$"""{"event":{"type":"AddSubscriberPipe","content":"{{subscription[1]}}"},"state":{{Snapshot()}}}""");
            await Send(TeamsWindowEvent("Show", "ObjectShow", 42));
            await Send(TeamsWindowEvent("FocusChange", "SystemForeground", 42, Snapshot(42)));
            Assert.Equal(["move-to-monitor", "1"], await client.Commands.Reader.ReadAsync(token));

            await Send(TeamsWindowEvent("Show", "ObjectShow", 43));
            await Send("""{"event":{"type":"FocusChange","content":["ObjectFocus",{"hwnd":0}]},"state":{}}""");
            await Send(TeamsWindowEvent("FocusChange", "ObjectFocus", 43, Snapshot(43)));
            await Send(SerenaShow(20));
            Assert.Equal((nint)20, await desktop.Closed.Reader.ReadAsync(token));
            Assert.False(client.Commands.Reader.TryRead(out _));

            // The daemon reports the applied move separately from the CLI exit status.
            await Send($$"""{"event":{"type":"MoveContainerToMonitorNumber","content":1},"state":{{Snapshot(42)}}}""");
            Assert.Equal(["promote"], await client.Commands.Reader.ReadAsync(token));

            desktop.Foreground = 43;
            await Send(TeamsWindowEvent("Show", "SystemMinimizeEnd", 43));
            await Send(TeamsWindowEvent("FocusChange", "SystemForeground", 43, Snapshot(43)));
            await Send(SerenaShow(21));
            Assert.Equal((nint)21, await desktop.Closed.Reader.ReadAsync(token));
            await service.StopAsync(token);
            Assert.Equal(["unsubscribe-pipe", subscription[1]], await client.Commands.Reader.ReadAsync(token));
            Assert.False(client.Commands.Reader.TryRead(out _));

            Task Send(string frame) => writer.WriteLineAsync(frame.AsMemory(), token);
        }
        finally
        {
            await service.StopAsync(token);
        }
    }

    [Theory]
    [InlineData("Show", "ObjectShow", "WindowsTerminal.exe", "Rex SSH transport", "WindowsTerminal.exe", "Rex SSH transport", true)]
    [InlineData("TitleUpdate", "ObjectNameChange", "WindowsTerminal.exe", "Rex SSH transport", "WindowsTerminal.exe", "Rex SSH transport", true)]
    [InlineData("FocusChange", "SystemForeground", "WindowsTerminal.exe", "Rex SSH transport", "WindowsTerminal.exe", "Rex SSH transport", false)]
    [InlineData("Show", "ObjectShow", "WindowsTerminal.exe", "Rex SSH transport notes", "WindowsTerminal.exe", "Rex SSH transport", false)]
    [InlineData("TitleUpdate", "ObjectNameChange", "pwsh.exe", "Rex SSH transport", "WindowsTerminal.exe", "Rex SSH transport", false)]
    [InlineData("TitleUpdate", "ObjectNameChange", "WindowsTerminal.exe", "Rex SSH transport", "WindowsTerminal.exe", "Regular terminal", false)]
    [InlineData("TitleUpdate", "ObjectNameChange", "WindowsTerminal.exe", "Rex SSH transport", "pwsh.exe", "Rex SSH transport", false)]
    public async Task HidesOnlyTheTaggedRexTransport(
        string kind, string reason, string executable, string eventTitle, string currentExecutable, string currentTitle, bool shouldHide)
    {
        using var deadline = TeamsWindowPlacementTests.TestDeadline();
        var token = deadline.Token;
        var client = new RecordingClient();
        var desktop = new TestDesktop { Transport = new KomorebiWindow(30, currentExecutable, currentTitle) };
        var reader = new KomorebiEventReader(client, NullLogger<KomorebiEventReader>.Instance, TimeProvider.System);
        using var service = new KomorebiWindowRules(
            reader, client, desktop, TimeProvider.System, NullLogger<KomorebiWindowRules>.Instance);

        await service.StartAsync(token);
        try
        {
            var subscription = await client.Commands.Reader.ReadAsync(token);
            Assert.Equal("subscribe-pipe", subscription[0]);
            await using var pipe = new NamedPipeClientStream(".", subscription[1],
                PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(token);
            await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };

            await writer.WriteLineAsync(
                $$"""{"event":{"type":"{{kind}}","content":["{{reason}}",{"hwnd":30,"exe":"{{executable}}","title":"{{eventTitle}}"}]} }""".AsMemory(),
                token);
            // The following fixture event confirms the reader has processed the transport event.
            await writer.WriteLineAsync(SerenaShow(20).AsMemory(), token);
            Assert.Equal((nint)20, await desktop.Closed.Reader.ReadAsync(token));
            if (shouldHide)
            {
                Assert.True(desktop.Hidden.Reader.TryRead(out var hidden));
                Assert.Equal((nint)30, hidden);
            }
            Assert.False(desktop.Hidden.Reader.TryRead(out _));
        }
        finally
        {
            await service.StopAsync(token);
        }
    }

    private static string Snapshot(nint handle = default) =>
        TeamsWindowPlacementTests.SnapshotJson(handle, docked: true);

    private static string TeamsWindowEvent(string kind, string reason, int handle, string state = "null") =>
        $$"""{"event":{"type":"{{kind}}","content":["{{reason}}",{"hwnd":{{handle}},"exe":"ms-teams.exe","title":"Meeting"}]},"state":{{state}}}""";

    private static string SerenaShow(int handle) =>
        $$"""{"event":{"type":"Show","content":["ObjectShow",{"hwnd":{{handle}},"exe":"python.exe","title":"Serena Dashboard"}] } }""";

    private sealed class RecordingClient() : KomorebiClient(TimeProvider.System)
    {
        internal Channel<string[]> Commands { get; } = Channel.CreateUnbounded<string[]>();

        internal override Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (arguments[0] == "state")
                return Task.FromResult(Snapshot(42));

            Commands.Writer.TryWrite(arguments);
            return Task.FromResult("");
        }
    }

    private sealed class TestDesktop() : WindowRuleDesktop(new KeyboardDesktop())
    {
        private static readonly PhysicalRect External = new(-1920, 0, 1920, 1080);

        internal nint Foreground { get; set; }
        internal Channel<nint> Closed { get; } = Channel.CreateUnbounded<nint>();

        internal override nint ForegroundHandle() => Foreground;
        internal override PhysicalRect? MonitorBoundsAt(PhysicalPoint point) => External;
        internal override PhysicalRect? WindowMonitorBounds(nint handle) => External;
        internal KomorebiWindow? Transport { get; init; }
        internal Channel<nint> Hidden { get; } = Channel.CreateUnbounded<nint>();
        internal override KomorebiWindow? ReadWindow(nint handle) =>
            handle == 30 ? Transport : new(handle, "python.exe", "Serena Dashboard");
        internal override bool RequestHide(nint handle) => Hidden.Writer.TryWrite(handle);
        internal override void PostClose(nint handle) => Closed.Writer.TryWrite(handle);
    }
}
