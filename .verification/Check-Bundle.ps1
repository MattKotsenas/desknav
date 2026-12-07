$ErrorActionPreference = 'Stop'
function Require($condition, $message) {
    if (!$condition) { throw $message }
}
$bundle = Join-Path $env:RUNNER_TEMP 'desknav-bundle'
Require (Test-Path "$bundle/bin/Desknav.App/release/Desknav.App.exe") 'Bundle omitted the application binary.'
Require (!(Test-Path "$bundle/obj")) 'Bundle included intermediate obj output.'
$reports = @(Get-ChildItem -LiteralPath $bundle -Recurse -Filter *.trx)
Require ($reports.Count -eq 6) "Bundle contains $($reports.Count) reports rather than six."
$smoke = Join-Path $bundle 'test-results/desktop-smoke'
$trx = [xml](Get-Content -LiteralPath "$smoke/desktop-smoke.trx" -Raw)
$tests = @($trx.SelectNodes("//*[local-name()='UnitTestResult' and @outcome='Passed']"))
$pngs = @(Get-ChildItem -LiteralPath $smoke -Filter *.png)
Require ($pngs.Count -eq 2) "Expected two screenshot files; got $($pngs.Count)."
foreach ($testName in 'RealHookSelectsAnOnScreenHintAndMovesWithoutClicking', 'RealHookExportsHintStagesAndKeyEvents') {
    $image = "$testName-labels.png"
    $matching = @($tests | Where-Object { $_.GetAttribute('testName').EndsWith(".$testName") })
    Require ($matching.Count -eq 1) "Missing passing result for $testName."
    $output = $matching[0].SelectSingleNode(".//*[local-name()='TextMessages']")
    Require ($null -ne $output -and $output.InnerText.Contains("Screenshot next to the TRX: $image")) "The TRX does not associate $image with $testName."
    $data = [IO.File]::ReadAllBytes((Join-Path $smoke $image))
    Require ($data.Length -gt 8 -and [Convert]::ToHexString([byte[]]($data[0..7])) -eq '89504E470D0A1A0A') "$image is not a PNG."
}
Write-Output '::notice::Downloaded one bundle: application binary, six TRX files, and two test-named PNGs referenced by their own test output. No obj.'
