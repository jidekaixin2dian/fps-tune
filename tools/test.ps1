#Requires -Version 5.1
<#
Runs the project tests with a loopback preflight and checks the TRX result.
Each run keeps results.trx, vstest.log and a compact summary.json under work/test-results/.
No elevation, firewall changes, permission changes, or automatic retries.
Examples:
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/test.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/test.ps1 -NoBuild
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/test.ps1 -Filter FullyQualifiedName~UpdateFlowTests
  powershell -NoProfile -ExecutionPolicy Bypass -File tools/test.ps1 -Fast
Filter layers:
  -Full (default)  every test, identical to the historical behavior.
  -Fast            skips tests marked [Trait("Speed", "Slow")] (real rendering, screenshots,
                   windows, audio devices, live network setup). Implemented as the VSTest
                   filter Speed!=Slow, combinable with -Filter.
ExecutionPolicy applies only to this PowerShell process; no persistent policy is changed.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$NoBuild,
    [switch]$NoRestore,
    [string]$Filter = '',
    [switch]$Fast,
    [switch]$Full
)

try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$ErrorActionPreference = 'Stop'
$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectPath = Join-Path $repoRoot 'FpsTune.Wpf.Tests\FpsTune.Wpf.Tests.csproj'

# Single source of truth for the fast/slow split: the test assembly carries
# [Trait("Speed", "Slow")] on real-rendering / screenshot / window / device tests,
# and -Fast keeps every test that is not marked Slow. -Full is the unchanged default.
$slowTraitFilter = 'Speed!=Slow'
if ($Fast -and $Full) {
    [Console]::Error.WriteLine('FAIL: -Fast and -Full are mutually exclusive; -Full is already the default.')
    exit 1
}
$mode = if ($Fast -and $Filter) { 'fast-filtered' }
elseif ($Filter) { 'filtered' }
elseif ($Fast) { 'fast' }
else { 'full' }
$effectiveFilter = if (-not $Fast) { $Filter }
elseif ($Filter) { '(' + $Filter + ')&(' + $slowTraitFilter + ')' }
else { $slowTraitFilter }

function Assert-TestTransport {
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $client = [System.Net.Sockets.TcpClient]::new()
    $accepted = $null
    $pending = $null
    try {
        $listener.Start(1)
        $port = ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
        $pending = $client.BeginConnect([System.Net.IPAddress]::Loopback, $port, $null, $null)
        if (-not $pending.AsyncWaitHandle.WaitOne(3000)) {
            throw 'Local test transport did not connect within 3 seconds.'
        }
        $client.EndConnect($pending)
        $accepted = $listener.AcceptTcpClient()
    }
    catch {
        $cause = $_.Exception
        while ($cause.InnerException) { $cause = $cause.InnerException }
        if ($cause -is [System.Net.Sockets.SocketException] -and $cause.NativeErrorCode -eq 10013) {
            throw ('Testhost cannot connect to localhost: socket access denied (10013). ' +
                'Run this command in a normal local execution context approved by the runtime. ' +
                'Do not increase VSTEST_CONNECTION_TIMEOUT or disable the firewall. Tests were not started.')
        }
        throw ('Local test transport preflight failed: ' + $cause.Message + ' Tests were not started.')
    }
    finally {
        if ($pending) { $pending.AsyncWaitHandle.Close() }
        if ($accepted) { $accepted.Dispose() }
        $client.Dispose()
        $listener.Stop()
    }
}

. (Join-Path $PSScriptRoot 'test-results.ps1')
$summaryLine = $null
try {
    $runName = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff') + '-' + [Guid]::NewGuid().ToString('N')
    $resultDir = Join-Path $repoRoot ('work\test-results\' + $runName)
    [void][System.IO.Directory]::CreateDirectory($resultDir)
    $trxPath = Join-Path $resultDir 'results.trx'
    $diagPath = Join-Path $resultDir 'vstest.log'
    try { Assert-TestTransport }
    catch {
        $report = Get-TestResultReport -Path $trxPath -ExitCode -1 -Mode $mode -Seconds 0
        $report.reason = 'transport'
        Write-TestResultReport -Report $report -Directory $resultDir -StepSummary $env:GITHUB_STEP_SUMMARY
        throw
    }
    $testArgs = @('test', $projectPath, '-c', $Configuration, '-p:UseSharedCompilation=false',
        '--logger', 'trx;LogFileName=results.trx', '--results-directory', $resultDir, '--diag', $diagPath)
    if ($NoBuild) { $testArgs += '--no-build' }
    if ($NoRestore) { $testArgs += '--no-restore' }
    if ($effectiveFilter) { $testArgs += @('--filter', $effectiveFilter) }
    Write-Host ('Mode: ' + $mode + $(if ($effectiveFilter) { ' (filter: ' + $effectiveFilter + ')' } else { ' (no filter)' }))
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    & dotnet @testArgs
    $testExitCode = $LASTEXITCODE
    $clock.Stop()
    Write-Host ('Test evidence: ' + $resultDir)
    $report = Get-TestResultReport -Path $trxPath -ExitCode $testExitCode -Mode $mode -Seconds $clock.Elapsed.TotalSeconds
    $summaryLine = "mode=$mode executed=$($report.executed) passed=$($report.passed) failed=$($report.failed) skipped=$($report.skipped) seconds=$($report.seconds)"
    Write-TestResultReport -Report $report -Directory $resultDir -StepSummary $env:GITHUB_STEP_SUMMARY
    if ($report.reason -ne 'passed') {
        throw "Test gate failed ($($report.reason), dotnet test exit code $testExitCode). Inspect results.trx and vstest.log."
    }
    Write-Host ('VERIFIED: ' + $report.passed + '/' + $report.executed + ' executed tests passed (TRX checked).')
    Write-Host $summaryLine
    exit 0
}
catch {
    [Console]::Error.WriteLine('FAIL: ' + $_.Exception.Message)
    if ($summaryLine) { Write-Host $summaryLine }
    exit 1
}
