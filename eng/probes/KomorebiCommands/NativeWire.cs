using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static partial class NativeWire
{
    private const int IoPending = 997;

    // Use an event for native completion, not SocketAsyncEventArgs or a .NET I/O callback.
    internal static unsafe (int Bytes, bool Pending) Send(Socket socket, ReadOnlySpan<byte> payload, SafeWaitHandle completion)
    {
        fixed (byte* data = payload)
        {
            var buffer = new WsaBuffer { Length = (uint)payload.Length, Buffer = data };
            var overlapped = new NativeOverlapped { EventHandle = completion.DangerousGetHandle() };
            var result = WSASend(socket.SafeHandle, &buffer, 1, out var transferred, 0, &overlapped, 0);
            if (result == 0)
                return ((int)transferred, false);

            var error = WSAGetLastError();
            if (error != IoPending)
                throw new SocketException(error);
            if (!WSAGetOverlappedResult(socket.SafeHandle, &overlapped, out transferred, true, out _))
                throw new SocketException(WSAGetLastError());
            return ((int)transferred, true);
        }
    }

    internal static void ShutdownSend(Socket socket)
    {
        if (shutdown(socket.SafeHandle, (int)SocketShutdown.Send) != 0)
            throw new SocketException(WSAGetLastError());
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WsaBuffer
    {
        internal uint Length;
        internal byte* Buffer;
    }

    [LibraryImport("Ws2_32.dll")]
    private static unsafe partial int WSASend(SafeSocketHandle socket, WsaBuffer* buffers, uint count,
        out uint transferred, uint flags, NativeOverlapped* overlapped, nint callback);

    [LibraryImport("Ws2_32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool WSAGetOverlappedResult(SafeSocketHandle socket, NativeOverlapped* overlapped,
        out uint transferred, [MarshalAs(UnmanagedType.Bool)] bool wait, out uint flags);

    [LibraryImport("Ws2_32.dll")]
    private static partial int WSAGetLastError();

    [LibraryImport("Ws2_32.dll")]
    private static partial int shutdown(SafeSocketHandle socket, int how);
}
