using System.Runtime.InteropServices;
using System.Text;

internal static class ProbeWindows
{
    internal static nint[] VisibleChromiumHosts(nint window)
    {
        var hosts = new List<nint>();
        var name = new StringBuilder(128);
        EnumChildWindows(window, (child, _) =>
        {
            if (IsWindowVisible(child) && GetClassName(child, name, name.Capacity) > 0 &&
                name.ToString() == "Chrome_RenderWidgetHostHWND")
            {
                hosts.Add(child);
            }

            return true;
        }, 0);
        return hosts.ToArray();
    }

    private delegate bool ChildCallback(nint window, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(nint window, ChildCallback callback, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int length);
}
