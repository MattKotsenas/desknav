param(
    [string] $AppPath = (Join-Path $env:RUNNER_TEMP 'desktop-app/Desknav.App.exe')
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class DesktopProbe {
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr window);
}
'@

function Wait-For([scriptblock] $Condition, [string] $Failure) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 50
    } while ($clock.ElapsedMilliseconds -lt 5000)
    throw $Failure
}

function Find-VisibleLabels([int] $ProcessId) {
    $byProcess = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
    $text = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::ControlTypeProperty,
        [Windows.Automation.ControlType]::Text)
    $root = [Windows.Automation.AutomationElement]::RootElement
    foreach ($surface in $root.FindAll('Children', $byProcess)) {
        foreach ($label in $surface.FindAll('Descendants', $text)) {
            try {
                $name = $label.Current.Name
                if (!$label.Current.IsOffscreen -and $name -match '^[a-z]+$') {
                    $name
                }
            } catch [Windows.Automation.ElementNotAvailableException] {
                # The overlay can disappear while UI Automation enumerates it.
            }
        }
    }
}

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = Join-Path $env:RUNNER_TEMP 'desktop-fixture/Desknav.UIAutomation.Fixture.exe'
$start.UseShellExecute = $false
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.CreateNoWindow = $true
$start.EnvironmentVariables['DESKNAV_DESKTOP_PROBE'] = '1'
$fixture = [Diagnostics.Process]::Start($start)

$app = $null
$client = $null
$writer = $null
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)

try {
    $readyLine = $fixture.StandardOutput.ReadLineAsync()
    if (!$readyLine.Wait(15000)) {
        throw 'Fixture did not start within 15 seconds.'
    }
    $ready = $readyLine.Result
    if ($ready -notmatch '^(\d+) (\d+)$' -or [int]$Matches[2] -ne $fixture.Id) {
        throw "Fixture did not report its window: $ready"
    }
    $window = [IntPtr][long]$Matches[1]
    $null = [DesktopProbe]::SetForegroundWindow($window)
    Wait-For {
        [DesktopProbe]::IsWindowVisible($window) -and [DesktopProbe]::GetForegroundWindow() -eq $window
    } 'The WPF fixture could not take foreground focus.'

    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $appStart = [Diagnostics.ProcessStartInfo]::new()
    $appStart.FileName = $AppPath
    $appStart.Arguments = "Kanata:Endpoint=127.0.0.1:$port"
    $appStart.UseShellExecute = $false
    $appStart.CreateNoWindow = $true
    $app = [Diagnostics.Process]::Start($appStart)
    $connection = $listener.AcceptTcpClientAsync()
    if (!$connection.Wait(15000)) {
        throw 'Desknav did not connect to the loopback replay server.'
    }
    $client = $connection.Result
    $writer = [IO.StreamWriter]::new($client.GetStream())
    $writer.NewLine = "`n"
    $writer.AutoFlush = $true
    if (Find-VisibleLabels $app.Id) {
        throw 'Desknav unexpectedly showed labels before the gesture.'
    }

    # Same scripted gesture as HostedRuntimeTests. This is not a capture.
    @(
        '{"LayerChange":{"new":"base"}}'
        '{"LayerChange":{"new":"command"}}'
        '{"MessagePush":{"message":["gesture","command","spc"]}}'
        '{"LayerChange":{"new":"pointer"}}'
        '{"MessagePush":{"message":["gesture","pointer","f"]}}'
        '{"LayerChange":{"new":"command"}}'
    ) | ForEach-Object { $writer.WriteLine($_) }
    Wait-For {
        @(Find-VisibleLabels $app.Id | Sort-Object -Unique).Count -ge 2
    } 'Desknav did not expose multiple on-screen target labels after the hint gesture.'
    if ([DesktopProbe]::GetForegroundWindow() -ne $window) {
        throw 'Showing the overlay moved focus away from the fixture.'
    }

    $element = [Windows.Automation.AutomationElement]::FromHandle($window)
    $bounds = $element.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$bounds.Width, [int]$bounds.Height)
    try {
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.CopyFromScreen([int]$bounds.Left, [int]$bounds.Top, 0, 0, $bitmap.Size)
            $bitmap.Save((Join-Path $env:RUNNER_TEMP 'actions-desktop-overlay.png'), [Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $graphics.Dispose()
        }
    } finally {
        $bitmap.Dispose()
    }

    $writer.WriteLine('{"MessagePush":{"message":["gesture","command","esc"]}}')
    Wait-For { !(Find-VisibleLabels $app.Id) } 'Target labels remained visible after Escape.'
    if ($app.HasExited) {
        throw "Desknav exited while dismissing hints (exit code $($app.ExitCode))."
    }
    $writer.WriteLine('{"LayerChange":{"new":"base"}}')
    if ([DesktopProbe]::GetForegroundWindow() -ne $window) {
        throw 'Dismissing the overlay moved focus away from the fixture.'
    }

    $keyboard = New-Object -ComObject WScript.Shell
    $keyboard.SendKeys('{TAB}')
    $keyLine = $fixture.StandardOutput.ReadLineAsync()
    if (!$keyLine.Wait(3000) -or $keyLine.Result -ne 'received-tab') {
        throw 'The foreground fixture did not receive Tab.'
    }
    $writer.Dispose()
    $writer = $null
    $client.Dispose()
    $client = $null
    if (!$app.WaitForExit(5000) -or $app.ExitCode -ne 0) {
        throw 'Desknav did not exit cleanly after the replay connection closed.'
    }
    Write-Output 'Desknav exposed and dismissed on-screen labels; the foreground fixture received Tab.'
} finally {
    if ($writer) { $writer.Dispose() }
    if ($client) { $client.Dispose() }
    $listener.Stop()
    if ($app) {
        if (!$app.WaitForExit(3000)) { $app.Kill() }
        $app.Dispose()
    }
    if (!$fixture.HasExited) {
        $fixture.StandardInput.Close()
        if (!$fixture.WaitForExit(3000)) {
            $fixture.Kill()
        }
    }
    $fixture.Dispose()
}
