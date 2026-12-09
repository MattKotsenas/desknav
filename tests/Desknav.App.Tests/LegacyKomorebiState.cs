using System.Collections.Frozen;
using System.Text.Json;
using Desknav.ControlPlane;

namespace Desknav.App.Tests.LegacyKomorebi;

internal sealed record KomorebiWindow(nint Handle, string Executable, string Title);

internal sealed class KomorebiState
{
    private KomorebiState(List<KomorebiWindow> windows, Focus? focus, List<PhysicalRect?> monitorBounds, bool? paused)
    {
        TrackedHandles = windows.Select(window => window.Handle).ToFrozenSet();
        Windows = windows.AsReadOnly();
        FocusedHandle = focus?.Window.Handle;
        FocusedTile = focus is { IsTile: true } ? focus.Window.Handle : null;
        IsPaused = paused;
        MonitorBounds = monitorBounds.AsReadOnly();
    }

    public IReadOnlySet<nint> TrackedHandles { get; }

    public IReadOnlyList<KomorebiWindow> Windows { get; }

    public nint? FocusedHandle { get; }

    public nint? FocusedTile { get; }

    public bool? IsPaused { get; }

    public IReadOnlyList<PhysicalRect?> MonitorBounds { get; }

    public static KomorebiState Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Parse(document.RootElement);
    }

    internal static KomorebiState Parse(JsonElement state)
    {
        var windows = new List<KomorebiWindow>();
        var bounds = new List<PhysicalRect?>();
        var focused = ReadRing(state, "monitors", ReadMonitor);
        var paused = Optional(state, "is_paused")?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => (bool?)null,
        };
        return new KomorebiState(windows, focused, bounds, paused);

        Focus? ReadMonitor(JsonElement monitor)
        {
            bounds.Add(ReadBounds(monitor));
            return ReadRing(monitor, "workspaces", ReadWorkspace);
        }

        Focus? ReadWorkspace(JsonElement workspace)
        {
            var layer = Required(workspace, "layer", JsonValueKind.String).Deserialize<string>();
            var tiled = ReadRing(workspace, "containers", container => ReadContainer(container, isTile: true));
            var floating = ReadRing(workspace, "floating_windows", window => ReadWindow(window, isTile: false));
            var monocle = Optional(workspace, "monocle_container");
            var monocleFocus = monocle is { } container ? ReadContainer(container, isTile: false) : null;
            var maximized = Optional(workspace, "maximized_window");
            var maximizedFocus = maximized is { } window ? ReadWindow(window, isTile: false) : null;

            return layer switch
            {
                "Floating" => floating,
                "Tiling" when monocle is not null => monocleFocus,
                "Tiling" => maximizedFocus ?? tiled,
                _ => throw new JsonException("Unknown Komorebi workspace layer."),
            };
        }

        Focus? ReadContainer(JsonElement container, bool isTile) =>
            ReadRing(container, "windows", window => ReadWindow(window, isTile));

        Focus ReadWindow(JsonElement element, bool isTile)
        {
            var window = ParseWindow(element);
            windows.Add(window);
            return new Focus(window, isTile);
        }
    }

    internal static KomorebiWindow ParseWindow(JsonElement window)
    {
        var handle = Required(window, "hwnd", JsonValueKind.Number);
        if (!handle.TryGetInt64(out var value) || value == 0 || value < nint.MinValue || value > nint.MaxValue)
        {
            throw new JsonException("Invalid Komorebi window handle.");
        }

        return new KomorebiWindow((nint)value, ReadText(window, "exe"), ReadText(window, "title"));
    }

    private sealed record Focus(KomorebiWindow Window, bool IsTile);

    private static Focus? ReadRing(
        JsonElement parent, string name, Func<JsonElement, Focus?> readElement)
    {
        var ring = Required(parent, name, JsonValueKind.Object);
        var elements = Required(ring, "elements", JsonValueKind.Array);
        if (!Required(ring, "focused", JsonValueKind.Number).TryGetUInt64(out var focused))
        {
            throw new JsonException($"Invalid Komorebi focus index for '{name}'.");
        }

        Focus? result = null;
        ulong index = 0;
        foreach (var element in elements.EnumerateArray())
        {
            var window = readElement(element);
            if (index++ == focused)
            {
                result = window;
            }
        }

        return result;
    }

    private static PhysicalRect? ReadBounds(JsonElement monitor)
    {
        if (Optional(monitor, "size") is not { ValueKind: JsonValueKind.Object } size ||
            !TryReadInt(size, "left", out var left) ||
            !TryReadInt(size, "top", out var top) ||
            !TryReadInt(size, "right", out var width) ||
            !TryReadInt(size, "bottom", out var height) ||
            width <= 0 || height <= 0)
        {
            return null;
        }

        // Komorebi serializes extents as right and bottom.
        return new PhysicalRect(left, top, width, height);
    }

    private static bool TryReadInt(JsonElement parent, string name, out int result)
    {
        result = default;
        return Optional(parent, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out result);
    }

    private static string ReadText(JsonElement parent, string name) => Optional(parent, name) switch
    {
        null => string.Empty,
        { ValueKind: JsonValueKind.String } value => value.Deserialize<string>()!,
        _ => throw new JsonException($"Invalid Komorebi window property '{name}'."),
    };

    private static JsonElement Required(JsonElement parent, string name, JsonValueKind kind) =>
        Optional(parent, name) is { } value && value.ValueKind == kind
            ? value
            : throw new JsonException($"Missing or invalid Komorebi property '{name}'.");

    private static JsonElement? Optional(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object &&
        parent.TryGetProperty(name, out var value) &&
        value.ValueKind != JsonValueKind.Null
            ? value
            : null;
}
