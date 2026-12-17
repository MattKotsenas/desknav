using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;

namespace Desknav.App;

internal interface IRexTransport : IDisposable
{
    Task<string> SendAsync(string request, CancellationToken stopping);
    void Reset();
}

internal sealed class RexDispatch(IWindowSweepSurface desktop, IRexTransport transport) : IDisposable
{
    private (uint ProcessId, string ClientId)? _cachedClient;

    internal async Task<bool> TryRunAsync(KeyboardCommand.RexAction command, CancellationToken stopping)
    {
        if (desktop.GetForeground() is not { } target || target.Handle != command.Window)
            return false;

        string? client;
        if (_cachedClient is { } cached && cached.ProcessId == target.ProcessId)
        {
            client = cached.ClientId;
        }
        else
        {
            using (DesknavTrace.Start("desknav.rex.client_lookup"))
            {
                var clients = await transport.SendAsync("list", stopping);
                client = FindAppClient(clients, target.ProcessId);
            }
            if (client is null)
                return false;

            _cachedClient = (target.ProcessId, client);
            if (desktop.GetForeground() != target)
                return false;
        }

        try
        {
            using (DesknavTrace.Start("desknav.rex.action"))
                await transport.SendAsync($"do {client} {command.Action}", stopping);
            return true;
        }
        catch
        {
            _cachedClient = null;
            transport.Reset();
            throw;
        }
    }

    internal void Reset()
    {
        _cachedClient = null;
        transport.Reset();
    }

    public void Dispose() => transport.Dispose();

    private static string? FindAppClient(string json, uint processId)
    {
        var clients = JsonSerializer.Deserialize<ClientList>(json)?.Clients
            ?? throw new JsonException("Rex client list is missing clients.");
        string? match = null;
        foreach (var client in clients)
        {
            if (client is not { State: "connected", Info.Kind: "app", Principal.Kind: "windows_peer" } ||
                client.Principal.Pid != processId)
                continue;

            if (match is not null || string.IsNullOrWhiteSpace(client.Id))
                return null;

            match = client.Id;
        }

        return match;
    }

    private sealed record ClientList([property: JsonPropertyName("clients")] Client?[]? Clients);
    private sealed record Client(
        [property: JsonPropertyName("connection_state")] string? State,
        [property: JsonPropertyName("info")] ClientInfo? Info,
        [property: JsonPropertyName("principal")] ClientPrincipal? Principal,
        [property: JsonPropertyName("client_id")] string? Id);
    private sealed record ClientInfo([property: JsonPropertyName("kind")] string? Kind);
    private sealed record ClientPrincipal(
        [property: JsonPropertyName("kind")] string? Kind,
        [property: JsonPropertyName("pid")] uint? Pid);

    internal sealed class RexCommandException(string message) : Exception(message);
}

internal sealed class RexProcessTransport : IRexTransport
{
    internal static readonly TimeSpan MaxIdle = TimeSpan.FromMinutes(4);

    private readonly TimeProvider _time;
    private readonly Func<ProcessStartInfo> _createStartInfo;
    private readonly Lock _gate = new();
    private DateTimeOffset _lastActivity;

    public RexProcessTransport(TimeProvider time) : this(time, CreateDefaultStartInfo)
    {
    }

    internal RexProcessTransport(TimeProvider time, Func<ProcessStartInfo> createStartInfo)
    {
        _time = time;
        _createStartInfo = createStartInfo;
    }

    private const string LoopScript = """
        while true do
          local line = io.read("*l")
          if not line then break end
          local ok, res
          if line == "list" then
            ok, res = pcall(rex.call, "client.list")
            if ok then res = rex.json.encode(res) end
          else
            local cid, action = line:match("^do%s+(%S+)%s+(%S+)$")
            if cid then
              ok, res = pcall(rex.call, "client.perform", { client_id = cid, action = action, timeout_ms = 3000 })
              if ok then res = "" end
            else
              ok, res = false, "invalid request"
            end
          end
          io.write((ok and "OK " or "ERR ") .. tostring(res):gsub("[\r\n]+", " ") .. "\n")
          io.flush()
        end
        """;

    private Process? _process;
    private string? _lastError;

    public async Task<string> SendAsync(string request, CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        RecycleIfIdle();
        var process = EnsureStarted();
        // Anonymous pipe reads on Windows ignore CancellationToken until the pipe closes.
        using var cancel = stopping.Register(() => TearDown(forceKill: true));
        try
        {
            await process.StandardInput.WriteLineAsync(request.AsMemory(), stopping);
            await process.StandardInput.FlushAsync(stopping);
            var line = await process.StandardOutput.ReadLineAsync(stopping);
            stopping.ThrowIfCancellationRequested();
            if (line is null)
            {
                var detail = Volatile.Read(ref _lastError);
                Reset();
                throw new RexDispatch.RexCommandException(string.IsNullOrWhiteSpace(detail)
                    ? "Rex CLI closed its output stream."
                    : $"Rex CLI exited: {detail}");
            }

            if (line.StartsWith("OK ", StringComparison.Ordinal))
            {
                RecordActivity();
                return line[3..];
            }
            if (line == "OK")
            {
                RecordActivity();
                return "";
            }

            Reset();
            var error = line.StartsWith("ERR ", StringComparison.Ordinal)
                ? line[4..]
                : $"Unexpected Rex CLI response: {line}";
            throw new RexDispatch.RexCommandException(error);
        }
        catch (Exception) when (stopping.IsCancellationRequested)
        {
            TearDown(forceKill: true);
            throw new OperationCanceledException(stopping);
        }
        catch (IOException)
        {
            Reset();
            throw;
        }
    }

    public void Reset() => TearDown(forceKill: false);

    public void Dispose() => TearDown(forceKill: false);

    private void RecycleIfIdle()
    {
        bool stale;
        lock (_gate)
            stale = _process is not null && _lastActivity != default && _time.GetUtcNow() - _lastActivity > MaxIdle;
        if (stale)
            TearDown(forceKill: false);
    }

    private void RecordActivity()
    {
        lock (_gate)
            _lastActivity = _time.GetUtcNow();
    }

    private void TearDown(bool forceKill)
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
            _lastActivity = default;
            Volatile.Write(ref _lastError, null);
        }

        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
            {
                if (forceKill)
                {
                    process.Kill();
                    process.WaitForExit(200);
                }
                else
                {
                    process.StandardInput.Close();
                    if (!process.WaitForExit(200))
                    {
                        process.Kill();
                        process.WaitForExit(200);
                    }
                }
            }
        }
        finally
        {
            process.Dispose();
        }
    }

    private Process EnsureStarted()
    {
        lock (_gate)
        {
            if (_process is { HasExited: false })
                return _process;
        }

        Reset();
        var process = Process.Start(_createStartInfo())
            ?? throw new InvalidOperationException("Could not start Rex CLI.");
        process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
                Volatile.Write(ref _lastError, args.Data);
        };
        process.BeginErrorReadLine();
        lock (_gate)
        {
            _process = process;
            _lastActivity = _time.GetUtcNow();
        }

        return process;
    }

    internal static string ResolveExecutable(string localAppData, Func<string, bool>? fileExists = null)
    {
        var exists = fileExists ?? File.Exists;
        var rexRoot = Path.Combine(localAppData, "Superlogical", "Rex");
        var cli = Path.Combine(rexRoot, "bin", "rex.exe");
        if (exists(cli))
            return cli;

        var legacy = Path.Combine(rexRoot, "rex.com");
        return exists(legacy) ? legacy : cli;
    }

    private static ProcessStartInfo CreateDefaultStartInfo()
    {
        var executable = ResolveExecutable(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // Use the local named pipe, not a target inherited from a terminal.
        start.Environment.Remove("REX_SERVER");
        start.ArgumentList.Add("--autostart=false");
        start.ArgumentList.Add("do");
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(LoopScript);
        return start;
    }
}
