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

internal sealed class KomorebiEventReader(KomorebiClient client, ILogger<KomorebiEventReader> logger)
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
                    using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        connect.CancelAfter(ConnectionTimeout);
                        await pipe.WaitForConnectionAsync(connect.Token);
                    }

                    connected = true;
                    logger.LogDebug("Komorebi connected to pipe {PipeName}", pipeName);

                    var hasSnapshot = false;
                    using var reader = new StreamReader(pipe, leaveOpen: true);
                    while (await reader.ReadLineAsync(cancellationToken) is { } line)
                    {
                        if (ParseEvent(line, includeSeed: !hasSnapshot) is { } notification)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await receive(notification, cancellationToken);
                            hasSnapshot |= notification.State is not null;
                            delay = InitialRetry;
                        }
                    }

                    logger.LogDebug("Komorebi disconnected from pipe {PipeName}", pipeName);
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
                logger.LogWarning(ex, "Komorebi event session failed; retrying in {RetryDelay}", delay);
            }

            try
            {
                await Task.Delay(delay, cancellationToken);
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
        using var cleanup = new CancellationTokenSource(CleanupTimeout);
        try
        {
            await client.RunAsync(cleanup.Token, "unsubscribe-pipe", pipeName);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not unsubscribe from Komorebi pipe {PipeName}", pipeName);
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

            var kind = evt.ValueKind switch
            {
                JsonValueKind.Object when evt.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String => type.Deserialize<string>(),
                JsonValueKind.String => evt.Deserialize<string>(),
                _ => null,
            };
            if (kind is null)
            {
                return null;
            }

            var windowEvent = evt.ValueKind == JsonValueKind.Object && kind is ("Show" or "FocusChange" or "Destroy");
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
            logger.LogWarning(ex, "Invalid Komorebi event JSON");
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

            logger.LogWarning("Invalid Komorebi {EventKind} window tuple", kind);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid Komorebi {EventKind} window", kind);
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
                logger.LogWarning(ex, "Invalid state on Komorebi {EventKind} event", kind);
            }
        }

        return null;
    }
}
