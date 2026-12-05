using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Desknav.ControlPlane.Diagnostics;

using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Desknav.App.Diagnostics;

internal static class DesknavTelemetry
{
    internal static void AddDesknavTelemetry(this IServiceCollection services)
    {
        services.PostConfigure<LoggerFilterOptions>(EnableKeyLogsByDefault);
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("desknav"))
            .WithTracing(tracing => tracing
                .AddSource(DesknavTrace.SourceName)
                .AddOtlpExporter())
            .WithLogging(logging => logging.AddOtlpExporter());
    }

    private static void EnableKeyLogsByDefault(LoggerFilterOptions options)
    {
        var provider = typeof(OpenTelemetryLoggerProvider).FullName!;
        var category = typeof(SharpHookKeyboardService).FullName!;
        // An OTLP-wide or global rule can deliberately disable raw input logs.
        if (options.MinLevel != LogLevel.Information
            || options.Rules.Any(rule =>
                (rule.ProviderName is null or "OpenTelemetry" || rule.ProviderName == provider)
                && MatchesCategory(rule.CategoryName, category)))
        {
            return;
        }

        options.Rules.Add(new LoggerFilterRule(provider, category, LogLevel.Debug, filter: null));
    }

    private static bool MatchesCategory(string? pattern, string category)
    {
        if (pattern is null)
            return true;

        // Microsoft.Extensions.Logging category rules match a prefix, with
        // an optional '*' that separates the prefix and suffix.
        var wildcard = pattern.IndexOf('*');
        return wildcard < 0
            ? category.StartsWith(pattern, StringComparison.OrdinalIgnoreCase)
            : category.AsSpan().StartsWith(pattern.AsSpan(0, wildcard), StringComparison.OrdinalIgnoreCase)
                && category.AsSpan().EndsWith(pattern.AsSpan(wildcard + 1), StringComparison.OrdinalIgnoreCase);
    }
}
