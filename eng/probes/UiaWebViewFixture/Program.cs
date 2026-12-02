using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception error) when (args.Length >= 2)
        {
            File.WriteAllText(args[0] + ".error", error.ToString());
            return 4;
        }
    }

    private static int Run(string[] args)
    {
        var app = new Application();
        var window = new Window { Title = "Loading", Width = 640, Height = 480 };
        if (args is ["native"])
        {
            window.Content = new Button { Content = "Native control" };
            window.Title = "Desknav UIA probe: ready";
            return app.Run(window);
        }

        IWebView2 view = args.Length == 3 && args[2] == "composition"
            ? new WebView2CompositionControl()
            : new WebView2();
        window.Content = view;
        window.Loaded += async (_, _) =>
        {
            try
            {
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: args[0]);
                await view.EnsureCoreWebView2Async(environment);
                view.NavigationCompleted += (_, result) =>
                {
                    if (result.IsSuccess)
                        window.Title = "Desknav UIA probe: ready";
                    else
                        app.Shutdown(3);
                };
                view.Source = new Uri(Path.GetFullPath(args[1]));
            }
            catch (Exception error)
            {
                await File.WriteAllTextAsync(args[0] + ".error", error.ToString());
                app.Shutdown(2);
            }
        };
        window.Closed += (_, _) => view.Dispose();
        return app.Run(window);
    }
}
