using System.Text.Json;
using Desknav.App.DesktopRules;

namespace Desknav.App.Tests;

public sealed class KomorebiJsonTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("""{"r":116,"g":199}""")]
    [InlineData("""{"r":116,"g":199,"b":"236"}""")]
    [InlineData("""{"r":116,"g":199,"b":256}""")]
    [InlineData("""{"r":116,"g":199,"b":236.0}""")]
    public void AnUnconfirmedBorderColourDoesNotInvalidateOtherColours(string invalid)
    {
        var colours = KomorebiJson.ReadBorderColours($$"""
            { "border_colours": {
                "single": {{invalid}},
                "stack": { "r": 0, "g": 166, "b": 255 }
            } }
            """);

        Assert.Null(colours["single"]);
        Assert.Null(colours.GetValueOrDefault("floating"));
        Assert.Equal(new KomorebiRgb(0, 166, 255), colours["stack"]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"border_colours":null}""")]
    [InlineData("""{"border_colours":[]}""")]
    public void AnInvalidGlobalStateIsNotAnEmptyColourTable(string json) =>
        Assert.ThrowsAny<JsonException>(() => KomorebiJson.ReadBorderColours(json));

    [Theory]
    [InlineData("""{"is_paused":true,"monitors":null}""", true)]
    [InlineData("""{"is_paused":false}""", false)]
    [InlineData("""{"is_paused":"false"}""", null)]
    [InlineData("{}", null)]
    public void PauseReadbackDoesNotRequireAUsableSnapshot(string json, bool? expected) =>
        Assert.Equal(expected, KomorebiJson.ReadPaused(json));
}
