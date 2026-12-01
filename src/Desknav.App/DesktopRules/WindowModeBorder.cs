using System.ComponentModel;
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

    public WindowModeBorder(KomorebiClient client, ILogger<WindowModeBorder> logger)
    {
        _client = client;
        _logger = logger;
    }

    internal void Publish(bool active) => _intent.Writer.TryWrite(active);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool? painted = null;
        try
        {
            // A previous run may have left the active colour behind.
            painted = await TryPaintAsync(active: false);
            while (await _intent.Reader.WaitToReadAsync(stoppingToken) && !stoppingToken.IsCancellationRequested)
            {
                if (_intent.Reader.TryRead(out var active) && active != painted)
                {
                    painted = null;
                    painted = await TryPaintAsync(active);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            // Let the bounded in-flight paint settle before restoring with a fresh budget.
            if (painted != false)
                await TryPaintAsync(active: false);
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
            return active;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException ||
                                  ex is OperationCanceledException && deadline.IsCancellationRequested)
        {
            // A failed batch may have changed some colours. Retry on the next intent or at shutdown.
            _logger.LogWarning(ex, "Could not paint all Komorebi border colours (WM mode active: {Active})", active);
            return null;
        }
    }
}
