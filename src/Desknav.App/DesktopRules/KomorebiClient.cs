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
        var exchange = Task.Run(() => Exchange(request, token), token);
        try
        {
            return await exchange.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (token.IsCancellationRequested &&
            ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // The deadline is independent of worker admission and native socket cleanup.
            _ = ObserveCompletionAsync(exchange);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"Komorebi {request.Type} timed out; its outcome is unknown.", ex);
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"Komorebi {request.Type} socket error: {ex.SocketErrorCode}.", ex);
        }
    }

    private static async Task ObserveCompletionAsync(Task exchange) =>
        await exchange.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private string Exchange(KomorebiRequest request, CancellationToken token)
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

        // Windows AF_UNIX can lose the peer's end-of-stream signal after async
        // connect or send. Use blocking calls on a worker and frame with LF.
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var abort = token.UnsafeRegister(static state =>
            ThreadPool.UnsafeQueueUserWorkItem(static peer => peer.Close(0), (Socket)state!, preferLocal: false), socket);
        token.ThrowIfCancellationRequested();
        socket.Connect(endpoint);
        var pending = request.Encode().Span;
        while (!pending.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var sent = socket.Send(pending, SocketFlags.None);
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
            Span<byte> responseByte = stackalloc byte[1];
            var read = socket.Receive(responseByte, SocketFlags.None);
            token.ThrowIfCancellationRequested();
            if (read != 0)
                throw new InvalidOperationException($"Unexpected reply to Komorebi {request.Type}.");
            return string.Empty;
        }

        using var response = new MemoryStream();
        Span<byte> buffer = stackalloc byte[4096];
        int received;
        while ((received = socket.Receive(buffer, SocketFlags.None)) != 0)
            response.Write(buffer[..received]);

        token.ThrowIfCancellationRequested();
        if (response.Length == 0)
            throw new InvalidOperationException($"Komorebi did not reply to {request.Type}.");
        return Encoding.UTF8.GetString(response.GetBuffer().AsSpan(0, (int)response.Length));
    }
}
