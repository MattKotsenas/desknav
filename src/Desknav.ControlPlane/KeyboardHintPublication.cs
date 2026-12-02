namespace Desknav.ControlPlane;

/// <summary>
/// Publishes only the map acknowledged by the overlay. The keyboard thread
/// binds it to its active round by request ID.
/// </summary>
internal sealed class KeyboardHintPublication
{
    private TargetMap? _confirmed;

    public TargetMap? Read() => Volatile.Read(ref _confirmed);

    public void Publish(TargetMap? map) => Volatile.Write(ref _confirmed, map);
}
