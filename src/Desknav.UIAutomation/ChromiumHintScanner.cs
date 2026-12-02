using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Desknav.UIAutomation;

internal sealed partial class ChromiumHintScanner(
    Func<CancellationToken, Task<UiAutomationCapture>> captureForeground,
    Func<nint, CancellationToken, Task<UiAutomationCapture>> captureWindow,
    Func<nint, bool> hasVisibleChromiumHost) : ITargetScanner
{
    public async Task<UiAutomationCapture> CaptureForegroundWindowAsync(
        CancellationToken cancellationToken = default)
    {
        var first = await captureForeground(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var handle = (nint)first.Window.WindowHandle;
        if (first.Window.IsMinimized || HasDocument(first) || !hasVisibleChromiumHost(handle))
        {
            return first;
        }

        // The first traversal can wake Chromium's renderer accessibility tree.
        // Retry this HWND once, before any targets reach presentation.
        cancellationToken.ThrowIfCancellationRequested();
        UiAutomationCapture retry;
        try
        {
            retry = await captureWindow(handle, cancellationToken).ConfigureAwait(false);
        }
        catch (ElementNotAvailableException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new UiAutomationCaptureException("UI Automation lost an element during the Chromium hint rescan.", error);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (retry.Window.WindowHandle != first.Window.WindowHandle ||
            retry.Window.ProcessId != first.Window.ProcessId)
        {
            throw new UiAutomationCaptureException("The Chromium hint rescan returned a different window identity.");
        }

        return HasDocument(retry) ? retry : first;
    }

    private static bool HasDocument(UiAutomationCapture capture)
    {
        foreach (var element in capture.Elements)
        {
            if (element.ControlType == "ControlType.Document")
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasVisibleChromiumHost(nint window)
    {
        var found = false;
        NativeMethods.EnumChildWindows(window, (child, _) =>
        {
            found = IsVisibleChromiumHost(child);
            return !found;
        }, 0);
        return found;
    }

    private static unsafe bool IsVisibleChromiumHost(nint window)
    {
        const string chromiumClass = "Chrome_RenderWidgetHostHWND";
        if (!NativeMethods.IsWindowVisible(window))
        {
            return false;
        }

        // Leave space for one more character plus the terminator to reject longer names.
        var capacity = chromiumClass.Length + 2;
        var buffer = stackalloc char[capacity];
        var length = NativeMethods.GetClassName(window, buffer, capacity);
        return length == chromiumClass.Length
            && new ReadOnlySpan<char>(buffer, length).SequenceEqual(chromiumClass);
    }

    private static partial class NativeMethods
    {
        [return: MarshalAs(UnmanagedType.Bool)]
        internal delegate bool ChildWindowCallback(nint window, nint state);

        [LibraryImport("user32.dll")]
        internal static partial void EnumChildWindows(nint window, ChildWindowCallback callback, nint state);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool IsWindowVisible(nint window);

        [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
        internal static unsafe partial int GetClassName(nint window, char* className, int maximumCount);
    }
}
