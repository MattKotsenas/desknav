$ErrorActionPreference = 'Stop'
function Require($condition, $message) {
    if (!$condition) { throw $message }
}
$verify = @(Get-ChildItem artifacts/bin -Recurse -Filter *.trx -ErrorAction SilentlyContinue)
$smoke = @(Get-ChildItem artifacts/test-results/desktop-smoke/*.trx -ErrorAction SilentlyContinue)
Require ($env:REPORT_OUTCOME -eq 'success') 'Reporter did not complete successfully.'
if ($env:SCENARIO -eq 'build-error') {
    Require ($env:VERIFY_OUTCOME -eq 'failure' -and $env:SMOKE_OUTCOME -eq 'skipped') 'Build failure or desktop selection was masked.'
    Require ($verify.Count -eq 0 -and $smoke.Count -eq 0) 'Build failure unexpectedly produced reports.'
    Write-Output '::notice::Build failure stayed red without reports; desktop smoke was skipped.'
    exit 0
}
Require ($verify.Count -eq 5) "Expected five independent project reports; got $($verify.Count)."
Require (Test-Path -LiteralPath $env:SUMMARY_PATH) 'Test Reporter did not write a summary.'
$summary = Get-Content -LiteralPath $env:SUMMARY_PATH -Raw
$documents = @($verify | ForEach-Object { [xml](Get-Content -LiteralPath $_.FullName -Raw) })
$reportedAssemblies = @($documents | ForEach-Object {
    $method = $_.SelectSingleNode("//*[local-name()='TestMethod']")
    [IO.Path]::GetFileName($method.GetAttribute('codeBase'))
})
$projects = 'App', 'ControlPlane', 'UI.Core', 'UI.Wpf', 'UIAutomation'
foreach ($project in $projects) {
    Require ($reportedAssemblies -contains "Desknav.$project.Tests.dll") "No report for Desknav.$project.Tests. Found: $($reportedAssemblies -join ', ')."
}
Require ($summary.Contains('Test suite') -and $summary.Contains('Desknav.ControlPlane.Tests')) 'Summary lacks identifiable suites.'
$failedTests = @($documents | ForEach-Object { $_.SelectNodes("//*[local-name()='UnitTestResult' and @outcome='Failed']") })
if ($env:SCENARIO -eq 'pass') {
    Require ($env:VERIFY_OUTCOME -eq 'success' -and $env:SMOKE_OUTCOME -eq 'success') 'A passing test step failed.'
    Require ($failedTests.Count -eq 0 -and $smoke.Count -eq 1) 'Passing run lacked the desktop report or contained failures.'
    $smokeReport = [xml](Get-Content -LiteralPath $smoke[0].FullName -Raw)
    Require ($smokeReport.SelectNodes("//*[local-name()='UnitTestResult' and @outcome='Passed']").Count -gt 0) 'Desktop smoke reported no passing tests.'
    Write-Output '::notice::Five project TRX reports and one passing desktop TRX; named suites appear in the summary.'
} else {
    Require ($env:VERIFY_OUTCOME -eq 'failure' -and $env:SMOKE_OUTCOME -eq 'skipped') 'The assertion failure did not fail Verify or suppress desktop smoke.'
    Require ($smoke.Count -eq 0 -and $failedTests.Count -eq 1) 'Expected exactly the injected failure and no desktop TRX.'
    $failure = $failedTests[0]
    $message = 'TRX verification: assertion message must survive'
    Require ($failure.GetAttribute('testName').Contains('IntentionalFailureReachesActionsSummary')) 'The expected test was not the one that failed.'
    Require ($failure.SelectSingleNode(".//*[local-name()='Message']").InnerText.Contains($message)) 'TRX lacks the failure message.'
    Require ($failure.SelectSingleNode(".//*[local-name()='StackTrace']").InnerText.Contains('ReportingProbe')) 'TRX lacks the failure stack trace.'
    Require ($summary.Contains('IntentionalFailureReachesActionsSummary') -and $summary.Contains($message)) 'Summary lacks failure name or message.'
    Write-Output '::notice::Intentional failure name and assertion appear in the summary; TRX has stack trace; Verify stayed red and smoke was skipped.'
}
