using System.Collections.Frozen;
using System.Text.Json;
using Desknav.ControlPlane;

namespace Desknav.App.DesktopRules;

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

    public static KomorebiState Parse(string json) =>
        FromWire(JsonSerializer.Deserialize(json, KomorebiJsonContext.Default.State));

    internal static KomorebiState Parse(JsonElement state) =>
        FromWire(state.Deserialize(KomorebiJsonContext.Default.State));

    internal static KomorebiWindow ParseWindow(JsonElement window) =>
        FromWireWindow(window.Deserialize(KomorebiJsonContext.Default.Window)
            ?? throw new JsonException("Missing Komorebi window."));

    private static KomorebiState FromWire(KomorebiJson.State? state)
    {
        if (state is null)
            throw new JsonException("Missing Komorebi state.");

        var windows = new List<KomorebiWindow>();
        var bounds = new List<PhysicalRect?>();
        var focused = ReadRing(state.Monitors, ReadMonitor);
        return new KomorebiState(windows, focused, bounds, KomorebiJson.Boolean(state.IsPaused));

        Focus? ReadMonitor(KomorebiJson.Monitor monitor)
        {
            var size = KomorebiJson.ReadOptional(monitor.Size, KomorebiJsonContext.Default.Bounds);
            bounds.Add(size is { Right: > 0, Bottom: > 0 }
                ? new PhysicalRect(size.Left, size.Top, size.Right, size.Bottom)
                : null);
            return ReadRing(monitor.Workspaces, ReadWorkspace);
        }

        Focus? ReadWorkspace(KomorebiJson.Workspace workspace)
        {
            var tiled = ReadRing(workspace.Containers, container => ReadContainer(container, isTile: true));
            var floating = ReadRing(workspace.FloatingWindows, window => ReadWindow(window, isTile: false));
            var monocleFocus = workspace.MonocleContainer is { } container ? ReadContainer(container, isTile: false) : null;
            var maximizedFocus = workspace.MaximizedWindow is { } window ? ReadWindow(window, isTile: false) : null;

            return workspace.Layer switch
            {
                "Floating" => floating,
                "Tiling" when workspace.MonocleContainer is not null => monocleFocus,
                "Tiling" => maximizedFocus ?? tiled,
                _ => throw new JsonException("Unknown Komorebi workspace layer."),
            };
        }

        Focus? ReadContainer(KomorebiJson.Container container, bool isTile) =>
            ReadRing(container.Windows, window => ReadWindow(window, isTile));

        Focus ReadWindow(KomorebiJson.Window element, bool isTile)
        {
            var window = FromWireWindow(element);
            windows.Add(window);
            return new Focus(window, isTile);
        }
    }

    private static KomorebiWindow FromWireWindow(KomorebiJson.Window window)
    {
        if (window.Hwnd == 0 || window.Hwnd < nint.MinValue || window.Hwnd > nint.MaxValue)
            throw new JsonException("Invalid Komorebi window handle.");

        return new KomorebiWindow((nint)window.Hwnd, window.Exe ?? string.Empty, window.Title ?? string.Empty);
    }

    private sealed record Focus(KomorebiWindow Window, bool IsTile);

    private static Focus? ReadRing<T>(KomorebiJson.Ring<T> ring, Func<T, Focus?> readElement) where T : class
    {
        Focus? result = null;
        for (var index = 0; index < ring.Elements.Length; index++)
        {
            var element = ring.Elements[index] ?? throw new JsonException("Null element in Komorebi ring.");
            var focus = readElement(element);
            if ((ulong)index == ring.Focused)
                result = focus;
        }

        return result;
    }
}
