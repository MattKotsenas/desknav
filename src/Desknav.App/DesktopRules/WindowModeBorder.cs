using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed partial class WindowModeBorder : BackgroundService
{
    private static readonly TimeSpan PaintTimeout = TimeSpan.FromSeconds(5);

    // Catppuccin Mocha colours from the legacy WM indicator and Komorebi theme.
    private static readonly (string Kind, Func<KomorebiJson.BorderColours, KomorebiRgb?> Read, KomorebiRgb Rgb)[] RestingColours =
    [
        ("single", colours => colours.Single, new(116, 199, 236)),
        ("stack", colours => colours.Stack, new(203, 166, 247)),
        ("monocle", colours => colours.Monocle, new(245, 194, 231)),
        ("floating", colours => colours.Floating, new(249, 226, 175)),
    ];
    private static readonly KomorebiRgb ActiveColour = new(166, 227, 161);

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
            var current = await ReadGlobalStateAsync(deadline.Token);
            var expected = active
                ? RestingColours.Select(colour => (colour.Kind, colour.Read, Rgb: ActiveColour)).ToArray()
                : RestingColours;
            // Readback cannot distinguish a redundant write from the value already
            // in Komorebi. Only send colours that actually need to change.
            var changes = expected.Where(colour => colour.Read(current.BorderColours) != colour.Rgb).ToArray();
            if (changes.Length == 0)
                return active;

            await Task.WhenAll(changes.Select(async colour => await _client.RunAsync(deadline.Token, "border-colour",
                colour.Rgb.R.ToString(CultureInfo.InvariantCulture),
                colour.Rgb.G.ToString(CultureInfo.InvariantCulture),
                colour.Rgb.B.ToString(CultureInfo.InvariantCulture), "--window-kind", colour.Kind)));
            while (true)
            {
                var reported = await ReadGlobalStateAsync(deadline.Token);
                if (expected.All(colour => colour.Read(reported.BorderColours) == colour.Rgb))
                    return active;

                var state = JsonSerializer.Deserialize(await _client.RunAsync(deadline.Token, "state"),
                    KomorebiJsonContext.Default.PauseState) ?? throw new JsonException("Missing Komorebi state.");
                if (state.IsPaused == true)
                    return null;

                await Task.Delay(TimeSpan.FromMilliseconds(40), _time, deadline.Token);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException or JsonException ||
                                  ex is OperationCanceledException && deadline.IsCancellationRequested)
        {
            // A failed batch may have changed some colours. Retry on the next intent or at shutdown.
            PaintFailed(ex, active);
            return null;
        }
    }

    private async Task<KomorebiJson.GlobalState> ReadGlobalStateAsync(CancellationToken token) =>
        JsonSerializer.Deserialize(await _client.RunAsync(token, "global-state"), KomorebiJsonContext.Default.GlobalState)
        ?? throw new JsonException("Missing Komorebi global state.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "Komorebi did not confirm the resting border colours. See the shutdown instructions in the Desknav README.")]
    private partial void RestingColoursUnconfirmed();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not paint all Komorebi border colours (WM mode active: {Active})")]
    private partial void PaintFailed(Exception error, bool active);
}
