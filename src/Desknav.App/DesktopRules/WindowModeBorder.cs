using System.ComponentModel;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed partial class WindowModeBorder : BackgroundService
{
    private static readonly TimeSpan PaintTimeout = TimeSpan.FromSeconds(5);

    // Catppuccin Mocha colours from the legacy WM indicator and Komorebi theme.
    private static readonly (string Kind, string Red, string Green, string Blue)[] RestingColours =
    [
        ("single", "116", "199", "236"),
        ("stack", "203", "166", "247"),
        ("monocle", "245", "194", "231"),
        ("floating", "249", "226", "175"),
    ];

    private readonly KomorebiClient _client;
    private readonly TimeProvider _time;
    private readonly ILogger<WindowModeBorder> _logger;
    private readonly Channel<bool> _intent = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        AllowSynchronousContinuations = false,
    });

    private bool _active;
    private int _refresh;

    public WindowModeBorder(KomorebiClient client, ILogger<WindowModeBorder> logger, TimeProvider time)
    {
        _client = client;
        _logger = logger;
        _time = time;
    }

    internal void Publish(bool active)
    {
        Volatile.Write(ref _active, active);
        _intent.Writer.TryWrite(true);
    }

    internal void Refresh()
    {
        Interlocked.Exchange(ref _refresh, 1);
        _intent.Writer.TryWrite(true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool? painted = null;
        try
        {
            // A previous run may have left the active colour behind.
            painted = await TryPaintAsync(active: false);
            while (await _intent.Reader.WaitToReadAsync(stoppingToken) && !stoppingToken.IsCancellationRequested)
            {
                if (!_intent.Reader.TryRead(out _))
                    continue;

                var refresh = Interlocked.Exchange(ref _refresh, 0) != 0;
                var active = Volatile.Read(ref _active);
                if (refresh || active != painted)
                    painted = await TryPaintAsync(active);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            // Let the bounded in-flight paint settle before restoring with a fresh budget.
            if (painted != false && await TryPaintAsync(active: false) is null)
                RestingColoursUnconfirmed();
        }
    }

    private async Task<bool?> TryPaintAsync(bool active)
    {
        using var deadline = new CancellationTokenSource(PaintTimeout, _time);
        try
        {
            using var before = JsonDocument.Parse(await _client.RunAsync(deadline.Token, "global-state"));
            var expected = active
                ? RestingColours.Select(colour => (colour.Kind, Red: "166", Green: "227", Blue: "161")).ToArray()
                : RestingColours;
            var current = before.RootElement.GetProperty("border_colours");
            // Readback cannot distinguish a redundant write from the value already
            // in Komorebi. Only send colours that actually need to change.
            var changes = expected.Where(colour => !HasColour(current, colour)).ToArray();
            if (changes.Length == 0)
                return active;

            await Task.WhenAll(changes.Select(async colour => await _client.RunAsync(deadline.Token, "border-colour",
                colour.Red, colour.Green, colour.Blue, "--window-kind", colour.Kind)));
            while (true)
            {
                using var global = JsonDocument.Parse(await _client.RunAsync(deadline.Token, "global-state"));
                var reported = global.RootElement.GetProperty("border_colours");
                if (expected.All(colour => HasColour(reported, colour)))
                    return active;

                using var state = JsonDocument.Parse(await _client.RunAsync(deadline.Token, "state"));
                if (state.RootElement.TryGetProperty("is_paused", out var paused) && paused.ValueKind == JsonValueKind.True)
                    return null;

                await Task.Delay(TimeSpan.FromMilliseconds(40), _time, deadline.Token);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException or JsonException or KeyNotFoundException ||
                                  ex is OperationCanceledException && deadline.IsCancellationRequested)
        {
            // A failed batch may have changed some colours. Retry on the next intent or at shutdown.
            PaintFailed(ex, active);
            return null;
        }
    }

    private static bool HasColour(JsonElement colours, (string Kind, string Red, string Green, string Blue) expected) =>
        colours.TryGetProperty(expected.Kind, out var rgb) && rgb.ValueKind == JsonValueKind.Object &&
        Component(rgb, "r", expected.Red) && Component(rgb, "g", expected.Green) &&
        Component(rgb, "b", expected.Blue);

    private static bool Component(JsonElement rgb, string name, string expected) =>
        rgb.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.GetRawText() == expected;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Komorebi did not confirm the resting border colours. See the shutdown instructions in the Desknav README.")]
    private partial void RestingColoursUnconfirmed();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not paint all Komorebi border colours (WM mode active: {Active})")]
    private partial void PaintFailed(Exception error, bool active);
}
