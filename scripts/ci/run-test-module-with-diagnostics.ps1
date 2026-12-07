[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $AssemblyPath,

    [Parameter(Mandatory)]
    [string] $ReportPath,

    [Parameter(Mandatory)]
    [ValidateRange(1, [int]::MaxValue)]
    [int] $MinimumExpectedTests,

    [ValidateRange(0, [int]::MaxValue)]
    [int] $MinimumExecutedTests = 0,

    [ValidateRange(0, [int]::MaxValue)]
    [int] $WarningWorkingSetMiB = 0,

    [ValidateRange(0, [int]::MaxValue)]
    [int] $FailureWorkingSetMiB = 0
)

$ErrorActionPreference = 'Stop'
# TRX total includes ignored cases; MTP's minimum counts only executed cases.
# Keep both requirements so an expected skip cannot hide a missing test.
$minimumExecuted = if ($MinimumExecutedTests -eq 0) { $MinimumExpectedTests } else { $MinimumExecutedTests }
if ($minimumExecuted -gt $MinimumExpectedTests) {
    throw 'MinimumExecutedTests cannot exceed MinimumExpectedTests.'
}
$resolvedAssembly = (Resolve-Path -LiteralPath $AssemblyPath).Path
$resolvedReport = [System.IO.Path]::GetFullPath($ReportPath)
$reportDirectory = Split-Path -Parent $resolvedReport
if (-not [string]::IsNullOrWhiteSpace($reportDirectory)) {
    New-Item -ItemType Directory -Force -Path $reportDirectory | Out-Null
}
$trxFileName = ".test-results-$([Guid]::NewGuid().ToString('N')).trx"
$trxPath = Join-Path $reportDirectory $trxFileName

$startInfo = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
$startInfo.ArgumentList.Add($resolvedAssembly)
$startInfo.ArgumentList.Add('--minimum-expected-tests')
$startInfo.ArgumentList.Add($minimumExecuted.ToString([System.Globalization.CultureInfo]::InvariantCulture))
$startInfo.ArgumentList.Add('--progress')
$startInfo.ArgumentList.Add('off')
$startInfo.ArgumentList.Add('--report-trx')
$startInfo.ArgumentList.Add('--report-trx-filename')
$startInfo.ArgumentList.Add($trxFileName)
$startInfo.ArgumentList.Add('--results-directory')
$startInfo.ArgumentList.Add($reportDirectory)
$startInfo.UseShellExecute = $false
$startInfo.CreateNoWindow = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true

$process = [System.Diagnostics.Process]::new()
$process.StartInfo = $startInfo
$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
if (-not $process.Start()) {
    throw "Could not start test module '$resolvedAssembly'."
}

$standardOutput = $process.StandardOutput.ReadToEndAsync()
$standardError = $process.StandardError.ReadToEndAsync()
$peakWorkingSetBytes = 0L
$peakPrivateBytes = 0L
$peakAggregateDotnetWorkingSetBytes = 0L
while (-not $process.HasExited) {
    $process.Refresh()
    $peakWorkingSetBytes = [Math]::Max($peakWorkingSetBytes, $process.WorkingSet64)
    $peakPrivateBytes = [Math]::Max($peakPrivateBytes, $process.PrivateMemorySize64)
    $aggregateDotnetWorkingSetBytes = 0L
    foreach ($dotnetProcess in [System.Diagnostics.Process]::GetProcessesByName('dotnet')) {
        try {
            $dotnetProcess.Refresh()
            $aggregateDotnetWorkingSetBytes += $dotnetProcess.WorkingSet64
        }
        catch [System.InvalidOperationException] {
            # A process can exit between enumeration and sampling.
        }
        finally {
            $dotnetProcess.Dispose()
        }
    }
    $peakAggregateDotnetWorkingSetBytes = [Math]::Max($peakAggregateDotnetWorkingSetBytes, $aggregateDotnetWorkingSetBytes)
    Start-Sleep -Milliseconds 100
}
$process.WaitForExit()
$stopwatch.Stop()
$null = $standardOutput.GetAwaiter().GetResult()
$null = $standardError.GetAwaiter().GetResult()

$testCount = 0
$passedTestCount = 0
$failedTestCount = 0
$testReportStatus = 'missing'
if (Test-Path -LiteralPath $trxPath) {
    $testReportStatus = 'invalid'
    try {
        [xml] $trx = Get-Content -LiteralPath $trxPath -Raw
        $counters = $trx.SelectSingleNode("//*[local-name()='Counters']")
        if ($null -ne $counters) {
            foreach ($name in @('total', 'passed', 'failed')) {
                $count = 0
                if (-not [int]::TryParse($counters.GetAttribute($name), [ref]$count) -or $count -lt 0) {
                    throw 'Invalid test counter.'
                }
            }
            $testCount = [int]$counters.GetAttribute('total')
            $passedTestCount = [int]$counters.GetAttribute('passed')
            $failedTestCount = [int]$counters.GetAttribute('failed')
            $testReportStatus = 'available'
        }
    }
    catch {
        # Retain the diagnostic report even when the test report is unreadable.
        # Do not copy the exception or TRX: either can contain test payloads.
        $testReportStatus = 'invalid'
    }
    finally {
        [System.IO.File]::Delete($trxPath)
    }
}
$workingSetMiB = [Math]::Round($peakWorkingSetBytes / 1MB, 1)
$privateMiB = [Math]::Round($peakPrivateBytes / 1MB, 1)
$aggregateDotnetWorkingSetMiB = [Math]::Round($peakAggregateDotnetWorkingSetBytes / 1MB, 1)
$moduleName = [System.IO.Path]::GetFileNameWithoutExtension($resolvedAssembly)
$executedTestCount = $passedTestCount + $failedTestCount
$failureReasons = @(
    if ($process.ExitCode -ne 0) { 'test-process-exit' }
    if ($testReportStatus -ne 'available') { "test-report-$testReportStatus" }
    # MTP exit code 9 also covers a shortfall after excluding skipped cases.
    if ($process.ExitCode -eq 9 -or $testCount -lt $MinimumExpectedTests -or $executedTestCount -lt $minimumExecuted) { 'test-count-below-minimum' }
    if ($failedTestCount -gt 0) { 'test-failures' }
    if ($FailureWorkingSetMiB -gt 0 -and $workingSetMiB -ge $FailureWorkingSetMiB) { 'working-set-budget-exceeded' }
)
$status = if ($failureReasons.Count -gt 0) {
    'failed'
}
elseif ($WarningWorkingSetMiB -gt 0 -and $workingSetMiB -ge $WarningWorkingSetMiB) {
    'warning'
}
else {
    'passed'
}

[ordered]@{
    module = $moduleName
    status = $status
    failureReasons = @($failureReasons)
    testReportStatus = $testReportStatus
    testCount = $testCount
    passedTestCount = $passedTestCount
    failedTestCount = $failedTestCount
    executedTestCount = $executedTestCount
    minimumExpectedTests = $MinimumExpectedTests
    minimumExecutedTests = $minimumExecuted
    durationSeconds = [Math]::Round($stopwatch.Elapsed.TotalSeconds, 3)
    peakWorkingSetMiB = $workingSetMiB
    peakPrivateMemoryMiB = $privateMiB
    peakAggregateDotnetWorkingSetMiB = $aggregateDotnetWorkingSetMiB
    warningWorkingSetMiB = $WarningWorkingSetMiB
    failureWorkingSetMiB = $FailureWorkingSetMiB
    exitCode = $process.ExitCode
    sourceRevision = $env:GITHUB_SHA
    runId = $env:GITHUB_RUN_ID
    runAttempt = $env:GITHUB_RUN_ATTEMPT
    runnerOs = $env:RUNNER_OS
    runtime = [System.Runtime.InteropServices.RuntimeInformation]::FrameworkDescription
    os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
} | ConvertTo-Json | Set-Content -LiteralPath $resolvedReport -Encoding utf8

$reasonSummary = if ($failureReasons.Count -gt 0) { $failureReasons -join ', ' } else { '-' }
$summary = "${moduleName}: $testCount tests ($passedTestCount passed, $failedTestCount failed), $([Math]::Round($stopwatch.Elapsed.TotalSeconds, 1)) s, $workingSetMiB MiB working set, $privateMiB MiB private, $aggregateDotnetWorkingSetMiB MiB aggregate dotnet, status $status, reasons $reasonSummary"
Write-Host $summary
if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_STEP_SUMMARY)) {
    "| $moduleName | $testCount ($passedTestCount passed, $failedTestCount failed) | $([Math]::Round($stopwatch.Elapsed.TotalSeconds, 1)) | $workingSetMiB | $privateMiB | $aggregateDotnetWorkingSetMiB | $status | $reasonSummary |" |
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
}

if ($status -eq 'failed') {
    throw "Test module '$moduleName' failed: $reasonSummary. See '$resolvedReport' for counts, exit code and budgets; rerun directly for test failure details."
}
if ($status -eq 'warning') {
    Write-Warning "Test module '$moduleName' peaked at $workingSetMiB MiB working set; warning budget is $WarningWorkingSetMiB MiB."
}
