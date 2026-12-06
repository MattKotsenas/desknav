using System.Collections.Concurrent;
using System.Diagnostics;

using Akka.Actor;
using Akka.Configuration;
using Akka.Dispatch;
using Akka.Dispatch.MessageQueues;

namespace Desknav.ControlPlane.Diagnostics;

// Only the debug actor graph selects this unbounded FIFO mailbox.
public sealed class TraceMailbox(Settings settings, Config config) : MailboxType(settings, config)
{
    public override IMessageQueue Create(IActorRef owner, ActorSystem system) => new TraceMessageQueue();
}

internal sealed class TraceMessageQueue : IMessageQueue, IUnboundedMessageQueueSemantics
{
    // Akka invokes the actor synchronously on the dequeue thread before handling
    // the next message. Do not change Activity.Current in the queue.
    [ThreadStatic]
    private static Dequeued? _dequeued;

    private readonly ConcurrentQueue<Entry> _queue = new();

    public bool HasMessages => !_queue.IsEmpty;

    public int Count => _queue.Count;

    public void Enqueue(IActorRef receiver, Envelope envelope) =>
        _queue.Enqueue(new Entry(receiver, envelope, DesknavTrace.Parent, Stopwatch.GetTimestamp()));

    public bool TryDequeue(out Envelope envelope)
    {
        _dequeued = null;
        if (!_queue.TryDequeue(out var item))
        {
            envelope = default;
            return false;
        }

        if (item.Parent != default)
        {
            _dequeued = new Dequeued(item.Receiver, item.Envelope.Message,
                new DesknavTrace.DeliveryTrace(item.Parent, Stopwatch.GetElapsedTime(item.EnqueuedAt)));
        }
        envelope = item.Envelope;
        return true;
    }

    internal static DesknavTrace.DeliveryTrace? Take(IActorRef receiver, object message)
    {
        var next = _dequeued;
        _dequeued = null;
        return next is { } entry && Equals(entry.Receiver, receiver) && ReferenceEquals(entry.Message, message)
            ? entry.Trace
            : null;
    }

    public void CleanUp(IActorRef owner, IMessageQueue deadletters)
    {
        while (_queue.TryDequeue(out var item))
            deadletters.Enqueue(owner, item.Envelope);
    }

    private readonly record struct Entry(IActorRef Receiver, Envelope Envelope, ActivityContext Parent, long EnqueuedAt);

    private readonly record struct Dequeued(IActorRef Receiver, object Message, DesknavTrace.DeliveryTrace Trace);
}
