using System.Text.Json;
using Desknav.App.DesktopRules;

namespace Desknav.App.Tests;

public sealed class KomorebiJsonTests
{
    [Theory]
    [InlineData("""{"r":116,"g":199}""")]
    [InlineData("""{"r":116,"g":199,"b":"236"}""")]
    [InlineData("""{"r":116,"g":199,"b":256}""")]
    [InlineData("""{"r":116,"g":199,"b":236.0}""")]
    public void RejectsAMalformedColourDesknavUses(string invalid) =>
        Assert.ThrowsAny<JsonException>(() => KomorebiJson.ReadBorderColours($$"""
            { "border_colours": {
                "single": {{invalid}},
                "stack": { "r": 0, "g": 166, "b": 255 }
            } }
            """));

    [Fact]
    public void MissingColoursStayUnknownAndUnconsumedPropertiesAreIgnored()
    {
        var colours = KomorebiJson.ReadBorderColours("""
            { "border_colours": {
                "single": null,
                "stack": { "r": 0, "g": 166, "b": 255 },
                "unfocused": "a format Desknav does not read"
            } }
            """);

        Assert.Null(colours.Single);
        Assert.Null(colours.Floating);
        Assert.Equal(new KomorebiRgb(0, 166, 255), colours.Stack);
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
    [InlineData("{}", null)]
    public void PauseReadbackDoesNotRequireAUsableSnapshot(string json, bool? expected) =>
        Assert.Equal(expected, KomorebiJson.ReadPaused(json));

    [Fact]
    public void AStringPauseValueIsNotAStatus() =>
        Assert.ThrowsAny<JsonException>(() => KomorebiJson.ReadPaused("""{"is_paused":"false"}"""));
}
