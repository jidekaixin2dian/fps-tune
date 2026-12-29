#Requires -Version 5.1
<#
.SYNOPSIS
  Inspect push CI timings and failed steps, retaining every job attempt. Read-only, no workflow token needed.
.EXAMPLE
  ./tools/ci-history.ps1 -Workflow build -Count 8 -Json
.EXAMPLE
  $history = ./tools/ci-history.ps1 -JobsFile @('jobs-1.json', 'jobs-2.json')
  $history.jobs | Format-Table run, attempt, conclusion, seconds, failedStep
.NOTES
  Inputs are GitHub REST jobs responses for one single-job workflow, with filter=all.
  Times are job wall time (excluding the queue). Medians/p95 exclude failed, skipped and cancelled jobs.
  The two pass counts use the same denominator, including cancelled runs.
#>
[CmdletBinding(DefaultParameterSetName='Remote')]
param(
    [Parameter(ParameterSetName='Remote')][ValidateSet('build', 'smoke')][string]$Workflow = 'build',
    [Parameter(ParameterSetName='Remote')][ValidateRange(1,25)][int]$Count = 8,
    [Parameter(ParameterSetName='Remote')][ValidatePattern('^[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+$')]
    [string]$Repository = 'jidekaixin2dian/fps-tune',
    [Parameter(ParameterSetName='Local', Mandatory)][string[]]$JobsFile,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'
function Get-JobPages {
    if ($JobsFile) {
        foreach ($file in $JobsFile) { Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json }
        return
    }
    $api = "https://api.github.com/repos/$Repository/actions"
    $runs = Invoke-RestMethod -Uri "$api/workflows/$Workflow.yml/runs?branch=main&event=push&per_page=$Count" -TimeoutSec 30
    foreach ($run in $runs.workflow_runs) {
        Invoke-RestMethod -Uri "$api/runs/$([long]$run.id)/jobs?filter=all&per_page=100" -TimeoutSec 30
    }
}

function Get-ElapsedSeconds($Entry) {
    if (!$Entry.started_at -or !$Entry.completed_at) { return $null }
    $span = [datetimeoffset]$Entry.completed_at - [datetimeoffset]$Entry.started_at
    if ($span.Ticks -ge 0) { return [math]::Round($span.TotalSeconds, 3) }
}

function Get-Distribution($Entries) {
    $times = @($Entries | Where-Object { $null -ne $_.seconds } | ForEach-Object { $_.seconds } | Sort-Object)
    $n = $times.Count
    if (!$n) { return [pscustomobject]@{ count = 0; median = $null; p95 = $null } }
    $middle = [int][math]::Floor($n / 2)
    $median = if ($n % 2) { $times[$middle] } else { ($times[$middle-1] + $times[$middle]) / 2 }
    return [pscustomobject]@{ count = $n; median = $median; p95 = $times[[math]::Ceiling($n * 0.95) - 1] }
}

$jobs = @(foreach ($page in Get-JobPages) {
    if ($null -eq $page.jobs -or $page.total_count -ne $page.jobs.Count) { throw 'Missing or truncated job history.' }
    foreach ($job in $page.jobs) {
        $steps = @(foreach ($step in $job.steps) {
            [pscustomobject]@{ name = $step.name; conclusion = $step.conclusion; seconds = Get-ElapsedSeconds $step }
        })
        $failure = $steps | Where-Object { $_.conclusion -in @('failure', 'timed_out', 'action_required') } | Select-Object -First 1
        [pscustomobject][ordered]@{
            run = $job.run_id; attempt = $job.run_attempt; job = $job.id; name = $job.name; sha = $job.head_sha
            startedAt = $job.started_at; conclusion = $job.conclusion; seconds = Get-ElapsedSeconds $job
            failedStep = $failure.name; steps = $steps
        }
    }
})
if (!$jobs.Count) { throw 'No job data available.' }
$groups = @($jobs | Group-Object run)
$first = $latest = 0
foreach ($group in $groups) {
    $attempts = @($group.Group | Sort-Object attempt)
    if ($attempts[0].attempt -eq 1 -and $attempts[0].conclusion -eq 'success') { $first++ }
    if ($attempts[-1].conclusion -eq 'success') { $latest++ }
}
$successes = @($jobs | Where-Object conclusion -eq 'success')
$byStep = @($successes | ForEach-Object { $_.steps } | Where-Object conclusion -eq 'success' |
    Group-Object name | ForEach-Object {
        $times = Get-Distribution $_.Group
        [pscustomobject]@{ name = $_.Name; count = $times.count; median = $times.median; p95 = $times.p95 }
    } | Sort-Object median -Descending)
$result = [pscustomobject][ordered]@{
    schema = 1; runs = $groups.Count; firstPass = $first; latestPass = $latest
    success = Get-Distribution $successes; steps = $byStep; jobs = $jobs
}
if ($Json) { $result | ConvertTo-Json -Depth 6 } else { $result }
