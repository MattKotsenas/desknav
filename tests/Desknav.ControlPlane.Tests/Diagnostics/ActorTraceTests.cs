using System.Diagnostics;

using Akka.Actor;
using Akka.Configuration;

using Desknav.ControlPlane.Diagnostics;

namespace Desknav.ControlPlane.Tests.Diagnostics;

public sealed class ActorTraceTests
{
    [Fact]
    public async Task OverlappingActivationsKeepTheirOwnTraceThroughForwardAndAsyncReply()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DesknavTrace.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var system = ActorSystem.Create("actor-trace-test", ConfigurationFactory.ParseString($$"""
            trace-mailbox.mailbox-type = "{{typeof(TraceMailbox).AssemblyQualifiedName}}"
            akka.actor.deployment {
              "/runtime" { mailbox = trace-mailbox }
              "/runtime/**" { mailbox = trace-mailbox }
            }
            """));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = system.ActorOf(Props.Create(() => new Pipeline(ready)), "runtime");
        // Akka buffers sends to a child that has not been started yet outside its mailbox.
        await ready.Task.WaitAsync(timeout.Token);
        var first = Dispatch(pipeline);
        var second = Dispatch(pipeline);

        try
        {
            Assert.NotEqual(first.Root.TraceId, second.Root.TraceId);
            await first.Entered.Task.WaitAsync(timeout.Token);
            await second.Entered.Task.WaitAsync(timeout.Token);

            second.Release.SetResult();
            var secondResult = await second.Result.Task.WaitAsync(timeout.Token);
            Assert.False(first.Result.Task.IsCompleted);
            first.Release.SetResult();
            var firstResult = await first.Result.Task.WaitAsync(timeout.Token);

            foreach (var (round, result) in new[] { (first, firstResult), (second, secondResult) })
            {
                Assert.Equal(round.Root.TraceId, result.TraceId);
                Assert.NotEqual(default, result.WorkSpanId);
                Assert.Equal(result.WorkSpanId, result.ParentSpanId);
                Assert.True(result.QueueWait >= 0);
            }

            var unrelated = new TaskCompletionSource<ActivityContext>(TaskCreationOptions.RunContinuationsAsynchronously);
            pipeline.Tell(new ReadParent(unrelated));
            Assert.Equal(default, await unrelated.Task.WaitAsync(timeout.Token));
        }
        finally
        {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
            await system.Terminate();
        }
    }

    private static Round Dispatch(IActorRef actor)
    {
        using var activation = DesknavTrace.StartActivation();
        Assert.NotNull(activation);
        var round = new Round(activation.Context,
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously));
        actor.Tell(new Request(round.Entered, round.Release.Task, round.Result), actor);
        return round;
    }

    private sealed record Round(ActivityContext Root, TaskCompletionSource Entered, TaskCompletionSource Release,
        TaskCompletionSource<Observation> Result);

    private sealed record Request(TaskCompletionSource Entered, Task Release, TaskCompletionSource<Observation> Result);

    private sealed record Reply(ActivitySpanId WorkSpanId, TaskCompletionSource<Observation> Result);

    private sealed record ReadParent(TaskCompletionSource<ActivityContext> Result);

    private sealed record Observation(ActivityTraceId TraceId, ActivitySpanId ParentSpanId, ActivitySpanId WorkSpanId, double QueueWait);

    private sealed class Pipeline : TraceableActor
    {
        public Pipeline(TaskCompletionSource ready)
        {
            var worker = Context.ActorOf(Props.Create(() => new Worker(ready)), "worker");
            Receive<Request>(worker.Forward);
            ReceiveAsync<Reply>(async reply =>
            {
                await Task.Yield();
                using var span = DesknavTrace.Start("desknav.test.apply");
                reply.Result.SetResult(new Observation(span?.TraceId ?? default, span?.ParentSpanId ?? default,
                    reply.WorkSpanId, (double?)span?.GetTagItem("desknav.queue.wait_ms") ?? -1));
            });
            Receive<ReadParent>(read => read.Result.SetResult(DesknavTrace.Parent));
        }
    }

    private sealed class Worker : TraceableActor
    {
        public Worker(TaskCompletionSource ready)
        {
            Receive<Request>(request =>
            {
                using var span = DesknavTrace.Start("desknav.test.work");
                var workSpanId = span?.SpanId ?? default;
                Task.Run(async () =>
                {
                    await request.Release;
                    return new Reply(workSpanId, request.Result);
                }).PipeTo(Sender, Self);
                request.Entered.SetResult();
            });
            ready.SetResult();
        }
    }
}
