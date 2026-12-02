using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Windows.Automation;
using Desknav.UIAutomation;

if (args is not ["--foreground"] && (args.Length is < 1 or > 2 ||
    !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
    parsed == 0))
{
    Console.Error.WriteLine("Usage: UiaFirstScan --foreground | <decimal-window-handle>");
    return 2;
}

var foreground = args[0] == "--foreground";
var warm = args.Length == 2 ? args[1] : "none";
if (warm is not ("none" or "root" or "child"))
    return 2;

Warmup? warmup = null;
if (warm != "none")
{
    var target = (nint)long.Parse(args[0], CultureInfo.InvariantCulture);
    warmup = await Task.Run(() =>
    {
        var clock = Stopwatch.StartNew();
        var hosts = ProbeWindows.VisibleChromiumHosts(target);
        if (hosts.Length != 1)
            return new Warmup(warm, hosts.Length, null, clock.Elapsed.TotalMilliseconds);
        var root = AutomationElement.FromHandle(hosts[0]);
        var type = warm == "root"
            ? root?.Current.ControlType?.ProgrammaticName
            : root is null ? null : TreeWalker.ControlViewWalker.GetFirstChild(root)?.Current.ControlType?.ProgrammaticName;
        return new Warmup(warm, hosts.Length, type, clock.Elapsed.TotalMilliseconds);
    });
}
if (foreground)
{
    Console.Error.WriteLine("Switch to the app now. The first scan starts in four seconds.");
    await Task.Delay(TimeSpan.FromSeconds(4));
}

var scanner = new WindowsTargetScanner();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var clock = Stopwatch.StartNew();
var capture = foreground
    ? await scanner.CaptureForegroundWindowAsync(timeout.Token)
    : await scanner.CaptureWindowAsync((nint)long.Parse(args[0], CultureInfo.InvariantCulture), timeout.Token);
var samples = new List<Sample> { Describe(capture, clock.Elapsed.TotalMilliseconds) };

var hwnd = (nint)capture.Window.WindowHandle;
foreach (var delay in new[] { 0, 250, 1000 })
{
    await Task.Delay(delay, timeout.Token);
    clock.Restart();
    var next = await scanner.CaptureWindowAsync(hwnd, timeout.Token);
    if (next.Window.ProcessId != capture.Window.ProcessId)
        throw new InvalidOperationException("The target window was replaced during the probe.");
    samples.Add(Describe(next, clock.Elapsed.TotalMilliseconds));
}

Console.WriteLine(JsonSerializer.Serialize(new { Warmup = warmup, Samples = samples }));
return 0;

static Sample Describe(UiAutomationCapture capture, double elapsedMs)
{
    var eligible = capture.Elements.Where(element => element.IsEligible).ToArray();
    var distinctOrigins = eligible.Select(element =>
        (Math.Floor(element.Bounds!.Value.Left), Math.Floor(element.Bounds!.Value.Top))).Distinct().Count();
    var exclusions = capture.Elements.Where(element => !element.IsEligible)
        .GroupBy(element => element.Exclusion!.Value.ToString())
        .ToDictionary(group => group.Key, group => group.Count());
    var types = eligible.GroupBy(element => element.ControlType ?? "(unavailable)")
        .ToDictionary(group => group.Key, group => group.Count());
    var documents = capture.Elements.Where(element => element.ControlType == "ControlType.Document")
        .Select(element => element.TreePath).ToArray();
    var documentDescendants = capture.Elements.Count(element => documents.Any(path =>
        element.TreePath.Length > path.Length && element.TreePath.AsSpan(0, path.Length).SequenceEqual(path.AsSpan())));
    var hostClock = Stopwatch.StartNew();
    // Measure the cost if run only after a document-less capture.
    var hosts = ProbeWindows.VisibleChromiumHosts((nint)capture.Window.WindowHandle);
    var hostMs = hostClock.Elapsed.TotalMilliseconds;
    var hostNodes = capture.Elements.Count(element =>
        element.NativeWindowHandle is int handle && hosts.Contains((nint)handle));
    return new(capture.Elements.Length, eligible.Length, distinctOrigins, documents.Length, documentDescendants,
        hosts.Length, hostNodes, hostMs, elapsedMs, exclusions, types);
}

internal sealed record Sample(int Elements, int Eligible, int DistinctOrigins, int Documents,
    int DocumentDescendants, int VisibleHosts, int HostNodesInCapture, double HostEnumerationMs, double DurationMs,
    Dictionary<string, int> Exclusions, Dictionary<string, int> EligibleTypes);

internal sealed record Warmup(string Mode, int VisibleHosts, string? QueriedType, double DurationMs);
