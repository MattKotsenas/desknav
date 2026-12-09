using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Desknav.App.DesktopRules;

internal sealed record KomorebiEvent(
    string Kind, KomorebiWindow? Window, KomorebiState? State, int? MoveMonitorIndex = null)
{
    internal const string MoveToMonitor = "MoveContainerToMonitorNumber";
}

internal sealed partial class KomorebiEventReader(KomorebiClient client, ILogger<KomorebiEventReader> logger, TimeProvider time)
{
    private static readonly TimeSpan InitialRetry = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaximumRetry = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);

    public async Task RunAsync(
        Func<KomorebiEvent, CancellationToken, Task> receive,
        Action disconnected,
        CancellationToken cancellationToken)
    {
        var delay = InitialRetry;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var pipeName = $"desknav-komorebi-{Guid.NewGuid():N}";
                await using var pipe = new NamedPipeServerStream(
                    pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                var connected = false;
                try
                {
                    await client.RunAsync(cancellationToken, "subscribe-pipe", pipeName);
                    using (var connect = new LinkedDeadline(ConnectionTimeout, time, cancellationToken))
                    {
                        await pipe.WaitForConnectionAsync(connect.Token);
                    }

                    connected = true;
                    PipeConnected(pipeName);

                    var hasSnapshot = false;
                    using var reader = new StreamReader(pipe, leaveOpen: true);
                    while (await reader.ReadLineAsync(cancellationToken) is { } line)
                    {
                        if (ParseEvent(line, includeSeed: !hasSnapshot) is { } notification)
                        {
                            if (Environment.GetEnvironmentVariable("DESKNAV_WIRE_CAPTURE") is { } folder)
                                File.AppendAllText(Path.Combine(folder, "events.jsonl"), line + "\n");
                            cancellationToken.ThrowIfCancellationRequested();
                            await receive(notification, cancellationToken);
                            hasSnapshot |= notification.State is not null;
                            delay = InitialRetry;
                        }
                    }

                    PipeDisconnected(pipeName);
                }
                finally
                {
                    try
                    {
                        if (connected)
                        {
                            disconnected();
                        }
                    }
                    finally
                    {
                        // Close the reader first so a pending Komorebi write cannot hold up unsubscribe.
                        await pipe.DisposeAsync();
                        // The subscribe command can fail after Komorebi has registered the pipe.
                        await UnsubscribeAsync(pipeName);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                SessionFailed(ex, delay);
            }

            try
            {
                await Task.Delay(delay, time, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaximumRetry.Ticks));
        }
    }

    private async Task UnsubscribeAsync(string pipeName)
    {
        using var cleanup = new CancellationTokenSource(CleanupTimeout, time);
        try
        {
            await client.RunAsync(cleanup.Token, "unsubscribe-pipe", pipeName);
        }
        catch (Exception ex)
        {
            UnsubscribeFailed(ex, pipeName);
        }
    }

    private KomorebiEvent? ParseEvent(string line, bool includeSeed)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("event", out var evt))
            {
                return null;
            }

            // Keep the variable-shaped event header separate: filter it before
            // decoding a snapshot, and allow the window and state to fail independently.
            var kind = evt.ValueKind switch
            {
                JsonValueKind.Object when evt.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String => type.Deserialize(KomorebiJsonContext.Default.String),
                JsonValueKind.String => evt.Deserialize(KomorebiJsonContext.Default.String),
                _ => null,
            };
            if (kind is null)
            {
                return null;
            }

            var windowEvent = evt.ValueKind == JsonValueKind.Object && kind is ("Show" or "TitleUpdate" or "FocusChange" or "Destroy");
            int? moveIndex = kind == KomorebiEvent.MoveToMonitor && evt.ValueKind == JsonValueKind.Object &&
                evt.TryGetProperty("content", out var index) && index.ValueKind == JsonValueKind.Number &&
                index.TryGetInt32(out var value) && value >= 0 ? value : null;
            if (!includeSeed && !windowEvent && moveIndex is null && kind is not ("TogglePause" or "AddSubscriberPipe"))
            {
                return null;
            }

            var window = windowEvent ? ParseEventWindow(evt, kind) : null;
            var state = ParseEventState(root, kind);
            return window is null && state is null ? null : new KomorebiEvent(kind, window, state, moveIndex);
        }
        catch (JsonException ex)
        {
            InvalidEventJson(ex);
            return null;
        }
    }

    private KomorebiWindow? ParseEventWindow(JsonElement evt, string kind)
    {
        try
        {
            if (evt.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.Array &&
                content.GetArrayLength() == 2 &&
                content[0].ValueKind == JsonValueKind.String)
            {
                return KomorebiState.ParseWindow(content[1]);
            }

            InvalidWindowTuple(kind);
        }
        catch (JsonException ex)
        {
            InvalidWindow(ex, kind);
        }

        return null;
    }

    private KomorebiState? ParseEventState(JsonElement root, string kind)
    {
        if (root.TryGetProperty("state", out var state) && state.ValueKind != JsonValueKind.Null)
        {
            try
            {
                return KomorebiState.Parse(state);
            }
            catch (JsonException ex)
            {
                InvalidState(ex, kind);
            }
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Komorebi connected to pipe {PipeName}")]
    private partial void PipeConnected(string pipeName);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Komorebi disconnected from pipe {PipeName}")]
    private partial void PipeDisconnected(string pipeName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Komorebi event session failed; retrying in {RetryDelay}")]
    private partial void SessionFailed(Exception error, TimeSpan retryDelay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not unsubscribe from Komorebi pipe {PipeName}")]
    private partial void UnsubscribeFailed(Exception error, string pipeName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Invalid Komorebi event JSON")]
    private partial void InvalidEventJson(JsonException error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Invalid Komorebi {EventKind} window tuple")]
    private partial void InvalidWindowTuple(string eventKind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Invalid Komorebi {EventKind} window")]
    private partial void InvalidWindow(JsonException error, string eventKind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Invalid state on Komorebi {EventKind} event")]
    private partial void InvalidState(JsonException error, string eventKind);
}
