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

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = Join-Path $env:RUNNER_TEMP 'desktop-fixture/Desknav.UIAutomation.Fixture.exe'
$start.UseShellExecute = $false
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.CreateNoWindow = $true
$start.EnvironmentVariables['DESKNAV_DESKTOP_PROBE'] = '1'
$fixture = [Diagnostics.Process]::Start($start)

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
    $activation = [Diagnostics.Stopwatch]::StartNew()
    while (![DesktopProbe]::IsWindowVisible($window) -or [DesktopProbe]::GetForegroundWindow() -ne $window) {
        if ($activation.ElapsedMilliseconds -ge 3000) {
            throw 'The WPF fixture could not take foreground focus.'
        }
        Start-Sleep -Milliseconds 50
    }

    $element = [Windows.Automation.AutomationElement]::FromHandle($window)
    $bounds = $element.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$bounds.Width, [int]$bounds.Height)
    try {
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.CopyFromScreen([int]$bounds.Left, [int]$bounds.Top, 0, 0, $bitmap.Size)
            $bitmap.Save((Join-Path $env:RUNNER_TEMP 'actions-desktop-fixture.png'), [Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $graphics.Dispose()
        }
    } finally {
        $bitmap.Dispose()
    }

    $keyboard = New-Object -ComObject WScript.Shell
    $keyboard.SendKeys('{TAB}')
    $keyLine = $fixture.StandardOutput.ReadLineAsync()
    if (!$keyLine.Wait(3000) -or $keyLine.Result -ne 'received-tab') {
        throw 'The foreground fixture did not receive Tab.'
    }
    Write-Output 'The foreground WPF fixture received Tab.'
} finally {
    if (!$fixture.HasExited) {
        $fixture.StandardInput.Close()
        if (!$fixture.WaitForExit(3000)) {
            $fixture.Kill()
        }
    }
    $fixture.Dispose()
}
