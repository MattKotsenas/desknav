using System.Text.Json;
using System.Text.Json.Serialization;

namespace Desknav.App.DesktopRules;

// Only the fields Desknav reads from Komorebi v0.1.41.
internal static class KomorebiJson
{
    internal sealed record State(Ring<Monitor> Monitors, bool? IsPaused = null);

    internal sealed record Ring<T>(ulong Focused, T?[] Elements) where T : class;

    internal sealed record Monitor(Ring<Workspace> Workspaces, Bounds? Size = null);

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

    internal sealed record PauseState(bool? IsPaused = null);

    internal sealed record GlobalState(BorderColours BorderColours);

    internal sealed record BorderColours(
        KomorebiRgb? Single = null,
        KomorebiRgb? Stack = null,
        KomorebiRgb? Monocle = null,
        KomorebiRgb? Floating = null)
    {
        internal KomorebiRgb? For(string kind) => kind switch
        {
            "single" => Single,
            "stack" => Stack,
            "monocle" => Monocle,
            "floating" => Floating,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown border kind."),
        };
    }

    internal static BorderColours ReadBorderColours(string json) =>
        (JsonSerializer.Deserialize(json, KomorebiJsonContext.Default.GlobalState)
            ?? throw new JsonException("Missing Komorebi global state.")).BorderColours;

    // Border readback only needs pause status, not a usable monitor tree.
    internal static bool? ReadPaused(string json) =>
        (JsonSerializer.Deserialize(json, KomorebiJsonContext.Default.PauseState)
            ?? throw new JsonException("Missing Komorebi state.")).IsPaused;

    internal static KomorebiWindow ReadWindow(JsonElement element) =>
        ToWindow(element.Deserialize(KomorebiJsonContext.Default.Window)
            ?? throw new JsonException("Missing Komorebi window."));

    internal static KomorebiWindow ToWindow(Window window)
    {
        if (window.Hwnd == 0 || window.Hwnd < nint.MinValue || window.Hwnd > nint.MaxValue)
            throw new JsonException("Invalid Komorebi window handle.");

        return new KomorebiWindow((nint)window.Hwnd, window.Exe ?? string.Empty, window.Title ?? string.Empty);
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
[JsonSerializable(typeof(KomorebiJson.PauseState))]
[JsonSerializable(typeof(KomorebiJson.GlobalState))]
[JsonSerializable(typeof(string))]
internal sealed partial class KomorebiJsonContext : JsonSerializerContext;
