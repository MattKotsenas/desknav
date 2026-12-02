using System.Windows.Automation;

namespace Desknav.UIAutomation.Tests;

public sealed class ChromiumHintScannerTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ColdChromiumHintsUseOnlyRecoveredCapture(int initialTargetCount)
    {
        var initial = Capture(10, document: false, targets: initialTargetCount);
        var recovered = Capture(10, document: true, targets: 6);
        var scanner = new ChromiumHintScanner(
            _ => Task.FromResult(initial),
            (handle, _) => handle == 10
                ? Task.FromResult(recovered)
                : throw new InvalidOperationException("The retry selected another window."),
            handle => handle == 10);

        var actual = await scanner.CaptureForegroundWindowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(6, actual.Elements.Count(element => element.IsEligible));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public async Task WarmNativeOrMinimizedWindowsDoNotRetry(bool hasDocument, bool minimized, bool checkHost)
    {
        var initial = Capture(10, hasDocument, targets: minimized ? 0 : 1, minimized: minimized);
        var scanner = new ChromiumHintScanner(
            _ => Task.FromResult(initial),
            (_, _) => throw new InvalidOperationException("Unexpected second scan."),
            _ => checkHost
                ? false
                : throw new InvalidOperationException("A document needs no host lookup."));

        var actual = await scanner.CaptureForegroundWindowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(minimized ? 0 : 1, actual.Elements.Count(element => element.IsEligible));
    }

    [Fact]
    public async Task AnUnproductiveRetryKeepsTheInitialCapture()
    {
        var initial = Capture(10, document: false, targets: 1);
        var stillCold = Capture(10, document: false, targets: 0);
        var retries = 0;
        var scanner = new ChromiumHintScanner(
            _ => Task.FromResult(initial),
            (_, _) =>
            {
                retries++;
                return Task.FromResult(stillCold);
            },
            _ => true);

        var actual = await scanner.CaptureForegroundWindowAsync(TestContext.Current.CancellationToken);

        Assert.Single(actual.Elements, element => element.IsEligible);
        Assert.Equal(1, retries);
    }

    [Fact]
    public async Task ReplacementWindowCannotSupplyTheRetryCapture()
    {
        var initial = Capture(10, document: false, targets: 1);
        var replacement = Capture(10, document: true, targets: 6, processId: 3);
        var scanner = new ChromiumHintScanner(
            _ => Task.FromResult(initial),
            (_, _) => Task.FromResult(replacement),
            _ => true);

        await Assert.ThrowsAsync<UiAutomationCaptureException>(
            () => scanner.CaptureForegroundWindowAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledRoundDoesNotReturnTargets(bool cancelDuringRetry)
    {
        using var cancellation = new CancellationTokenSource();
        var initial = Capture(10, document: false, targets: 1);
        var scanner = new ChromiumHintScanner(
            _ =>
            {
                if (!cancelDuringRetry)
                    cancellation.Cancel();
                return Task.FromResult(initial);
            },
            (_, token) =>
            {
                if (!cancelDuringRetry)
                    throw new InvalidOperationException("Cancellation should have prevented the retry.");
                Assert.Equal(cancellation.Token, token);
                cancellation.Cancel();
                return Task.FromResult(Capture(10, document: true, targets: 6));
            },
            _ => true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => scanner.CaptureForegroundWindowAsync(cancellation.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowLostDuringRetryFailsDiscoveryUnlessCanceled(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var scanner = new ChromiumHintScanner(
            _ => Task.FromResult(Capture(10, document: false, targets: 1)),
            (_, _) =>
            {
                if (cancel)
                    cancellation.Cancel();
                return Task.FromException<UiAutomationCapture>(new ElementNotAvailableException());
            },
            _ => true);
        var discovery = new WindowsTargetDiscovery(scanner);

        if (cancel)
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => discovery.DiscoverAsync(cancellation.Token));
            Assert.Equal(cancellation.Token, canceled.CancellationToken);
        }
        else
        {
            Assert.IsType<Desknav.ControlPlane.TargetDiscoveryResult.Failed>(
                await discovery.DiscoverAsync(cancellation.Token));
        }
    }

    private static UiAutomationCapture Capture(
        long handle, bool document, int targets, int processId = 2, bool minimized = false)
    {
        var elements = Enumerable.Range(0, targets).Select(i => Element(i, "ControlType.Button")).ToList();
        if (document)
        {
            elements.Add(Element(targets, "ControlType.Document") with
            {
                Actions = [],
                Exclusion = UiAutomationExclusion.NoSupportedAction,
            });
        }

        return new UiAutomationCapture(
            new UiAutomationWindowCapture(handle, processId, "Test window", minimized), [.. elements]);
    }

    private static UiAutomationElementCapture Element(int index, string type) =>
        new(
            TreePath: [index],
            RuntimeId: [index],
            AutomationId: null,
            Name: null,
            ControlType: type,
            ProcessId: null,
            NativeWindowHandle: null,
            Bounds: PhysicalBounds.TryCreate(10, 20, 30, 40),
            IsEnabled: true,
            IsOffscreen: false,
            Actions: [UiAutomationAction.Invoke],
            Exclusion: null,
            UnavailableProperties: []);
}
