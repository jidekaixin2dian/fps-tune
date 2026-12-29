#Requires -Version 5.1
# Only stable test identifiers and categories leave the TRX. Parameters, paths, stdout
# and exception text stay in the original local evidence directory.
function Get-TestResultReport {
    param([string]$Path, [int]$ExitCode, [string]$Mode, [double]$Seconds)
    $report = [pscustomobject][ordered]@{
        schema = 1; mode = $Mode; seconds = [Math]::Round($Seconds, 3); exitCode = $ExitCode
        reason = 'missing-trx'; total = 0; executed = 0; passed = 0; failed = 0; skipped = 0
        failureCounts = [ordered]@{}; failures = @(); slowest = @()
    }
    if (-not [IO.File]::Exists($Path)) { return $report }
    $report.reason = 'invalid-trx'
    try {
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null
        $reader = [Xml.XmlReader]::Create($Path, $settings)
        $trx = [Xml.XmlDocument]::new()
        $trx.XmlResolver = $null
        try { $trx.Load($reader) } finally { $reader.Dispose() }
        $summaries = $trx.SelectNodes('/*[local-name()="TestRun"]/*[local-name()="ResultSummary"]')
        if ($summaries.Count -ne 1) { return $report }
        $counters = $summaries[0].SelectNodes('./*[local-name()="Counters"]')
        if ($counters.Count -ne 1) { return $report }
        foreach ($key in 'total', 'executed', 'passed', 'failed', 'notExecuted') {
            $value = $counters[0].GetAttribute($key)
            if ($value -notmatch '^[0-9]+$') { return $report }
            if ($key -eq 'notExecuted') { $key = 'skipped' }
            $report.$key = [int]$value
        }
    }
    catch { return $report }

    $passedRows = $skippedRows = 0
    $executions = [Collections.Generic.HashSet[guid]]::new()
    $rows = foreach ($row in $trx.SelectNodes('/*/*[local-name()="Results"]/*[local-name()="UnitTestResult"]')) {
        $name = [regex]::Match($row.GetAttribute('testName'), '^[A-Za-z0-9_.+]{1,160}').Value
        if (!$name) { $name = 'unnamed' }
        $duration = [TimeSpan]::Zero
        $null = [TimeSpan]::TryParse($row.GetAttribute('duration'), [cultureinfo]::InvariantCulture, [ref]$duration)
        $elapsed = [math]::Round($duration.TotalSeconds, 3)
        $outcome = $row.GetAttribute('outcome')
        if ($outcome -eq 'Passed') {
            $passedRows++
            # Display names can repeat for parameterized cases. Execution IDs must not.
            $id = [guid]::Empty
            if ([guid]::TryParse($row.GetAttribute('executionId'), [ref]$id) -and $id -ne [guid]::Empty) {
                [void]$executions.Add($id)
            }
        }
        elseif ($outcome -eq 'NotExecuted') { $skippedRows++ }
        else {
            $detail = $row.SelectSingleNode('./*[local-name()="Output"]/*[local-name()="ErrorInfo"]/*[local-name()="Message"]')
            $category = switch -Regex ([string]$detail.InnerText) {
                'TimeoutException|timed out|did not finish|deadline' { 'timeout'; break }
                'UnauthorizedAccess|access (is )?denied|permission denied' { 'permission'; break }
                'FileNotFound|DirectoryNotFound|DllNotFound|BadImageFormat|PlatformNotSupported' { 'environment'; break }
                'IOException|sharing violation' { 'io'; break }
                'Assert\.|XunitException' { 'assertion'; break }
                default { 'test-error' }
            }
            $report.failureCounts[$category] = 1 + [int]$report.failureCounts[$category]
            if ($report.failures.Count -lt 20) {
                $report.failures += [pscustomobject]@{ name = $name; category = $category; seconds = $elapsed }
            }
        }
        [pscustomobject]@{ name = $name; seconds = $elapsed }
    }
    $report.slowest = @($rows | Sort-Object seconds -Descending | Select-Object -First 10)
    $report.reason = if ($report.failed -gt 0 -or $report.failures.Count) { 'failed-tests' }
    elseif ($ExitCode -ne 0) { 'test-process' }
    elseif ($report.executed -le 0) { 'no-tests' }
    # -Fast and -Filter select tests before execution. A NotExecuted result *inside*
    # that selection is never a complete pass, even if dotnet test exits zero.
    elseif ($report.skipped -ne 0 -or $skippedRows -ne 0 -or $report.total -ne $report.executed -or
        $report.passed -ne $report.executed -or $passedRows -ne $report.passed -or
        $executions.Count -ne $passedRows -or
        $summaries[0].GetAttribute('outcome') -notin @('Completed', 'Passed')) {
        'incomplete'
    }
    else { 'passed' }
    return $report
}

function Write-TestResultReport {
    param($Report, [string]$Directory, [string]$StepSummary)
    $encoding = [Text.UTF8Encoding]::new($false)
    $json = ConvertTo-Json -InputObject $Report -Depth 5
    [IO.File]::WriteAllText((Join-Path $Directory 'summary.json'), $json, $encoding)
    if (!$StepSummary) { return }
    $lines = @(
        "### Tests ($($Report.mode)) - $($Report.reason)"
        "Elapsed $($Report.seconds) s / total $($Report.total) / executed $($Report.executed) / passed $($Report.passed) / failed $($Report.failed) / skipped $($Report.skipped) / exit $($Report.exitCode)"
        foreach ($category in $Report.failureCounts.Keys) { "- $category ($($Report.failureCounts[$category]))" }
        ''
        'Category | Test | Seconds'
        '--- | --- | ---:'
        foreach ($failure in $Report.failures) { '{0} | `{1}` | {2}' -f $failure.category, $failure.name, $failure.seconds }
        foreach ($slow in $Report.slowest) { 'slowest | `{0}` | {1}' -f $slow.name, $slow.seconds }
    )
    [IO.File]::AppendAllText($StepSummary, ($lines -join "`n") + "`n`n", $encoding)
}
