using System.Diagnostics;
using System.Threading.Channels;

using Desknav.ControlPlane;

namespace Desknav.App;

/// <summary>
/// Runs only while a pointer control requests output. Held controls publish the
/// latest intent, so delayed work cannot replay a movement that already ended.
/// Clicks and the first wheel notch are discrete gestures and must not coalesce.
/// </summary>
internal sealed class PointerOutput(KeyboardDesktop desktop)
{
    private const PointerControl Continuous = PointerControl.Movement | PointerControl.Wheel;
    private static readonly PointerControl[] WheelDirections =
        [PointerControl.WheelUp, PointerControl.WheelDown, PointerControl.WheelLeft, PointerControl.WheelRight];
    private static readonly TimeSpan MotionInterval = TimeSpan.FromMilliseconds(8);
    private static readonly TimeSpan WheelInterval = TimeSpan.FromMilliseconds(50);
    private readonly Channel<KeyboardCommand?> _wake = Channel.CreateUnbounded<KeyboardCommand?>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private Motion _motion = new(PointerControl.None, 0);

    // Called by the hook, which is the sole writer. Channel continuations run
    // asynchronously; publishing never invokes a Windows effect on the hook.
    internal void Publish(PointerControl held, KeyboardCommand? gesture)
    {
        held &= Continuous | PointerControl.Slow | PointerControl.Fine;
        var previous = _motion;
        if (held != previous.Held)
        {
            var since = (previous.Held & PointerControl.Movement) != 0
                ? previous.MoveSince
                : Stopwatch.GetTimestamp();
            Volatile.Write(ref _motion, new Motion(held, since));
        }

        if (gesture is not null || ((previous.Held & Continuous) == 0 && (held & Continuous) != 0))
            _wake.Writer.TryWrite(gesture);
    }

    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        var lastWheel = new long[WheelDirections.Length];
        while (!stoppingToken.IsCancellationRequested)
        {
            while (!stoppingToken.IsCancellationRequested && _wake.Reader.TryRead(out var gesture))
            {
                switch (gesture)
                {
                    case KeyboardCommand.PointAtHint point:
                        desktop.PointAt(point.Point);
                        break;
                    case KeyboardCommand.Click click:
                        desktop.ClickPointer(click.Right);
                        break;
                    case KeyboardCommand.Scroll scroll:
                        desktop.ScrollPointer(scroll.Direction);
                        lastWheel[Array.IndexOf(WheelDirections, scroll.Direction)] = Stopwatch.GetTimestamp();
                        break;
                }
            }

            stoppingToken.ThrowIfCancellationRequested();
            var motion = Volatile.Read(ref _motion);
            var held = motion.Held;
            if ((held & Continuous) == 0)
            {
                await _wake.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false);
                continue;
            }

            if ((held & PointerControl.Movement) != 0)
            {
                var age = Stopwatch.GetElapsedTime(motion.MoveSince).TotalMilliseconds;
                var step = 1 + (int)Math.Min(11, 11 * age / 700);
                if ((held & PointerControl.Slow) != 0)
                    step = Math.Max(1, (int)Math.Round(step * 0.4, MidpointRounding.AwayFromZero));
                if ((held & PointerControl.Fine) != 0)
                    step = Math.Max(1, (int)Math.Round(step * 0.1, MidpointRounding.AwayFromZero));
                var x = Offset(held, PointerControl.Right, PointerControl.Left, step);
                var y = Offset(held, PointerControl.Down, PointerControl.Up, step);
                if ((x != 0 || y != 0) && ReferenceEquals(motion, Volatile.Read(ref _motion)))
                    desktop.MovePointer(x, y);
            }

            for (var i = 0; i < WheelDirections.Length; i++)
            {
                var direction = WheelDirections[i];
                if ((Volatile.Read(ref _motion).Held & direction) != 0
                    && lastWheel[i] != 0 && Stopwatch.GetElapsedTime(lastWheel[i]) >= WheelInterval)
                {
                    desktop.ScrollPointer(direction);
                    lastWheel[i] = Stopwatch.GetTimestamp();
                }
            }

            await Task.Delay(MotionInterval, stoppingToken).ConfigureAwait(false);
        }
    }

    private static int Offset(PointerControl held, PointerControl positive, PointerControl negative, int step) =>
        ((held & positive) != 0 ? step : 0) - ((held & negative) != 0 ? step : 0);

    private sealed record Motion(PointerControl Held, long MoveSince);
}
