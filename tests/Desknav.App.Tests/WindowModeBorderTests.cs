using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Desknav.App.DesktopRules;
using Microsoft.Extensions.Logging.Abstractions;

namespace Desknav.App.Tests;

public sealed class WindowModeBorderTests
{
    private static readonly string[] Resting =
    [
        "border-colour 116 199 236 --window-kind single",
        "border-colour 203 166 247 --window-kind stack",
        "border-colour 245 194 231 --window-kind monocle",
        "border-colour 249 226 175 --window-kind floating",
    ];

    private static readonly string[] Active =
    [
        "border-colour 166 227 161 --window-kind single",
        "border-colour 166 227 161 --window-kind stack",
        "border-colour 166 227 161 --window-kind monocle",
        "border-colour 166 227 161 --window-kind floating",
    ];

    [Fact]
    public async Task PaintsLegacyColoursAtStartupAndOnModeChanges()
    {
        using var deadline = CreateDeadline();
        var client = new RecordingClient();
        using var border = CreateBorder(client);

        await border.StartAsync(deadline.Token);
        await AssertPaintAsync(client, Resting, deadline.Token);

        border.Publish(true);
        await AssertPaintAsync(client, Active, deadline.Token);

        border.Publish(false);
        await AssertPaintAsync(client, Resting, deadline.Token);
        await border.StopAsync(deadline.Token);
    }

    [Fact]
    public async Task AppliesOnlyLatestIntentAfterFailedPaint()
    {
        using var deadline = CreateDeadline();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failFirst = true;
        var client = new RecordingClient(async (command, token) =>
        {
            if (command == Resting[0] && failFirst)
            {
                failFirst = false;
                await release.Task.WaitAsync(token);
                throw new InvalidOperationException("The startup paint may have partially applied.");
            }
        });
        using var border = CreateBorder(client);

        await border.StartAsync(deadline.Token);
        try
        {
            await AssertPaintAsync(client, Resting, deadline.Token);
            Assert.False(release.Task.IsCompleted);

            border.Publish(true);
            border.Publish(false);
            release.SetResult();

            await AssertPaintAsync(client, [Resting[0]], deadline.Token);
        }
        finally
        {
            release.TrySetResult();
            await border.StopAsync(deadline.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownRestoresAfterAnActivePaintStillInFlight(bool partialPaint)
    {
        using var deadline = CreateDeadline();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingClient(async (command, token) =>
        {
            if (command == Active[0])
            {
                try
                {
                    await release.Task.WaitAsync(token);
                    if (partialPaint)
                        throw new InvalidOperationException("One active colour failed.");
                }
                finally
                {
                    activeFinished.SetResult();
                }
            }
        }, precedingPaintFinished: () => activeFinished.Task.IsCompleted);
        using var border = CreateBorder(client);

        await border.StartAsync(deadline.Token);
        await AssertPaintAsync(client, Resting, deadline.Token);
        border.Publish(true);
        try
        {
            await AssertPaintAsync(client, Active, deadline.Token);
            Assert.False(activeFinished.Task.IsCompleted);

            var stopped = border.StopAsync(deadline.Token);
            release.SetResult();
            await AssertPaintAsync(client, partialPaint ? Resting[1..] : Resting, deadline.Token, mustFollowActivePaint: true);
            await stopped;
            Assert.False(client.Commands.Reader.TryRead(out _));
        }
        finally
        {
            release.TrySetResult();
            await border.StopAsync(deadline.Token);
        }
    }

    [Fact]
    public async Task AResumeRetriesTheLatestModeWhenKomorebiIgnoredItsColours()
    {
        using var deadline = CreateDeadline();
        var client = new RecordingClient();
        using var border = CreateBorder(client);
        await border.StartAsync(deadline.Token);
        try
        {
            await AssertPaintAsync(client, Resting, deadline.Token);
            border.Publish(true);
            await AssertPaintAsync(client, Active, deadline.Token);

            await client.WaitForColourAsync("single", "166", deadline.Token);
            client.Paused = true;
            border.Publish(false);
            await AssertPaintAsync(client, Resting, deadline.Token);
            await client.PauseObserved.Task.WaitAsync(deadline.Token);
            Assert.Equal("166", client.RedFor("single"));

            client.Paused = false;
            border.Refresh();
            await AssertPaintAsync(client, Resting, deadline.Token);
            await client.WaitForColourAsync("single", "116", deadline.Token);
        }
        finally
        {
            client.Paused = false;
            await border.StopAsync(deadline.Token);
        }
    }

    [Fact]
    public async Task RefreshDoesNotResendAlreadyAppliedColours()
    {
        using var deadline = CreateDeadline();
        var client = new RecordingClient();
        using var border = CreateBorder(client);
        await border.StartAsync(deadline.Token);
        try
        {
            await AssertPaintAsync(client, Resting, deadline.Token);
            while (await client.ColourReads.Reader.ReadAsync(deadline.Token) != "116") { }

            border.Refresh();
            Assert.Equal("116", await client.ColourReads.Reader.ReadAsync(deadline.Token));
            Assert.False(client.Commands.Reader.TryRead(out _));
        }
        finally
        {
            await border.StopAsync(deadline.Token);
        }
    }

    [Fact]
    public async Task ANullGlobalStateDoesNotPreventTheNextPaint()
    {
        using var deadline = CreateDeadline();
        var client = new RecordingClient(firstGlobalState: "null");
        using var border = CreateBorder(client);

        await border.StartAsync(deadline.Token);
        try
        {
            await client.ColourReads.Reader.ReadAsync(deadline.Token);
            border.Publish(true);
            await AssertPaintAsync(client, Active, deadline.Token);
            await client.WaitForColourAsync("single", "166", deadline.Token);
        }
        finally
        {
            await border.StopAsync(deadline.Token);
        }
    }

    private static WindowModeBorder CreateBorder(RecordingClient client) =>
        new(client, NullLogger<WindowModeBorder>.Instance, TimeProvider.System);

    private static CancellationTokenSource CreateDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        return deadline;
    }

    private static async Task AssertPaintAsync(
        RecordingClient client, string[] expected, CancellationToken token, bool mustFollowActivePaint = false)
    {
        var commands = new List<string[]>();
        foreach (var _ in expected)
        {
            var command = await client.Commands.Reader.ReadAsync(token);
            if (mustFollowActivePaint)
                Assert.True(command.PrecedingPaintFinished, "Restoration started before the active command finished.");
            commands.Add(command.Arguments);
        }

        var orderedCommands = commands.OrderBy(command => string.Join(' ', command), StringComparer.Ordinal);
        foreach (var (arguments, command) in expected.Order(StringComparer.Ordinal).Zip(orderedCommands))
            Assert.Equal(arguments.Split(' '), command);
    }

    internal sealed class RecordingClient(
        Func<string, CancellationToken, Task>? onCommand = null,
        Func<bool>? precedingPaintFinished = null,
        string? firstGlobalState = null) : KomorebiClient(TimeProvider.System)
    {
        private string? _firstGlobalState = firstGlobalState;
        public Channel<(string[] Arguments, bool PrecedingPaintFinished)> Commands { get; } =
            Channel.CreateUnbounded<(string[], bool)>();

        private readonly ConcurrentDictionary<string, string[]> _colours = new();
        private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(1);

        internal Channel<string> ColourReads { get; } = Channel.CreateUnbounded<string>();
        internal volatile bool Paused;
        internal TaskCompletionSource PauseObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal string? RedFor(string kind) => _colours.GetValueOrDefault(kind)?[0];

        internal async Task WaitForColourAsync(string kind, string red, CancellationToken token)
        {
            while (RedFor(kind) != red)
                await _changes.Reader.ReadAsync(token);
        }

        internal override async Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (arguments[0] == "global-state")
            {
                var firstRead = Interlocked.Exchange(ref _firstGlobalState, null);
                ColourReads.Writer.TryWrite(RedFor("single") ?? "");
                if (firstRead is not null)
                    return firstRead;

                return JsonSerializer.Serialize(new
                {
                    border_colours = _colours.ToDictionary(kv => kv.Key, kv => new
                    {
                        r = int.Parse(kv.Value[0], System.Globalization.CultureInfo.InvariantCulture),
                        g = int.Parse(kv.Value[1], System.Globalization.CultureInfo.InvariantCulture),
                        b = int.Parse(kv.Value[2], System.Globalization.CultureInfo.InvariantCulture),
                    }),
                });
            }

            if (arguments[0] == "state")
            {
                var paused = Paused;
                if (paused)
                    PauseObserved.TrySetResult();
                return paused ? """{"is_paused":true}""" : """{"is_paused":false}""";
            }

            Assert.Equal("border-colour", arguments[0]);
            Commands.Writer.TryWrite((arguments, precedingPaintFinished?.Invoke() ?? true));
            if (onCommand is not null)
                await onCommand(string.Join(' ', arguments), cancellationToken);

            if (!Paused)
            {
                _colours[arguments[5]] = arguments[1..4];
                _changes.Writer.TryWrite(true);
            }

            return string.Empty;
        }
    }
}
