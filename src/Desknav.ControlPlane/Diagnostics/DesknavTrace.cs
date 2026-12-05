using System.Diagnostics;

namespace Desknav.ControlPlane.Diagnostics;

public static class DesknavTrace
{
    public const string SourceName = "Desknav";

    private static readonly ActivitySource Source = new(SourceName);
    private static readonly AsyncLocal<DeliveryTrace?> Delivery = new();

    public static bool Enabled => Source.HasListeners();

    public static ActivityContext Parent => Activity.Current?.Context ?? Delivery.Value?.Parent ?? default;

    public static Activity? StartActivation() => Source.StartActivity("desknav.activation");

    public static Activity? Start(string name) =>
        Start(name, Parent, Activity.Current is null ? Delivery.Value?.QueueWait : null);

    public static Activity? Start(string name, ActivityContext parent, TimeSpan? queueWait = null)
    {
        if (parent == default)
            return null;

        var span = Source.StartActivity(name, ActivityKind.Internal, parent);
        if (span is not null && queueWait is { } wait)
            span.SetTag("desknav.queue.wait_ms", wait.TotalMilliseconds);
        return span;
    }

    internal static DeliveryTrace? CurrentDelivery => Delivery.Value;

    public static void Fail(Activity? span, Exception failure)
    {
        if (span is null)
            return;
        span.SetTag("error.type", failure.GetType().FullName);
        span.SetStatus(ActivityStatusCode.Error);
    }

    internal static DeliveryTrace? SetDelivery(DeliveryTrace? delivery)
    {
        var previous = Delivery.Value;
        Delivery.Value = delivery;
        return previous;
    }

    internal readonly record struct DeliveryTrace(ActivityContext Parent, TimeSpan QueueWait);
}
