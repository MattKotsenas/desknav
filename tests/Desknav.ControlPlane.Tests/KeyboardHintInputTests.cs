using Desknav.ControlPlane;

namespace Desknav.ControlPlane.Tests;

public sealed class KeyboardHintInputTests
{
    [Fact]
    public void OnlyAConfirmedMapForTheCurrentRoundCanSelect()
    {
        var keyboard = new KeyboardInput();
        var first = Open();
        var firstMap = Map(first.RequestId, 100);

        Assert.Equal(new KeyboardDecision(true), Tap(KeyboardKey.Other, 'a'));
        Assert.Equal(new KeyboardCommand.CloseHints(first.RequestId), Tap(KeyboardKey.Escape).Command);
        Assert.False(Tap(KeyboardKey.Other, 'a', firstMap).Swallow);

        var second = Open();
        var secondMap = Map(second.RequestId, 300);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Equal(new KeyboardDecision(true), Tap(KeyboardKey.Other, 'a', firstMap));

        var accepted = Tap(KeyboardKey.Other, 'a', secondMap);
        Assert.True(accepted.Swallow);
        Assert.Equal(new KeyboardCommand.PointAtHint(second.RequestId, new PhysicalPoint(310, 410)), accepted.Command);
        Assert.True(keyboard.InPointerMode);
        Assert.True(Tap(KeyboardKey.Escape).Swallow);
        Assert.False(keyboard.InPointerMode);
        Assert.False(Tap(KeyboardKey.Other, 'a', secondMap).Swallow);

        KeyboardCommand.OpenHints Open()
        {
            Assert.True(Tap(KeyboardKey.CapsLock).Swallow);
            Assert.True(Tap(KeyboardKey.Space).Swallow);
            var decision = Tap(KeyboardKey.F);
            Assert.True(decision.Swallow);
            return Assert.IsType<KeyboardCommand.OpenHints>(decision.Command);
        }

        KeyboardDecision Tap(KeyboardKey key, char label = default, TargetMap? map = null)
        {
            var decision = keyboard.Handle(key, down: true, label: label, confirmedHints: map);
            Assert.Equal(new KeyboardDecision(decision.Swallow), keyboard.Handle(key, down: false));
            return decision;
        }
    }

    private static TargetMap Map(TargetDiscoveryRequestId request, int left) =>
        new(request,
        [
            new LabeledTarget(
                TargetLabel.From("a"),
                new DesktopTarget(TargetId.New(), new PhysicalRect(left, 400, 20, 20))),
        ]);
}
