using System.Text.Json;
using Desknav.App.DesktopRules;
using Desknav.ControlPlane;

namespace Desknav.App.Tests;

public sealed class KomorebiStateTests
{
    [Theory]
    [InlineData("Tiling", false, false, 32)]
    [InlineData("Tiling", true, false, 34)]
    [InlineData("Tiling", false, true, 35)]
    [InlineData("Floating", true, false, 33)]
    public void ParsesWindowsAcrossLayersAndUsesTheFocusedRing(
        string layer, bool monocle, bool maximized, int focused)
    {
        var monocleContainer = monocle
            ? """{ "windows": { "focused": 0, "elements": [{ "hwnd": 34 }] } }"""
            : "null";
        var maximizedWindow = maximized ? """{ "hwnd": 35 }""" : "null";
        var state = KomorebiState.Parse($$"""
            {
              "monitors": {
                "focused": 1,
                "elements": [
                  { "size": null, "workspaces": { "focused": 0, "elements": [] } },
                  {
                    "size": { "left": -1920, "top": -80, "right": 1920, "bottom": 1080 },
                    "workspaces": {
                      "focused": 1,
                      "elements": [
                        {
                          "layer": "Tiling",
                          "containers": { "focused": 0, "elements": [
                            { "windows": { "focused": 0, "elements": [{ "hwnd": 11 }] } }
                          ] },
                          "floating_windows": { "focused": 0, "elements": [] }
                        },
                        {
                          "layer": "{{layer}}",
                          "containers": { "focused": 0, "elements": [
                            { "windows": { "focused": 1, "elements": [
                              { "hwnd": 31 },
                              { "hwnd": 32, "title": "Meeting | Microsoft Teams", "exe": "ms-teams.exe" }
                            ] } }
                          ] },
                          "floating_windows": { "focused": 0, "elements": [{ "hwnd": 33 }] },
                          "monocle_container": {{monocleContainer}},
                          "maximized_window": {{maximizedWindow}}
                        }
                      ]
                    }
                  }
                ]
              }
            }
            """);

        List<nint> handles = [11, 31, 32, 33];
        if (monocle)
        {
            handles.Add(34);
        }

        if (maximized)
        {
            handles.Add(35);
        }

        Assert.True(state.TrackedHandles.SetEquals(handles));
        Assert.Equal(handles.Order(), state.Windows.Select(window => window.Handle).Order());
        Assert.Contains(new KomorebiWindow(32, "ms-teams.exe", "Meeting | Microsoft Teams"), state.Windows);
        Assert.Equal((nint)focused, state.FocusedHandle);
        Assert.Equal(new PhysicalRect?[] { null, new(-1920, -80, 1920, 1080) }, state.MonitorBounds);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(", \"is_paused\": null", null)]
    [InlineData(", \"is_paused\": false", false)]
    [InlineData(", \"is_paused\": true", true)]
    public void MissingOptionalValuesDoNotBecomeValidState(string pausedField, bool? paused)
    {
        var state = KomorebiState.Parse($$"""
            { "monitors": { "focused": 0, "elements": [
                { "size": null, "workspaces": {
                    "focused": 0, "elements": [{
                        "layer": "Tiling",
                        "containers": { "focused": 0, "elements": [
                            { "windows": { "focused": 0, "elements": [{ "hwnd": 42, "exe": null }] } }
                        ] },
                        "floating_windows": { "focused": 0, "elements": [] }
                    }]
                } },
                { "workspaces": { "focused": 0, "elements": [] } },
                { "size": { "left": 0, "top": 0, "right": 0, "bottom": 1080 },
                  "workspaces": { "focused": 0, "elements": [] } }
            ] } {{pausedField}} }
            """);

        Assert.Equal(paused, state.IsPaused);
        Assert.Equal(new PhysicalRect?[] { null, null, null }, state.MonitorBounds);
        Assert.Equal(new KomorebiWindow(42, "", ""), Assert.Single(state.Windows));
        Assert.Equal((nint)42, state.FocusedTile);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(ulong.MaxValue)]
    public void AnOutOfRangeFocusDoesNotSelectAWindow(ulong focus)
    {
        var state = KomorebiState.Parse(FormattableString.Invariant($$"""
            { "monitors": { "focused": {{focus}}, "elements": [
                { "workspaces": { "focused": 0, "elements": [{
                    "layer": "Floating",
                    "containers": { "focused": 0, "elements": [] },
                    "floating_windows": { "focused": 0, "elements": [{ "hwnd": 42 }] }
                }] } }
            ] } }
            """));

        Assert.Equal((nint)42, Assert.Single(state.Windows).Handle);
        Assert.Null(state.FocusedHandle);
        Assert.Null(state.FocusedTile);
    }

    [Fact]
    public void AValidEmptyRingHasNoTrackedOrFocusedWindows()
    {
        var state = KomorebiState.Parse("""{ "monitors": { "focused": 0, "elements": [] } }""");

        Assert.Empty(state.TrackedHandles);
        Assert.Empty(state.Windows);
        Assert.Null(state.FocusedHandle);
        Assert.Empty(state.MonitorBounds);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{ "monitors": { "elements": [] } }""")]
    [InlineData("""{ "monitors": { "focused": -1, "elements": [] } }""")]
    [InlineData("""{ "monitors": { "focused": 0, "elements": null } }""")]
    [InlineData("""{ "monitors": { "focused": 0, "elements": [null] } }""")]
    [InlineData("""{ "monitors": { "focused": 0, "elements": [{ "workspaces": {} }] } }""")]
    [InlineData("""{ "monitors": { "focused": 0, "elements": [] }, "is_paused": "true" }""")]
    [InlineData("""{ "monitors": { "focused": 0, "elements": [{ "workspaces": { "focused": 0, "elements": [] }, "size": { "top": 0, "right": 1920, "bottom": 1080 } }] } }""")]
    [InlineData("""{ "monitors": { "focused": 0, "elements": [{ "workspaces": { "focused": 0, "elements": [] }, "size": { "left": 0, "top": 0, "right": "1920", "bottom": 1080 } }] } }""")]
    [InlineData("""
        { "monitors": { "focused": 0, "elements": [{ "workspaces": {
          "focused": 0, "elements": [{ "layer": "Tiling", "containers": { "focused": 0, "elements": [] } }]
        } }] } }
        """)]
    [InlineData("""
        { "monitors": { "focused": 0, "elements": [{ "workspaces": {
          "focused": 0, "elements": [{
            "layer": "Floating",
            "containers": { "focused": 0, "elements": [] },
            "floating_windows": { "focused": 0, "elements": [{ "hwnd": "42" }] }
          }]
        } }] } }
        """)]
    public void RejectsInvalidOrIncompleteSnapshots(string json) =>
        Assert.ThrowsAny<JsonException>(() => KomorebiState.Parse(json));
}
