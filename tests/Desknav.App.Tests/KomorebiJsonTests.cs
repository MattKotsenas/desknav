using System.Text.Json;
using Desknav.App.DesktopRules;

namespace Desknav.App.Tests;

public sealed class KomorebiJsonTests
{
    [Fact]
    public void ANotificationDeserializesAsOneTypedObjectGraph()
    {
        var notification = JsonSerializer.Deserialize("""
            {
                "event": { "content": ["SystemForeground", { "hwnd": 42 }], "type": "FocusChange" },
                "state": { "is_paused": false, "monitors": { "focused": 0, "elements": [
                    { "size": { "left": 0, "top": 0, "right": 1920, "bottom": 1080 },
                      "workspaces": { "focused": 0, "elements": [] } }
                ] } }
            }
            """, KomorebiJsonContext.Default.KomorebiNotificationJson);

        Assert.NotNull(notification);
        var focus = Assert.IsType<KomorebiNotificationJson.FocusChange>(notification.Event.Value);
        Assert.Equal((nint)42, focus.Window.Handle);
        Assert.False(notification.State?.IsPaused);
        Assert.Equal(new KomorebiJson.Bounds(0, 0, 1920, 1080),
            Assert.Single(notification.State!.Monitors.Elements)!.Size);
    }

    [Theory]
    [InlineData("""{"r":116,"g":199}""")]
    [InlineData("""{"r":116,"g":199,"b":"236"}""")]
    [InlineData("""{"r":116,"g":199,"b":256}""")]
    [InlineData("""{"r":116,"g":199,"b":236.0}""")]
    public void RejectsAMalformedColourDesknavUses(string invalid) =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize($$"""
            { "border_colours": {
                "single": {{invalid}},
                "stack": { "r": 0, "g": 166, "b": 255 }
            } }
            """, KomorebiJsonContext.Default.GlobalState));

    [Fact]
    public void MissingColoursStayUnknownAndUnconsumedPropertiesAreIgnored()
    {
        var state = JsonSerializer.Deserialize("""
            { "border_colours": {
                "single": null,
                "stack": { "r": 0, "g": 166, "b": 255 },
                "unfocused": "a format Desknav does not read"
            } }
            """, KomorebiJsonContext.Default.GlobalState);
        var colours = Assert.IsType<KomorebiJson.GlobalState>(state).BorderColours;

        Assert.Null(colours.Single);
        Assert.Null(colours.Floating);
        Assert.Equal(new KomorebiRgb(0, 166, 255), colours.Stack);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"border_colours":null}""")]
    [InlineData("""{"border_colours":[]}""")]
    public void AnInvalidGlobalStateIsNotAnEmptyColourTable(string json) =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize(json, KomorebiJsonContext.Default.GlobalState));

    [Theory]
    [InlineData("""{"is_paused":true,"monitors":null}""", true)]
    [InlineData("""{"is_paused":false}""", false)]
    [InlineData("{}", null)]
    public void PauseReadbackDoesNotRequireAUsableSnapshot(string json, bool? expected) =>
        Assert.Equal(expected, JsonSerializer.Deserialize(json, KomorebiJsonContext.Default.PauseState)!.IsPaused);

    [Fact]
    public void AStringPauseValueIsNotAStatus() =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize("""{"is_paused":"false"}""", KomorebiJsonContext.Default.PauseState));
}
