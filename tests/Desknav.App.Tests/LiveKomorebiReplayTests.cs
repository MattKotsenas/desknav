using System.IO;
using System.Text.Json;

using Desknav.App.DesktopRules;

namespace Desknav.App.Tests;

public sealed class LiveKomorebiReplayTests
{
    [Fact]
    public void MatchesTheOldProjectionOnCapturedStateGlobalStateAndEvents()
    {
        var folder = Environment.GetEnvironmentVariable("DESKNAV_BASELINE_WIRE")
            ?? throw new InvalidOperationException("The baseline wire capture is required.");
        CompareState(File.ReadAllText(Path.Combine(folder, "state.json")));

        var frames = File.ReadAllLines(Path.Combine(folder, "events.jsonl"));
        Assert.NotEmpty(frames);
        foreach (var frame in frames)
        {
            using var parsed = JsonDocument.Parse(frame);
            var root = parsed.RootElement;
            CompareState(root.GetProperty("state").GetRawText());
            var evt = root.GetProperty("event");
            if (evt.ValueKind == JsonValueKind.Object &&
                evt.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.Array && content.GetArrayLength() == 2 &&
                content[1].ValueKind == JsonValueKind.Object && content[1].TryGetProperty("hwnd", out _))
            {
                var expected = LegacyKomorebi.KomorebiState.ParseWindow(content[1]);
                var actual = KomorebiJson.ReadWindow(content[1]);
                Assert.Equal((expected.Handle, expected.Executable, expected.Title),
                    (actual.Handle, actual.Executable, actual.Title));
            }
        }

        var global = File.ReadAllText(Path.Combine(folder, "global-state.json"));
        using var raw = JsonDocument.Parse(global);
        var colours = KomorebiJson.ReadBorderColours(global);
        foreach (var kind in new[] { "single", "stack", "monocle", "floating" })
        {
            var color = colours.For(kind);
            Assert.NotNull(color);
            var source = raw.RootElement.GetProperty("border_colours").GetProperty(kind);
            Assert.Equal(source.GetProperty("r").GetByte(), color.R);
            Assert.Equal(source.GetProperty("g").GetByte(), color.G);
            Assert.Equal(source.GetProperty("b").GetByte(), color.B);
        }

    }

    private static void CompareState(string json)
    {
        var expected = LegacyKomorebi.KomorebiState.Parse(json);
        var actual = KomorebiState.Parse(json);
        Assert.Equal(expected.FocusedHandle, actual.FocusedHandle);
        Assert.Equal(expected.FocusedTile, actual.FocusedTile);
        Assert.Equal(expected.MonitorBounds, actual.MonitorBounds);
        Assert.Equal(expected.IsPaused, actual.IsPaused);
        Assert.Equal(expected.IsPaused, KomorebiJson.ReadPaused(json));
        Assert.Equal(
            expected.Windows.Select(window => (window.Handle, window.Executable, window.Title)),
            actual.Windows.Select(window => (window.Handle, window.Executable, window.Title)));
    }
}
