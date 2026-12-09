using System.Threading.Channels;

using Akka.Actor;

using Desknav.ControlPlane.Diagnostics;

namespace Desknav.ControlPlane.Tests;

internal sealed class RecordingActor : TraceableActor
{
    private readonly ChannelWriter<object> _writer;

    public RecordingActor(ChannelWriter<object> writer, Action<object>? observed = null)
    {
        _writer = writer;
        ReceiveAny(message =>
        {
            observed?.Invoke(message);
            using var span = observed is null ? null : DesknavTrace.Start("desknav.probe.hints.discovery-recorded");
            if (!_writer.TryWrite(message))
            {
                throw new InvalidOperationException(
                    "The test recorder rejected a message.");
            }
        });
    }

    public static Props CreateProps(ChannelWriter<object> writer, Action<object>? observed = null) =>
        Props.Create(() => new RecordingActor(writer, observed));

    public static Channel<object> CreateChannel(int capacity) =>
        Channel.CreateBounded<object>(
            new BoundedChannelOptions(capacity)
            {
                SingleReader = true,
                SingleWriter = true,
            });

    protected override void PostStop() => _writer.TryComplete();
}
