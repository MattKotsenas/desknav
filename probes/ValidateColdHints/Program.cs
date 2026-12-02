using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Desknav.ControlPlane;
using Desknav.UIAutomation;

var handle = (nint)long.Parse(args[0], CultureInfo.InvariantCulture);
var maxWait = Stopwatch.StartNew();
while (Native.GetForegroundWindow() != handle && maxWait.Elapsed < TimeSpan.FromSeconds(3))
{
    Native.SetForegroundWindow(handle);
    await Task.Delay(50);
}
if (Native.GetForegroundWindow() != handle)
    throw new InvalidOperationException("Fixture did not receive foreground focus.");

using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var clock = Stopwatch.StartNew();
if (args[1] == "raw")
{
    var capture = await new WindowsTargetScanner().CaptureForegroundWindowAsync(cancellation.Token);
    var count = capture.Elements.Count(element => element.IsEligible);
    var documents = capture.Elements.Count(element => element.ControlType == "ControlType.Document");
    if (count != 3 || documents != 0)
        throw new InvalidOperationException($"Cold precondition failed: {count} eligible targets, {documents} documents.");
    Console.WriteLine($"Raw first scan: {count} eligible, {documents} documents, {clock.Elapsed.TotalMilliseconds:F1} ms.");
}
else
{
    var result = await new WindowsTargetDiscovery().DiscoverAsync(cancellation.Token);
    var count = result is TargetDiscoveryResult.Succeeded succeeded ? succeeded.Targets.Length : -1;
    if (count != 9)
        throw new InvalidOperationException($"Expected all nine targets on the first open, got {count}.");
    Console.WriteLine($"First hint discovery: {count} eligible targets, {clock.Elapsed.TotalMilliseconds:F1} ms.");
}
if (Native.GetForegroundWindow() != handle)
    throw new InvalidOperationException("Fixture lost foreground focus.");

internal static class Native
{
    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(nint window);
}
