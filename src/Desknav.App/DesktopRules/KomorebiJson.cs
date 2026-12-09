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
        KomorebiRgb? Floating = null);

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
    AllowOutOfOrderMetadataProperties = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(KomorebiNotificationJson))]
[JsonSerializable(typeof(KomorebiNotificationJson.EventMessage))]
[JsonSerializable(typeof(KomorebiJson.State))]
[JsonSerializable(typeof(KomorebiJson.Window))]
[JsonSerializable(typeof(KomorebiJson.PauseState))]
[JsonSerializable(typeof(KomorebiJson.GlobalState))]
internal sealed partial class KomorebiJsonContext : JsonSerializerContext;
