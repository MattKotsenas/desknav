using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed class KomorebiWindowRules : BackgroundService
{
    private readonly KomorebiEventReader _reader;
    private readonly TeamsWindowPlacement _teams;
    private readonly SerenaDashboardRule _serena;

    public KomorebiWindowRules(
        KomorebiEventReader reader, KomorebiClient client, KeyboardDesktop desktop, ILogger<KomorebiWindowRules> logger)
        : this(reader, client, new WindowRuleDesktop(desktop), TimeProvider.System, logger) { }

    internal KomorebiWindowRules(
        KomorebiEventReader reader, KomorebiClient client, WindowRuleDesktop desktop, TimeProvider time, ILogger logger)
    {
        _reader = reader;
        _teams = new TeamsWindowPlacement(client, desktop, time, logger);
        _serena = new SerenaDashboardRule(desktop, logger);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var teams = _teams;
        await _reader.RunAsync(Receive, teams.Reset, stoppingToken);
    }

    private Task Receive(KomorebiEvent notification, CancellationToken cancellationToken)
    {
        _ = _teams.Observe(notification, cancellationToken);
        _serena.Observe(notification);
        return Task.CompletedTask;
    }
}
