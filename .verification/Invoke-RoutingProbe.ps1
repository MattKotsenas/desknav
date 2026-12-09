$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$mode = $env:ROUTING_PROBE_MODE
$results = Join-Path $PWD 'routing-results'
New-Item -ItemType Directory -Path $results | Out-Null
$failures = 0
$rounds = 10
for ($i = 1; $i -le $rounds; $i++) {
    $destination = Join-Path $results "round-$i"
    New-Item -ItemType Directory -Path $destination | Out-Null
    $options = @('--configuration', 'Release', '--report-xunit-trx')
    if ($i -gt 1) { $options += '--no-build' }
    if ($mode -eq 'isolated') {
        $options += @('--project', 'tests/Desknav.ControlPlane.Tests', '--filter-method', '*.KeyboardMapIsPublishedOnlyOnceForTheMatchingOverlayAcknowledgment')
    } else {
        $options += @('--solution', 'desknav.slnx')
    }
    dotnet test @options *> (Join-Path $destination 'runner.log')
    $code = $LASTEXITCODE
    if ($code -ne 0) { $failures++ }
    $method = 'Desknav.ControlPlane.Tests.NavigationCoordinatorRoutingTests.KeyboardMapIsPublishedOnlyOnceForTheMatchingOverlayAcknowledgment'
    $matchesForMethod = @(Get-ChildItem artifacts/bin -Recurse -Filter *.trx | ForEach-Object {
        $trx = [xml](Get-Content $_.FullName -Raw)
        $trx.SelectNodes("//*[local-name()='UnitTestResult' and @testName='$method']")
        $suite = $_.Directory.Parent.Parent.Name
        Move-Item -LiteralPath $_.FullName -Destination (Join-Path $destination "$suite.trx")
    })
    if ($matchesForMethod.Count -ne 1) {
        Write-Output "::error::Round ${i}: expected one routing result, got $($matchesForMethod.Count), test exit $code"
        Get-Content (Join-Path $destination 'runner.log') -Tail 30
        exit 1
    }
    $result = $matchesForMethod[0]
    $line = "Round $i ($mode): routing $($result.outcome) in $($result.duration), test exit $code"
    if ($result.outcome -ne 'Passed') {
        $evidence = $result.Output.InnerText -replace '\s+', ' '
        Write-Output "::warning::$line $evidence"
    } else {
        Write-Output $line
        if ($i -eq 1 -and $mode -in 'observed','traced') {
            Write-Output "::notice::$line $($result.Output.InnerText -replace '\s+', ' ')"
        }
    }
}
Write-Output "::notice::$mode finished: $failures of $rounds runs exited nonzero"
if ($failures) { exit 1 }
