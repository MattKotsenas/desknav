using System.Diagnostics;

namespace Desknav.App.DesktopRules;

internal class KomorebiClient
{
    internal virtual async Task<string> RunAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        deadline.Token.ThrowIfCancellationRequested();

        var start = new ProcessStartInfo("komorebic.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start komorebic.");
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"komorebic {arguments[0]} timed out.");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"komorebic {arguments[0]} exited with code {process.ExitCode}: {await error}");

        return await output;
    }
}
