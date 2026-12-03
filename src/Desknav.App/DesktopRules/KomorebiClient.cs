using System.IO;
using System.Net.Sockets;
using System.Text;

namespace Desknav.App.DesktopRules;

internal class KomorebiClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private readonly TimeProvider _time;
    private readonly UnixDomainSocketEndPoint _endpoint;

    public KomorebiClient(TimeProvider time)
        : this(time, new UnixDomainSocketEndPoint(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "komorebi", "komorebi.sock")))
    {
    }

    internal KomorebiClient(TimeProvider time, UnixDomainSocketEndPoint endpoint)
    {
        _time = time;
        _endpoint = endpoint;
    }

    internal virtual async Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        var request = KomorebiRequest.FromArguments(arguments);
        using var deadline = new LinkedDeadline(cancellationToken, RequestTimeout, _time);
        try
        {
            return await Task.Run(() => Exchange(request, deadline.Token), deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (deadline.Token.IsCancellationRequested &&
            ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"Komorebi {request.Type} timed out; its outcome is unknown.", ex);
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"Komorebi {request.Type} socket error: {ex.SocketErrorCode}.", ex);
        }
    }

    private string Exchange(KomorebiRequest request, CancellationToken token)
    {
        // Windows AF_UNIX can lose the peer's end-of-stream signal after async
        // connect or send. Use blocking calls on a worker and frame with LF.
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var abort = token.UnsafeRegister(static state => ((Socket)state!).Close(0), socket);
        token.ThrowIfCancellationRequested();
        socket.Connect(_endpoint);
        var pending = request.Encode().Span;
        while (!pending.IsEmpty)
        {
            var sent = socket.Send(pending, SocketFlags.None);
            if (sent == 0)
                throw new InvalidOperationException($"Komorebi closed the connection while sending {request.Type}.");
            pending = pending[sent..];
        }

        // Each connection carries one request. EOF sequences sends from the
        // keyboard actor; it is not an acknowledgement of command application.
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
