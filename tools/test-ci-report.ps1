#Requires -Version 5.1
# Deterministic TRX fixtures. Run without VSTest, a checkout token, or a network connection.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-results.ps1')

$temp = Join-Path ([IO.Path]::GetTempPath()) ('fpstune-report-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($temp)
try {
    $trx = Join-Path $temp 'results.trx'
    $summaryPath = Join-Path $temp 'summary.md'
    $valid = @'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>
    <UnitTestResult testName="Tests.Slow(value: PRIVATE)" executionId="11111111-1111-1111-1111-111111111111" duration="00:00:03.015" outcome="Passed" />
    <UnitTestResult testName="Tests.Fast" executionId="22222222-2222-2222-2222-222222222222" duration="00:00:00.125" outcome="Passed" />
  </Results>
  <ResultSummary outcome="Completed">
    <Counters total="2" executed="2" passed="2" failed="0" notExecuted="0" />
  </ResultSummary>
</TestRun>
'@
    function Check-Report([string]$Text, [int]$Code, [string]$Reason) {
        if ($Text) { [IO.File]::WriteAllText($trx, $Text) }
        $report = Get-TestResultReport -Path $trx -ExitCode $Code -Mode full -Seconds 5.4
        if ($report.reason -cne $Reason -or $report.exitCode -ne $Code -or $report.seconds -ne 5.4) {
            throw "Unexpected result ($($report.reason)), expected $Reason."
        }
        return $report
    }
    $null = Check-Report '' 0 'missing-trx'
    $good = Check-Report $valid 0 'passed'
    if ($good.passed -ne 2 -or $good.slowest[0].name -cne 'Tests.Slow' -or $good.slowest[0].seconds -ne 3.015) {
        throw 'Wrong passed count or duration order.'
    }
    $null = Check-Report $valid 7 'test-process'
    $null = Check-Report ($valid.Replace('Completed', 'Aborted')) 0 'incomplete'
    $null = Check-Report ($valid.Replace('executed="2"', 'executed="0"')) 0 'no-tests'
    $null = Check-Report ($valid.Replace('passed="2"', 'passed="1"')) 0 'incomplete'
    $null = Check-Report ($valid.Replace('failed="0"', '')) 0 'invalid-trx'
    $null = Check-Report ($valid.Replace('total="2"', 'total="3"')) 0 'incomplete'
    $null = Check-Report ($valid.Replace('notExecuted="0"', 'notExecuted="1"')) 0 'incomplete'
    $partial = $valid.Replace('executed="2" passed="2"', 'executed="1" passed="1"').Replace('notExecuted="0"', 'notExecuted="1"')
    $partial = $partial.Replace('00.125" outcome="Passed"', '00.125" outcome="NotExecuted"')
    $null = Check-Report $partial 0 'incomplete'
    $null = Check-Report ($partial -replace '<UnitTestResult testName="Tests.Fast"[^>]*/>', '') 0 'incomplete'
    $null = Check-Report ($valid.Replace('UnitTestResult', 'MissingRow')) 0 'incomplete'
    $second = '22222222-2222-2222-2222-222222222222'
    $null = Check-Report ($valid.Replace($second, '11111111-1111-1111-1111-111111111111')) 0 'incomplete'
    $null = Check-Report ($valid.Replace($second, 'invalid')) 0 'incomplete'
    $null = Check-Report ($valid.Replace('executionId=', 'unrelated=')) 0 'incomplete'
    $null = Check-Report ($valid.Replace('Tests.Fast', 'Tests.Slow(value: PRIVATE)')) 0 'passed'
    $null = Check-Report ($valid.Replace('outcome="Passed"', 'outcome="Failed"')) 0 'failed-tests'
    $null = Check-Report '<TestRun/>' 0 'invalid-trx'
    $null = Check-Report '<TestRun' 0 'invalid-trx'
    $null = Check-Report ('<!DOCTYPE TestRun [<!ENTITY name "value">]>' + $valid) 0 'invalid-trx'
    $bad = $valid.Replace('passed="2" failed="0"', 'passed="1" failed="1"').Replace('outcome="Completed"', 'outcome="Failed"')
    $bad = $bad.Replace('03.015" outcome="Passed" />', '03.015" outcome="Failed"><Output><ErrorInfo><Message>System.TimeoutException: PRIVATE</Message></ErrorInfo></Output></UnitTestResult>')
    $failed = Check-Report $bad 1 'failed-tests'
    if ($failed.failures[0].category -ne 'timeout' -or $failed.failed -ne 1 -or
        $failed.failureCounts.timeout -ne 1) { throw 'Missing failure classification.' }
    $many = $bad.Replace('<Results>', '<Results>' + ('<UnitTestResult testName="Tests.Sample" outcome="Failed" />' * 25))
    $all = Check-Report $many 1 'failed-tests'
    if ($all.failures.Count -ne 20 -or $all.failureCounts.timeout -ne 1 -or $all.failureCounts['test-error'] -ne 25) {
        throw 'Failure statistics cannot be limited to the displayed examples.'
    }
    Write-TestResultReport -Report $failed -Directory $temp -StepSummary $summaryPath
    $json = [IO.File]::ReadAllText((Join-Path $temp 'summary.json'))
    $markdown = [IO.File]::ReadAllText($summaryPath)
    if (($json | ConvertFrom-Json).reason -ne 'failed-tests' -or !$markdown.Contains('Tests.Slow') -or
        $json.Contains('PRIVATE') -or $markdown.Contains('PRIVATE')) { throw 'Unsafe or invalid test report.' }
    Write-Host 'Verified TRX gates, failure classification, duration ranking and redaction.'
}
finally { [IO.Directory]::Delete($temp, $true) }

# The last attempt alone would incorrectly claim a 100% pass rate.
$temp = Join-Path ([IO.Path]::GetTempPath()) ('fpstune-jobs-' + [guid]::NewGuid().ToString('N') + '.json')
try {
    [IO.File]::WriteAllText($temp, @'
{"total_count":3,"jobs":[
  {"run_id":101,"id":201,"run_attempt":1,"name":"build","conclusion":"failure","started_at":"2026-01-01T00:00:00Z","completed_at":"2026-01-01T00:00:20Z","steps":[{"name":"Test","conclusion":"failure","started_at":"2026-01-01T00:00:10Z","completed_at":"2026-01-01T00:00:20Z"}]},
  {"run_id":101,"id":202,"run_attempt":2,"name":"build","conclusion":"success","started_at":"2026-01-01T00:00:00Z","completed_at":"2026-01-01T00:00:45Z","steps":[{"name":"Test","conclusion":"success","started_at":"2026-01-01T00:00:10Z","completed_at":"2026-01-01T00:00:40Z"}]},
  {"run_id":102,"id":203,"run_attempt":1,"name":"build","conclusion":"cancelled","steps":[{"name":"Test","conclusion":"skipped"}]}
]}
'@)
    $history = & (Join-Path $PSScriptRoot 'ci-history.ps1') -JobsFile $temp
    if ($history.jobs.Count -ne 3 -or $history.runs -ne 2 -or $history.firstPass -ne 0 -or $history.latestPass -ne 1 -or
        $history.jobs[0].failedStep -ne 'Test' -or $history.jobs[2].seconds -ne $null -or
        $history.success.median -ne 45 -or $history.steps[0].median -ne 30 -or $history.steps[0].count -ne 1) {
        throw 'Retries, missing timestamps or failed jobs distorted timing measurements.'
    }
    Write-Host 'Verified job attempts and successful-step timings.'
}
finally { [IO.File]::Delete($temp) }
