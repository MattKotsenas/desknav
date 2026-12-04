using System.Diagnostics;
using System.Threading.Channels;

using Desknav.ControlPlane.Diagnostics;

using Microsoft.Extensions.Logging;

using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Desknav.App.Diagnostics;

// Export only the debug records we deliberately publish, not the host's normal logs.
internal sealed partial class TraceCapture : IDisposable
{
    private readonly TracerProvider _traces;
    private readonly ILoggerFactory _logs;
    private readonly ILogger _logger;
    private readonly Channel<InputRecord> _input;
    private readonly Task _drain;
    private int _dropped;

    internal TraceCapture(Action<OtlpExporterOptions>? configure = null)
    {
        configure ??= static _ => { };
        _traces = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(Resource())
            .AddSource(DesknavTrace.SourceName)
            .AddOtlpExporter(configure)
            .Build();
        _logs = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Debug)
            .AddOpenTelemetry(options => options
                .SetResourceBuilder(Resource())
                .AddOtlpExporter(configure)));
        _logger = _logs.CreateLogger("Desknav.Diagnostics");
        _input = Channel.CreateBounded<InputRecord>(
            new BoundedChannelOptions(1024)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = true,
            },
            _ => Interlocked.Increment(ref _dropped));
        _drain = Task.Run(DrainAsync);
    }

    internal void RecordInput(int key, bool down, bool swallowed, Activity? activation, DateTimeOffset observedAt) =>
        _input.Writer.TryWrite(new InputRecord(key, down, swallowed, activation, observedAt));

    internal void RecordFailure(string actor, string decision, Exception cause) =>
        LogActorFailure(actor, decision, cause.GetType().FullName);

    private async Task DrainAsync()
    {
        await foreach (var input in _input.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var previous = Activity.Current;
            Activity.Current = input.Activation;
            try
            {
                LogKey(input.Key, input.Down, input.Swallowed, input.ObservedAt);
            }
            finally
            {
                Activity.Current = previous;
            }
        }

        var dropped = Volatile.Read(ref _dropped);
        if (dropped != 0)
            LogDroppedKeys(dropped);
    }

    public void Dispose()
    {
        _input.Writer.TryComplete();
        try
        {
            _drain.GetAwaiter().GetResult();
        }
        finally
        {
            _logs.Dispose();
            _traces.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Actor {Actor} supervision: {Decision} ({ErrorType})")]
    private partial void LogActorFailure(string actor, string decision, string? errorType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Key {Key} down={Down} swallowed={Swallowed} at {ObservedAt}")]
    private partial void LogKey(int key, bool down, bool swallowed, DateTimeOffset observedAt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Debug input capture dropped {DroppedCount} events")]
    private partial void LogDroppedKeys(int droppedCount);

    private static ResourceBuilder Resource() => ResourceBuilder.CreateDefault().AddService("desknav");

    private readonly record struct InputRecord(
        int Key, bool Down, bool Swallowed, Activity? Activation, DateTimeOffset ObservedAt);
}
