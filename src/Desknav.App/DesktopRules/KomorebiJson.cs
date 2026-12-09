using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Desknav.App.DesktopRules;

// Only the fields Desknav reads from Komorebi v0.1.41.
internal static class KomorebiJson
{
    internal sealed record State(Ring<Monitor> Monitors, JsonElement? IsPaused = null);

    internal sealed record Ring<T>(ulong Focused, T?[] Elements) where T : class;

    internal sealed record Monitor(Ring<Workspace> Workspaces, JsonElement? Size = null);

    internal sealed record Workspace(
        string Layer,
        Ring<Container> Containers,
        Ring<Window> FloatingWindows,
        Container? MonocleContainer = null,
        Window? MaximizedWindow = null);

    internal sealed record Container(Ring<Window> Windows);

    internal sealed record Window(long Hwnd, string? Exe = null, string? Title = null);

    // The wire names right and bottom are extents, not opposite edges.
    internal sealed record Bounds(int Left, int Top, int Right, int Bottom);

    internal sealed record PauseState(JsonElement? IsPaused = null);

    internal sealed record GlobalState(Dictionary<string, JsonElement> BorderColours);

    internal static Dictionary<string, KomorebiRgb?> ReadBorderColours(string json)
    {
        var state = JsonSerializer.Deserialize(json, KomorebiJsonContext.Default.GlobalState)
            ?? throw new JsonException("Missing Komorebi global state.");
        return state.BorderColours.ToDictionary(
            entry => entry.Key,
            entry => ReadOptional(entry.Value, KomorebiJsonContext.Default.KomorebiRgb),
            StringComparer.Ordinal);
    }

    // Border readback only needs pause status, not a usable monitor tree.
    internal static bool? ReadPaused(string json)
    {
        var state = JsonSerializer.Deserialize(json, KomorebiJsonContext.Default.PauseState)
            ?? throw new JsonException("Missing Komorebi state.");
        return ReadBoolean(state.IsPaused);
    }

    internal static KomorebiWindow ReadWindow(JsonElement element) =>
        ToWindow(element.Deserialize(KomorebiJsonContext.Default.Window)
            ?? throw new JsonException("Missing Komorebi window."));

    internal static KomorebiWindow ToWindow(Window window)
    {
        if (window.Hwnd == 0 || window.Hwnd < nint.MinValue || window.Hwnd > nint.MaxValue)
            throw new JsonException("Invalid Komorebi window handle.");

        return new KomorebiWindow((nint)window.Hwnd, window.Exe ?? string.Empty, window.Title ?? string.Empty);
    }

    // A pause value of the wrong JSON type is unknown, not false.
    internal static bool? ReadBoolean(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    // One malformed optional record doesn't invalidate the surrounding snapshot.
    internal static T? ReadOptional<T>(JsonElement? element, JsonTypeInfo<T> type) where T : class
    {
        if (element is not { ValueKind: JsonValueKind.Object } value)
            return null;

        try
        {
            return value.Deserialize(type);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed record KomorebiRgb(byte R, byte G, byte B);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    GenerationMode = JsonSourceGenerationMode.Metadata,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(KomorebiJson.State))]
[JsonSerializable(typeof(KomorebiJson.Window))]
[JsonSerializable(typeof(KomorebiJson.Bounds))]
[JsonSerializable(typeof(KomorebiJson.PauseState))]
[JsonSerializable(typeof(KomorebiJson.GlobalState))]
[JsonSerializable(typeof(KomorebiRgb))]
[JsonSerializable(typeof(string))]
internal sealed partial class KomorebiJsonContext : JsonSerializerContext;
