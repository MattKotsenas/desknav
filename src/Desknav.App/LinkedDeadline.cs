namespace Desknav.App;

/// <summary>Owns a provider-backed timeout and its link to caller cancellation.</summary>
internal sealed class LinkedDeadline : IDisposable
{
    private readonly CancellationTokenSource _timeout;
    private readonly CancellationTokenSource _linked;

    public LinkedDeadline(CancellationToken cancellation, TimeSpan timeout, TimeProvider time)
    {
        _timeout = new CancellationTokenSource(timeout, time);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _timeout.Token);
    }

    public CancellationToken Token => _linked.Token;

    public void Cancel() => _linked.Cancel();

    public void Dispose()
    {
        _linked.Dispose();
        _timeout.Dispose();
    }
}
