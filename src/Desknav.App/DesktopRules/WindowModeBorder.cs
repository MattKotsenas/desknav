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
    private static readonly (string Kind, KomorebiRgb Rgb)[] RestingColours =
    [
        ("single", new(116, 199, 236)),
        ("stack", new(203, 166, 247)),
        ("monocle", new(245, 194, 231)),
        ("floating", new(249, 226, 175)),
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
            var current = KomorebiJson.ReadBorderColours(await _client.RunAsync(deadline.Token, "global-state"));
            var expected = active
                ? RestingColours.Select(colour => (colour.Kind, Rgb: ActiveColour)).ToArray()
                : RestingColours;
            // Readback cannot distinguish a redundant write from the value already
            // in Komorebi. Only send colours that actually need to change.
            var changes = expected.Where(colour => current.GetValueOrDefault(colour.Kind) != colour.Rgb).ToArray();
            if (changes.Length == 0)
                return active;

            await Task.WhenAll(changes.Select(async colour => await _client.RunAsync(deadline.Token, "border-colour",
                colour.Rgb.Red.ToString(CultureInfo.InvariantCulture),
                colour.Rgb.Green.ToString(CultureInfo.InvariantCulture),
                colour.Rgb.Blue.ToString(CultureInfo.InvariantCulture), "--window-kind", colour.Kind)));
            while (true)
            {
                var reported = KomorebiJson.ReadBorderColours(await _client.RunAsync(deadline.Token, "global-state"));
                if (expected.All(colour => reported.GetValueOrDefault(colour.Kind) == colour.Rgb))
                    return active;

                if (KomorebiJson.ReadPaused(await _client.RunAsync(deadline.Token, "state")) == true)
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Komorebi did not confirm the resting border colours. See the shutdown instructions in the Desknav README.")]
    private partial void RestingColoursUnconfirmed();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not paint all Komorebi border colours (WM mode active: {Active})")]
    private partial void PaintFailed(Exception error, bool active);
}
