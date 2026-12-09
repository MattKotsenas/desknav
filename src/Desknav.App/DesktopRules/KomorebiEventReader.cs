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
            var frame = JsonSerializer.Deserialize(line, KomorebiJsonContext.Default.KomorebiNotificationJson)
                ?? throw new JsonException("Missing Komorebi notification.");

            var evt = frame.Event.Value;
            var kind = evt.Kind;
            var moveIndex = (evt as KomorebiNotificationJson.MoveToMonitor)?.Content;
            if (moveIndex < 0)
                throw new JsonException("Invalid Komorebi monitor index.");

            if (!includeSeed && evt is not KomorebiNotificationJson.WindowEvent &&
                moveIndex is null && kind is not ("TogglePause" or "AddSubscriberPipe"))
            {
                return null;
            }

            var window = evt is KomorebiNotificationJson.WindowEvent windowEvent
                ? KomorebiJson.ToWindow(windowEvent.Content.Window)
                : null;
            var state = frame.State is { } snapshot ? KomorebiState.FromWire(snapshot) : null;
            return window is null && state is null ? null : new KomorebiEvent(kind, window, state, moveIndex);
        }
        catch (JsonException ex)
        {
            InvalidEventJson(ex);
            return null;
        }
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
}
