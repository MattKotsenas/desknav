using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

namespace Desknav.App;

internal sealed class RexDispatch(
    IWindowSweepSurface desktop, Func<CancellationToken, string[], Task<string>> run)
{
    internal RexDispatch(IWindowSweepSurface desktop) : this(desktop, RunAsync)
    {
    }

    internal async Task<bool> TryRunAsync(KeyboardCommand.RexAction command, CancellationToken stopping)
    {
        if (desktop.GetForeground() is not { } target || target.Handle != command.Window ||
            !IsOnlyRexWindow(target))
            return false;

        var clients = await run(stopping, ["client", "ls", "--json"]);
        if (FindAppClient(clients, target.ProcessId) is not { } client ||
            !IsOnlyRexWindow(target) || desktop.GetForeground() != target)
            return false;

        await run(stopping, ["-C", client, "do", command.Action]);
        return true;
    }

    // A Rex client ID identifies a process, not a desktop window. Don't use
    // titles or the server's active tab to choose among windows.
    private bool IsOnlyRexWindow(SweepWindowIdentity target) =>
        desktop.Enumerate().Where(window => window.Identity.ProcessId == target.ProcessId &&
                window.Visible && !window.Child && !window.ToolWindow && !window.NoActivate)
            .Select(static window => window.Identity)
            .SequenceEqual([target]);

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

    private static async Task<string> RunAsync(CancellationToken stopping, string[] arguments)
    {
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Superlogical", "Rex", "rex.com");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // Use the local named pipe, not a target inherited from a terminal.
        start.Environment.Remove("REX_SERVER");
        start.ArgumentList.Add("--autostart=false");
        start.ArgumentList.Add("--timeout");
        start.ArgumentList.Add("3s");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        stopping.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start rex.com.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(stopping);
            var error = process.StandardError.ReadToEndAsync(stopping);
            await process.WaitForExitAsync(stopping);
            if (process.ExitCode != 0)
                throw new RexCommandException($"rex.com exited with code {process.ExitCode}: {await error}");
            return await output;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            if (!process.HasExited)
                process.Kill();
            throw;
        }
    }

    internal sealed class RexCommandException(string message) : Exception(message);
}
