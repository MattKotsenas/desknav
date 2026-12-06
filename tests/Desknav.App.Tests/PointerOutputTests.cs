using System.Collections.Concurrent;
using System.ComponentModel;

using Desknav.ControlPlane;

using Microsoft.Extensions.Logging.Abstractions;

namespace Desknav.App.Tests;

public sealed class PointerOutputTests
{
    [Fact]
    public async Task ShutdownDoesNotSubmitDueWheelRepeatsAfterTheInFlightMove()
    {
        using var testTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(testTimeout.Token);
        using var desktop = new RecordingPointer();
        var clock = new ManualClock();
        var output = new PointerOutput(desktop, NullLogger.Instance, clock, _ => { });
        output.Publish(PointerControl.WheelUp, new KeyboardCommand.Scroll(PointerControl.WheelUp));
        var wheels = PointerControl.WheelUp | PointerControl.WheelLeft;
        output.Publish(wheels, new KeyboardCommand.Scroll(PointerControl.WheelLeft));
        output.Publish(wheels | PointerControl.Right, null);
        var worker = Task.Run(() => output.RunAsync(stop.Token), stop.Token);

        try
        {
            await desktop.MoveStarted.Task.WaitAsync(testTimeout.Token);
            Assert.Equal(["WheelUp", "WheelLeft"], desktop.Gestures);
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }
        finally
        {
            stop.Cancel();
            desktop.ReleaseMove.Set();
            await StopWorker(worker, stop.Token);
        }

        Assert.Equal(["WheelUp", "WheelLeft"], desktop.Gestures);
    }

    [Fact]
    public async Task RepressCannotEmitARepeatAheadOfTheNewInitialNotch()
    {
        using var testTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(testTimeout.Token);
        using var desktop = new RecordingPointer();
        using var beforeDueCheck = new ManualResetEventSlim();
        var checkingDue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualClock
        {
            BeforeFirstDueCheck = () =>
            {
                checkingDue.SetResult();
                if (!beforeDueCheck.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("The test did not release the wheel clock.");
            },
        };
        var output = new PointerOutput(desktop, NullLogger.Instance, clock, _ => { });
        output.Publish(PointerControl.WheelLeft, new KeyboardCommand.Scroll(PointerControl.WheelLeft));
        var worker = Task.Run(() => output.RunAsync(stop.Token), stop.Token);

        try
        {
            await checkingDue.Task.WaitAsync(testTimeout.Token);
            Assert.Equal(["WheelLeft"], desktop.Gestures);
            clock.Advance(TimeSpan.FromMilliseconds(100));
            output.Publish(PointerControl.None, new KeyboardCommand.Click(Right: false));
            output.Publish(PointerControl.WheelLeft, new KeyboardCommand.Scroll(PointerControl.WheelLeft));
            output.Publish(PointerControl.WheelLeft, new KeyboardCommand.Click(Right: true));
            beforeDueCheck.Set();

            await desktop.RightClicked.Task.WaitAsync(testTimeout.Token);
            Assert.Equal(["WheelLeft", "left-click", "WheelLeft", "right-click"], desktop.Gestures);
        }
        finally
        {
            stop.Cancel();
            beforeDueCheck.Set();
            await StopWorker(worker, stop.Token);
        }
    }

    [Fact]
    public async Task WindowsRejectingAnEffectDoesNotBlockTheNextGesture()
    {
        using var testTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(testTimeout.Token);
        using var desktop = new RecordingPointer { RejectWheel = true };
        var output = new PointerOutput(desktop, NullLogger.Instance, TimeProvider.System, _ => { });
        output.Publish(PointerControl.WheelDown, new KeyboardCommand.Scroll(PointerControl.WheelDown));
        output.Publish(PointerControl.None, Point);
        var worker = Task.Run(() => output.RunAsync(stop.Token), stop.Token);

        try
        {
            await desktop.Pointed.Task.WaitAsync(testTimeout.Token);
            Assert.Equal(["WheelDown", "point"], desktop.Gestures);
        }
        finally
        {
            stop.Cancel();
            await StopWorker(worker, stop.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HintDismissalWaitsForThePointAttemptBeforeTheNextGesture(bool rejectPoint)
    {
        using var testTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(testTimeout.Token);
        using var desktop = new RecordingPointer { BlockPoint = true, RejectPoint = rejectPoint };
        var dismissals = new ConcurrentQueue<TargetDiscoveryRequestId>();
        var output = new PointerOutput(desktop, NullLogger.Instance, TimeProvider.System, requestId =>
        {
            dismissals.Enqueue(requestId);
            desktop.Gestures.Enqueue("dismiss");
        });
        output.Publish(PointerControl.None, Point);
        output.Publish(PointerControl.None, new KeyboardCommand.Click(Right: true));
        var worker = Task.Run(() => output.RunAsync(stop.Token), stop.Token);

        try
        {
            await desktop.Pointed.Task.WaitAsync(testTimeout.Token);
            Assert.Equal(["point"], desktop.Gestures);
            Assert.Empty(dismissals);
            desktop.ReleaseMove.Set();

            await desktop.RightClicked.Task.WaitAsync(testTimeout.Token);
            Assert.Equal(["point", "dismiss", "right-click"], desktop.Gestures);
            Assert.Equal(Point.RequestId, Assert.Single(dismissals));
        }
        finally
        {
            stop.Cancel();
            desktop.ReleaseMove.Set();
            await StopWorker(worker, stop.Token);
        }
    }

    private static readonly KeyboardCommand.PointAtHint Point = new(
        TargetDiscoveryRequestId.New(), new PhysicalPoint(50, 50));

    private static async Task StopWorker(Task worker, CancellationToken token)
    {
        try
        {
            await worker.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        catch (OperationCanceledException error) when (error.CancellationToken == token)
        {
        }
    }

    private sealed class RecordingPointer : KeyboardDesktop, IDisposable
    {
        public ConcurrentQueue<string> Gestures { get; } = new();
        public TaskCompletionSource MoveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseMove { get; } = new();
        public TaskCompletionSource Pointed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RightClicked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RejectWheel { get; init; }
        public bool BlockPoint { get; init; }
        public bool RejectPoint { get; init; }

        internal override void MovePointer(int x, int y)
        {
            MoveStarted.TrySetResult();
            if (!ReleaseMove.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The test did not release the in-flight move.");
        }

        internal override void ScrollPointer(PointerControl direction)
        {
            Gestures.Enqueue(direction.ToString());
            if (RejectWheel)
                throw new Win32Exception(5);
        }

        internal override void ClickPointer(bool right)
        {
            Gestures.Enqueue(right ? "right-click" : "left-click");
            if (right)
                RightClicked.TrySetResult();
        }

        internal override void PointAt(PhysicalPoint point)
        {
            Gestures.Enqueue("point");
            Pointed.TrySetResult();
            if (BlockPoint && !ReleaseMove.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The test did not release the hint point.");
            if (RejectPoint)
                throw new Win32Exception(5);
        }

        public void Dispose() => ReleaseMove.Dispose();
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        private int _reads;

        public Action? BeforeFirstDueCheck { get; init; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            // For a wheel-only press, the worker records the initial notch
            // on the first read and checks the elapsed time on the second.
            if (BeforeFirstDueCheck is { } beforeCheck && Interlocked.Increment(ref _reads) == 2)
                beforeCheck();
            return Interlocked.Read(ref _ticks);
        }

        public void Advance(TimeSpan interval) => Interlocked.Add(ref _ticks, interval.Ticks);
    }
}
