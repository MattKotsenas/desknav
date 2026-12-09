$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$project = 'tests/Desknav.ControlPlane.Tests'
dotnet build $project -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$mode = $env:ROUTING_PROBE_MODE
$runner = Join-Path $PWD 'artifacts/bin/Desknav.ControlPlane.Tests/release/Desknav.ControlPlane.Tests.dll'
$results = Join-Path $PWD 'routing-contention'
New-Item -ItemType Directory -Path $results | Out-Null
$method = 'Desknav.ControlPlane.Tests.NavigationCoordinatorRoutingTests.KeyboardMapIsPublishedOnlyOnceForTheMatchingOverlayAcknowledgment'
$failureCount = 0
for ($i = 1; $i -le 6; $i++) {
    $processes = @(1..6 | ForEach-Object {
        $destination = Join-Path $results "round-$i-worker-$_"
        New-Item -ItemType Directory -Path $destination | Out-Null
        $process = Start-Process dotnet -ArgumentList @('"' + $runner + '"', '--report-xunit-trx', '--results-directory', '"' + $destination + '"') -NoNewWindow -PassThru -RedirectStandardOutput (Join-Path $destination 'runner.log') -RedirectStandardError (Join-Path $destination 'runner.err')
        @{Process = $process; Destination = $destination}
    })
    foreach ($worker in $processes) {
        $worker.Process.WaitForExit()
        $file = @(Get-ChildItem $worker.Destination -Filter *.trx)
        if ($file.Count -ne 1) {
            Write-Output "::error::$($worker.Destination) expected one TRX; got $($file.Count); exit $($worker.Process.ExitCode)"
            exit 1
        }
        $trx = [xml](Get-Content $file[0].FullName -Raw)
        $result = $trx.SelectSingleNode("//*[local-name()='UnitTestResult' and @testName='$method']")
        if (!$result) { throw 'Missing routing test in TRX' }
        if ($worker.Process.ExitCode -ne 0) { $failureCount++ }
        $line = "$($file[0].Directory.Name): routing $($result.outcome) in $($result.duration); exit $($worker.Process.ExitCode)"
        if ($result.outcome -ne 'Passed') {
            Write-Output "::warning::$line $($result.Output.InnerText -replace '\s+', ' ')"
        } else { Write-Output $line }
    }
}
Write-Output "::notice::$mode finished 36 contending worker runs; $failureCount exited nonzero"
if ($failureCount) { exit 1 }
