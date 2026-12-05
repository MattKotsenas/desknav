using System.Diagnostics;
using System.ComponentModel;
using System.Threading.Channels;

using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;

using Microsoft.Extensions.Logging;

namespace Desknav.App;

/// <summary>
/// Executes pointer gestures in order and samples only the latest held intent.
/// Discrete gestures cannot coalesce; stopped movement must not be replayed.
/// </summary>
internal sealed partial class PointerOutput(
    KeyboardDesktop desktop, ILogger log, TimeProvider clock, Action<TargetDiscoveryRequestId> dismissHint)
{
    private const PointerControl Continuous = PointerControl.Movement | PointerControl.Wheel;
    private static readonly PointerControl[] WheelDirections =
        [PointerControl.WheelUp, PointerControl.WheelDown, PointerControl.WheelLeft, PointerControl.WheelRight];
    private static readonly TimeSpan MotionInterval = TimeSpan.FromMilliseconds(8);
    private static readonly TimeSpan WheelInterval = TimeSpan.FromMilliseconds(50);
    private readonly Channel<Gesture> _wake = Channel.CreateUnbounded<Gesture>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private PointerState _state = new(PointerControl.None, null);

    // The hook is the sole writer. Publish an initial notch before making its
    // hold visible; signal again after a state change in case the worker slept.
    internal void Publish(PointerControl held, KeyboardCommand? gesture)
    {
        if (gesture is not null)
        {
            var parent = DesknavTrace.Parent;
            _wake.Writer.TryWrite(new Gesture(gesture, parent, parent == default ? 0 : clock.GetTimestamp()));
        }

        held &= Continuous | PointerControl.Slow | PointerControl.Fine;
        var previous = _state;
        if (previous.Held == held)
            return;

        var movement = (held & PointerControl.Movement) != 0
            ? previous.Movement ?? new Movement(clock.GetTimestamp())
            : null;
        Volatile.Write(ref _state, new PointerState(held, movement));
        _wake.Writer.TryWrite(default);
    }

    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        var lastWheel = new long?[WheelDirections.Length];
        Movement? rejectedMovement = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            // Read before draining. A hold published after this snapshot
            // cannot emit until the next iteration drains its initial notch.
            var state = Volatile.Read(ref _state);
            while (!stoppingToken.IsCancellationRequested && _wake.Reader.TryRead(out var gesture))
            {
                switch (gesture.Command)
                {
                    case KeyboardCommand.PointAtHint point:
                        using (var span = DesknavTrace.Start("desknav.hints.point",
                            gesture.Parent, gesture.Parent == default ? null : clock.GetElapsedTime(gesture.EnqueuedAt)))
                        {
                            if (!TrySend(() => desktop.PointAt(point.Point)))
                                span?.SetTag("desknav.outcome", "rejected");
                            dismissHint(point.RequestId);
                        }
                        break;
                    case KeyboardCommand.Click click:
                        TrySend(() => desktop.ClickPointer(click.Right));
                        break;
                    case KeyboardCommand.Scroll scroll:
                        var index = Array.IndexOf(WheelDirections, scroll.Direction);
                        lastWheel[index] = SendWheel(scroll.Direction);
                        break;
                }
            }

            stoppingToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(state, Volatile.Read(ref _state)))
                continue;

            var held = state.Held;
            var needsTick = false;
            if (state.Movement is { } movement && movement != rejectedMovement)
            {
                var age = clock.GetElapsedTime(movement.Since).TotalMilliseconds;
                var step = 1 + (int)Math.Min(11, 11 * age / 700);
                if ((held & PointerControl.Slow) != 0)
                    step = Math.Max(1, (int)Math.Round(step * 0.4, MidpointRounding.AwayFromZero));
                if ((held & PointerControl.Fine) != 0)
                    step = Math.Max(1, (int)Math.Round(step * 0.1, MidpointRounding.AwayFromZero));
                var x = Offset(held, PointerControl.Right, PointerControl.Left, step);
                var y = Offset(held, PointerControl.Down, PointerControl.Up, step);
                if (x != 0 || y != 0)
                {
                    if (CanContinue(state) && !TrySend(() => desktop.MovePointer(x, y)))
                        rejectedMovement = movement;
                    needsTick = movement != rejectedMovement;
                }
            }

            for (var i = 0; i < WheelDirections.Length; i++)
            {
                var direction = WheelDirections[i];
                if ((held & direction) == 0 || lastWheel[i] is not { } last)
                    continue;
                var due = clock.GetElapsedTime(last) >= WheelInterval;
                if (!CanContinue(state))
                    break;
                if (due)
                    lastWheel[i] = SendWheel(direction);
                needsTick |= lastWheel[i].HasValue;
            }

            if (needsTick && CanContinue(state))
                await Task.Delay(MotionInterval, clock, stoppingToken).ConfigureAwait(false);
            else if (ReferenceEquals(state, Volatile.Read(ref _state)))
                await _wake.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false);
        }

        bool CanContinue(PointerState state) =>
            !stoppingToken.IsCancellationRequested
            && ReferenceEquals(state, Volatile.Read(ref _state));

        long? SendWheel(PointerControl direction) =>
            TrySend(() => desktop.ScrollPointer(direction)) ? clock.GetTimestamp() : null;
    }

    private bool TrySend(Action send)
    {
        try
        {
            send();
            return true;
        }
        catch (Win32Exception error)
        {
            PointerEffectRejected(error);
            return false;
        }
    }

    private static int Offset(PointerControl held, PointerControl positive, PointerControl negative, int step) =>
        ((held & positive) != 0 ? step : 0) - ((held & negative) != 0 ? step : 0);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Windows rejected a Desknav pointer effect.")]
    private partial void PointerEffectRejected(Exception error);

    private readonly record struct Gesture(KeyboardCommand? Command, ActivityContext Parent, long EnqueuedAt);

    private sealed record PointerState(PointerControl Held, Movement? Movement);
    private sealed class Movement(long since)
    {
        public long Since { get; } = since;
    }
}
