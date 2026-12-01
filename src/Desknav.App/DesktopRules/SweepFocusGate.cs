namespace Desknav.App.DesktopRules;

// Coordinates Desknav dispatch with temporary sweep focus. Komorebi still resolves focus independently.
internal sealed class SweepFocusGate
{
    private int _entered;

    internal bool TryEnter() => Interlocked.CompareExchange(ref _entered, 1, 0) == 0;

    internal void Exit() => Volatile.Write(ref _entered, 0);
}
