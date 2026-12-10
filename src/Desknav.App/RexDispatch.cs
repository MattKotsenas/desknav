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
        var process = EnsureStarted();
        try
        {
            await process.StandardInput.WriteLineAsync(request.AsMemory(), stopping);
            await process.StandardInput.FlushAsync(stopping);
            var line = await process.StandardOutput.ReadLineAsync(stopping);
            if (line is null)
            {
                var detail = Volatile.Read(ref _lastError);
                Reset();
                throw new RexDispatch.RexCommandException(string.IsNullOrWhiteSpace(detail)
                    ? "rex.com closed its output stream."
                    : $"rex.com exited: {detail}");
            }

            if (line.StartsWith("OK ", StringComparison.Ordinal))
                return line[3..];
            if (line == "OK")
                return "";

            Reset();
            var error = line.StartsWith("ERR ", StringComparison.Ordinal)
                ? line[4..]
                : $"Unexpected rex.com response: {line}";
            throw new RexDispatch.RexCommandException(error);
        }
        catch (OperationCanceledException)
        {
            Reset();
            throw;
        }
        catch (IOException)
        {
            Reset();
            throw;
        }
    }

    public void Reset()
    {
        var process = _process;
        _process = null;
        Volatile.Write(ref _lastError, null);
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(200))
                {
                    process.Kill();
                    process.WaitForExit(200);
                }
            }
        }
        finally
        {
            process.Dispose();
        }
    }

    public void Dispose() => Reset();

    private Process EnsureStarted()
    {
        if (_process is { HasExited: false })
            return _process;

        Reset();
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Superlogical", "Rex", "rex.com");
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

        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start rex.com.");
        process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
                Volatile.Write(ref _lastError, args.Data);
        };
        process.BeginErrorReadLine();
        _process = process;
        return process;
    }
}
