using System.IO;
using System.Net.Sockets;
using System.Text;

namespace Desknav.App.DesktopRules;

internal class KomorebiClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private readonly TimeProvider _time;
    private readonly string _socketPath;

    public KomorebiClient(TimeProvider time)
        : this(time, Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "komorebi", "komorebi.sock"))
    {
    }

    internal KomorebiClient(TimeProvider time, string socketPath)
    {
        _time = time;
        _socketPath = socketPath;
    }

    internal virtual async Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = KomorebiRequest.FromArguments(arguments);
        using var deadline = new LinkedDeadline(cancellationToken, RequestTimeout, _time);
        var token = deadline.Token;
        try
        {
            return await ExchangeAsync(request, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (token.IsCancellationRequested &&
            ex is OperationCanceledException or SocketException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"Komorebi {request.Type} timed out; its outcome is unknown.", ex);
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"Komorebi {request.Type} socket error: {ex.SocketErrorCode}.", ex);
        }
    }

    private async Task<string> ExchangeAsync(KomorebiRequest request, CancellationToken token)
    {
        UnixDomainSocketEndPoint endpoint;
        try
        {
            endpoint = new UnixDomainSocketEndPoint(_socketPath);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new InvalidOperationException("The Komorebi command socket path exceeds the platform limit.", ex);
        }

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
        // Keep LF framing: Windows AF_UNIX reads can miss EOF on a half-close.
        var pending = request.Encode();
        while (!pending.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var sent = await socket.SendAsync(pending, SocketFlags.None, token).ConfigureAwait(false);
            if (sent == 0)
                throw new InvalidOperationException($"Komorebi closed the connection while sending {request.Type}.");
            pending = pending[sent..];
        }

        token.ThrowIfCancellationRequested();
        // Komorebi may block writing the pipe seed before it closes the command
        // connection. Let the caller start reading the pipe immediately.
        if (request.Type == "AddSubscriberPipe")
            return string.Empty;

        // EOF sequences sends from the keyboard actor; it does not acknowledge
        // command application.
        socket.Shutdown(SocketShutdown.Send);
        if (!request.ExpectsReply)
        {
            var read = await socket.ReceiveAsync(new byte[1].AsMemory(), SocketFlags.None, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (read != 0)
                throw new InvalidOperationException($"Unexpected reply to Komorebi {request.Type}.");
            return string.Empty;
        }

        using var response = new MemoryStream();
        var buffer = new byte[4096];
        int received;
        while ((received = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, token).ConfigureAwait(false)) != 0)
            response.Write(buffer, 0, received);

        token.ThrowIfCancellationRequested();
        if (response.Length == 0)
            throw new InvalidOperationException($"Komorebi did not reply to {request.Type}.");
        return Encoding.UTF8.GetString(response.GetBuffer().AsSpan(0, (int)response.Length));
    }
}
