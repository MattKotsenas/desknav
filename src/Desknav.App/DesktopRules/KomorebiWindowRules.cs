using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static Desknav.App.DesktopRules.KomorebiNotificationJson;

namespace Desknav.App.DesktopRules;

internal sealed class KomorebiWindowRules : BackgroundService
{
    private readonly KomorebiEventReader _reader;
    private readonly TeamsWindowPlacement _teams;
    private readonly SerenaDashboardRule _serena;
    private readonly RexSshWindowRule _rexSsh;
    private readonly Action? _refreshBorder;

    public KomorebiWindowRules(
        KomorebiEventReader reader, KomorebiClient client, KeyboardDesktop desktop,
        WindowModeBorder border, ILogger<KomorebiWindowRules> logger, TimeProvider time)
        : this(reader, client, new WindowRuleDesktop(desktop), time, logger, border.Refresh) { }

    internal KomorebiWindowRules(
        KomorebiEventReader reader, KomorebiClient client, WindowRuleDesktop desktop, TimeProvider time, ILogger logger,
        Action? refreshBorder = null)
    {
        _reader = reader;
        _refreshBorder = refreshBorder;
        _teams = new TeamsWindowPlacement(client, desktop, time, logger);
        _serena = new SerenaDashboardRule(desktop, logger);
        _rexSsh = new RexSshWindowRule(desktop, logger);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var teams = _teams;
        await _reader.RunAsync(Receive, teams.Reset, stoppingToken);
    }

    private Task Receive(EventMessage message, KomorebiState? state, CancellationToken cancellationToken)
    {
        if (message is (AddSubscriberPipe or TogglePause) && state?.IsPaused == false)
            _refreshBorder?.Invoke();

        _ = _teams.Observe(message, state, cancellationToken);
        _serena.Observe(message);
        _rexSsh.Observe(message);
        return Task.CompletedTask;
    }
}
