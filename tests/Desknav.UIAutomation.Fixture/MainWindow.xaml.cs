using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Desknav.UIAutomation.Fixture;

public partial class MainWindow : Window
{
    private int _hangUps;
    private int _callMenus;
    private System.Windows.Controls.Button? _originalJoin;
    private System.Windows.Controls.Button? _secondJoinRole;

    public MainWindow()
    {
        InitializeComponent();
        ContentRendered += HandleContentRendered;
        var argument = Environment.GetCommandLineArgs().ElementAtOrDefault(1);
        if (argument is not null && argument.StartsWith("call:", StringComparison.Ordinal))
        {
            Title = argument["call:".Length..];
            AddCallControl("hangup-button-more-options", "call-menu");
            AddCallControl("hangup-button", "hang-up");
        }
        else if (argument == "prejoin")
        {
            Title = "Meeting join | Fixture meeting";
            AddJoinControl("prejoin-join-button-extra", "Other control", "wrong-join");
            _originalJoin = AddJoinControl("prejoin-join-button", "Join now", "joined-prejoin");
        }
        else if (argument == "calendar")
        {
            Title = "Calendar | Fixture Teams";
            for (var i = 0; i < 10; i++)
                AddJoinControl($"calendar-filler-{i}", $"Event {i}", "wrong-join");
            AddJoinControl("first-join", "Join Teams meeting", "joined-calendar", "First appointment");
            AddJoinControl("second-join", "Join Teams meeting", "joined-calendar", "Second appointment");
        }

        if (Environment.GetEnvironmentVariable("DESKNAV_REPORT_KEYS") == "1")
        {
            PreviewKeyDown += (_, e) => SignalKey("down", e.Key);
            PreviewKeyUp += (_, e) => SignalKey("up", e.Key);
            PreviewMouseDown += (_, e) => Console.WriteLine($"mouse-down:{e.ChangedButton}");
            PreviewMouseUp += (_, e) => Console.WriteLine($"mouse-up:{e.ChangedButton}");
            PreviewMouseWheel += (_, e) => Console.WriteLine($"wheel:{e.Delta}");
            SourceInitialized += (_, _) =>
                HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(ReportHorizontalWheel);
        }

        if (Environment.GetEnvironmentVariable("DESKNAV_REPORT_TAB") == "1")
        {
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Tab)
                {
                    Console.Out.WriteLine("received-tab");
                    Console.Out.Flush();
                }
            };
        }
    }

    private void AddCallControl(string automationId, string signal)
    {
        var button = new System.Windows.Controls.Button { Content = signal };
        System.Windows.Automation.AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) =>
        {
            if (signal == "hang-up")
                _hangUps++;
            else
                _callMenus++;
            Console.WriteLine(signal);
        };
        ((System.Windows.Controls.StackPanel)Content).Children.Add(button);
    }

    private System.Windows.Controls.Button AddJoinControl(string automationId, string label, string signal, string? meetingName = null)
    {
        var button = new System.Windows.Controls.Button { Content = label, Height = 16 };
        System.Windows.Automation.AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) => Console.WriteLine(signal);
        ((System.Windows.Controls.StackPanel)Content).Children.Add(meetingName is null
            ? button
            : new System.Windows.Controls.GroupBox { Header = meetingName, Content = button });
        return button;
    }

    private static nint ReportHorizontalWheel(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int MouseHorizontalWheel = 0x020E;
        if (message == MouseHorizontalWheel)
            Console.WriteLine($"horizontal-wheel:{unchecked((short)(wParam.ToInt64() >> 16))}");
        return 0;
    }

    private static void SignalKey(string direction, System.Windows.Input.Key key)
    {
        Console.Out.WriteLine($"{direction}:{key}");
        Console.Out.Flush();
    }

    private async void HandleContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= HandleContentRendered;
        await Dispatcher.InvokeAsync(
            static () => { },
            DispatcherPriority.ContextIdle);

        var windowHandle =
            new WindowInteropHelper(this).Handle.ToInt64();
        await Console.Out.WriteLineAsync(
            $"{windowHandle} {Environment.ProcessId}");
        await Console.Out.FlushAsync();

        _ = Task.Run(ReadCommands);
    }

    private void ReadCommands()
    {
        while (Console.In.ReadLine() is { } command)
        {
            switch (command)
            {
                case "minimize":
                    Dispatcher.Invoke(
                        () => WindowState = WindowState.Minimized);
                    SignalReady("minimized");
                    break;
                case "move-offscreen":
                    Dispatcher.Invoke(
                        () =>
                        {
                            WindowState = WindowState.Normal;
                            Left = -100_000;
                            Top = -100_000;
                        });
                    SignalReady("moved-offscreen");
                    break;
                case "add-join-role":
                    Dispatcher.Invoke(() => _secondJoinRole = AddJoinControl(
                        "prejoin-join-event-as-attendee-button", "Join as attendee", "wrong-join"));
                    SignalReady("join-role-added");
                    break;
                case "change-join-role":
                    Dispatcher.Invoke(() => System.Windows.Automation.AutomationProperties.SetAutomationId(
                        _originalJoin!, "prejoin-join-event-as-attendee-button"));
                    SignalReady("join-role-changed");
                    break;
                case "restore-join-role":
                    Dispatcher.Invoke(() => System.Windows.Automation.AutomationProperties.SetAutomationId(
                        _originalJoin!, "prejoin-join-button"));
                    SignalReady("join-role-restored");
                    break;
                case "remove-join-role":
                    Dispatcher.Invoke(() => ((System.Windows.Controls.StackPanel)Content).Children.Remove(_secondJoinRole!));
                    SignalReady("join-role-removed");
                    break;
                case "call-status":
                    Console.WriteLine(Dispatcher.Invoke(
                        () => $"call-status:{_hangUps}:{_callMenus}", DispatcherPriority.ContextIdle));
                    break;
                case var title when title.StartsWith("call-title:", StringComparison.Ordinal):
                    Dispatcher.Invoke(() => Title = title["call-title:".Length..]);
                    SignalReady("call-title-updated");
                    break;
                default:
                    Dispatcher.Invoke(Close);
                    return;
            }
        }

        Dispatcher.Invoke(Close);
    }

    private void SignalReady(string state)
    {
        Dispatcher.InvokeAsync(
                static () => { },
                DispatcherPriority.ContextIdle)
            .Task
            .GetAwaiter()
            .GetResult();
        Console.Out.WriteLine(state);
        Console.Out.Flush();
    }
}