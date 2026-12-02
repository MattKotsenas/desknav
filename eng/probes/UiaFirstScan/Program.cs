using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Desknav.UIAutomation;

if (args is not ["--foreground"] && (args.Length != 1 ||
    !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
    parsed == 0))
{
    Console.Error.WriteLine("Usage: UiaFirstScan --foreground | <decimal-window-handle>");
    return 2;
}

var foreground = args[0] == "--foreground";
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

Console.WriteLine(JsonSerializer.Serialize(samples));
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
    return new(capture.Elements.Length, eligible.Length, distinctOrigins, documents.Length, documentDescendants,
        elapsedMs, exclusions, types);
}

internal sealed record Sample(int Elements, int Eligible, int DistinctOrigins, int Documents,
    int DocumentDescendants, double DurationMs, Dictionary<string, int> Exclusions, Dictionary<string, int> EligibleTypes);
