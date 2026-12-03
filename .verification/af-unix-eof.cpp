#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <afunix.h>
#include <windows.h>

#include <array>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <random>
#include <thread>

constexpr char payload[] = "{\"type\":\"State\"}\n";
constexpr int length = sizeof(payload) - 1;
constexpr unsigned trials = 32000;

static void check(bool ok, const char* operation)
{
    if (!ok) {
        std::fprintf(stderr, "%s failed, Winsock=%d Win32=%lu\n",
            operation, WSAGetLastError(), GetLastError());
        std::exit(2);
    }
}

static SOCKET new_socket()
{
    auto fd = WSASocketW(AF_UNIX, SOCK_STREAM, 0, nullptr, 0, WSA_FLAG_OVERLAPPED);
    check(fd != INVALID_SOCKET, "WSASocketW(AF_UNIX)");
    return fd;
}

enum class End { eof, timed_out_but_eof_ready, timed_out_without_readability };

struct Observation {
    End end;
    int timeout;
};

static Observation receive(SOCKET listener, int milliseconds)
{
    auto peer = accept(listener, nullptr, nullptr);
    check(peer != INVALID_SOCKET, "accept");
    check(setsockopt(peer, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&milliseconds),
        sizeof(milliseconds)) == 0, "setsockopt SO_RCVTIMEO");

    char bytes[length];
    for (int n = 0; n < length;) {
        int read = recv(peer, bytes + n, length - n, 0);
        check(read > 0, "recv payload");
        n += read;
    }
    check(std::memcmp(bytes, payload, length) == 0, "match full payload");

    char byte;
    int final = recv(peer, &byte, 1, 0);
    End end = End::eof;
    if (final != 0) {
        check(final == SOCKET_ERROR && WSAGetLastError() == WSAETIMEDOUT, "recv EOF");
        fd_set readable;
        FD_ZERO(&readable);
        FD_SET(peer, &readable);
        timeval zero{};
        int ready = select(0, &readable, nullptr, nullptr, &zero);
        check(ready >= 0, "select after timeout");
        end = ready == 0 ? End::timed_out_without_readability : End::timed_out_but_eof_ready;
        if (ready != 0)
            check(recv(peer, &byte, 1, MSG_PEEK) == 0, "prove readability is EOF");
    }
    closesocket(peer);
    return { end, milliseconds };
}

static bool send_payload(SOCKET client, bool overlapped, HANDLE event)
{
    if (!overlapped) {
        check(send(client, payload, length, 0) == length, "send");
        return false;
    }
    check(ResetEvent(event), "ResetEvent");
    WSAOVERLAPPED operation{};
    operation.hEvent = event;
    WSABUF buffer{length, const_cast<char*>(payload)};
    DWORD sent = 0;
    DWORD flags = 0;
    int result = WSASend(client, &buffer, 1, &sent, 0, &operation, nullptr);
    bool pending = result == SOCKET_ERROR;
    if (pending) {
        check(WSAGetLastError() == WSA_IO_PENDING, "WSASend");
        check(WSAGetOverlappedResult(client, &operation, &sent, TRUE, &flags), "WSAGetOverlappedResult");
    }
    check(sent == length, "complete native send");
    return pending;
}

int main()
{
    WSADATA wsadata{};
    check(WSAStartup(MAKEWORD(2, 2), &wsadata) == 0, "WSAStartup");
    auto listener = new_socket();
    sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    std::snprintf(addr.sun_path, sizeof(addr.sun_path), "dn-wsa-%lu.sock", GetCurrentProcessId());
    DeleteFileA(addr.sun_path);
    check(bind(listener, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) == 0, "bind");
    check(listen(listener, SOMAXCONN) == 0, "listen");
    auto done = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    auto sent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    check(done && sent, "CreateEventW");
    Observation observation{};
    std::thread reader([&] {
        for (unsigned i = 0; i < trials; ++i) {
            observation = receive(listener, (i % 2 == 0) ? 100 : 1000);
            check(SetEvent(done), "signal observation");
        }
    });

    std::minstd_rand random{2468};
    std::array<std::array<unsigned, 3>, 2> stats{};
    unsigned pending = 0;
    for (unsigned i = 0; i < trials; ++i) {
        auto client = new_socket();
        check(connect(client, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) == 0, "connect");
        bool overlapped = (random() % 2) != 0;
        pending += send_payload(client, overlapped, sent);
        check(shutdown(client, SD_SEND) == 0, "shutdown(SD_SEND)");

        // Keep the socket open until the peer has observed EOF or timed out.
        check(WaitForSingleObject(done, 3000) == WAIT_OBJECT_0, "wait for peer");
        ++stats[overlapped][static_cast<unsigned>(observation.end)];
        if (observation.end != End::eof)
            std::printf("trial %u: overlapped=%d timeout=%d end=%d\n", i + 1, overlapped,
                observation.timeout, static_cast<int>(observation.end));
        closesocket(client);
    }

    reader.join();
    for (unsigned overlapped = 0; overlapped <= 1; ++overlapped)
        std::printf("::notice::Pure Winsock %s: %u EOF, %u timeouts followed by immediate EOF, %u timeouts not readable\n",
            overlapped ? "WSASend(overlapped)" : "send", stats[overlapped][0], stats[overlapped][1], stats[overlapped][2]);
    std::printf("::notice::WSASend returned WSA_IO_PENDING %u times\n", pending);
    CloseHandle(sent);
    CloseHandle(done);
    closesocket(listener);
    DeleteFileA(addr.sun_path);
    WSACleanup();
}
