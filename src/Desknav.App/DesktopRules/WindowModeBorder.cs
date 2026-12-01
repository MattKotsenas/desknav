using System.ComponentModel;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed class WindowModeBorder : BackgroundService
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
    private readonly ILogger<WindowModeBorder> _logger;
    private readonly Channel<bool> _intent = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        AllowSynchronousContinuations = false,
    });

    private bool _active;
    private int _refresh;

    public WindowModeBorder(KomorebiClient client, ILogger<WindowModeBorder> logger)
    {
        _client = client;
        _logger = logger;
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
                _logger.LogWarning("Komorebi did not confirm the resting border colours. See the rollback instructions in the Desknav README.");
        }
    }

    private async Task<bool?> TryPaintAsync(bool active)
    {
        using var deadline = new CancellationTokenSource(PaintTimeout);
        try
        {
            await Task.WhenAll(RestingColours.Select(async colour => await _client.RunAsync(deadline.Token, "border-colour",
                active ? "166" : colour.Red, active ? "227" : colour.Green, active ? "161" : colour.Blue,
                "--window-kind", colour.Kind)));
            while (true)
            {
                using var global = JsonDocument.Parse(await _client.RunAsync(deadline.Token, "global-state"));
                if (HasColours(global.RootElement.GetProperty("border_colours"), active))
                    return active;

                using var state = JsonDocument.Parse(await _client.RunAsync(deadline.Token, "state"));
                if (state.RootElement.TryGetProperty("is_paused", out var paused) && paused.ValueKind == JsonValueKind.True)
                    return null;

                await Task.Delay(TimeSpan.FromMilliseconds(40), deadline.Token);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException or JsonException or KeyNotFoundException ||
                                  ex is OperationCanceledException && deadline.IsCancellationRequested)
        {
            // A failed batch may have changed some colours. Retry on the next intent or at shutdown.
            _logger.LogWarning(ex, "Could not paint all Komorebi border colours (WM mode active: {Active})", active);
            return null;
        }
    }

    private static bool HasColours(JsonElement colours, bool active) =>
        RestingColours.All(colour =>
            colours.TryGetProperty(colour.Kind, out var rgb) && rgb.ValueKind == JsonValueKind.Object &&
            Component(rgb, "r", active ? "166" : colour.Red) &&
            Component(rgb, "g", active ? "227" : colour.Green) &&
            Component(rgb, "b", active ? "161" : colour.Blue));

    private static bool Component(JsonElement rgb, string name, string expected) =>
        rgb.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.GetRawText() == expected;
}
