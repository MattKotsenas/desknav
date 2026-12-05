param([string]$Project, [string]$Method, [string]$Report, [switch]$NoBuild, [switch]$Ordinary, [int]$Minimum = 1)

$PSNativeCommandUseErrorActionPreference = $false

$arguments = @()
if ($NoBuild) { $arguments += '--no-build' }
if (!$Ordinary) { $arguments += '--explicit', 'only' }
dotnet test --project $Project -c Release @arguments --filter-method "*$Method" --minimum-expected-tests $Minimum --results-directory $pwd --report-xunit --report-xunit-filename "$Report.xml" 2>&1 | Tee-Object -FilePath "$Report.log"
$result = $LASTEXITCODE
if ($result -ne 0) {
    if (Test-Path "$Report.xml") {
        [xml]$xml = Get-Content "$Report.xml" -Raw
        foreach ($failure in $xml.SelectNodes('//test/failure')) {
            $message = ($failure.SelectSingleNode('message').InnerText + "`n" +
                $failure.SelectSingleNode('stack-trace').InnerText).Replace('%','%25').Replace("`r",'%0D').Replace("`n",'%0A')
            Write-Host "::error title=${Method}::$message"
        }
    }
    $tail = ((Get-Content "$Report.log" -Tail 24) -join "`n").Replace('%','%25').Replace("`r",'%0D').Replace("`n",'%0A')
    Write-Host "::error::$tail"
    throw "$Method failed with exit code $result"
}
