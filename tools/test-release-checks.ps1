#Requires -Version 7.2
# Offline failure cases. No installer, user profile or network is used.
$ErrorActionPreference = 'Stop'
$temp = Join-Path ([IO.Path]::GetTempPath()) ('fpstune-release-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($temp)
try {
    $destination = Join-Path $temp 'ChineseSimplified.isl'
    & {
        function Start-Sleep { param([int]$Seconds) }
        function Invoke-WebRequest {
            param($Uri, $OutFile, $TimeoutSec)
            $probe.Requests++
            if ($probe.Requests -le $failures) {
                $response = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]$status)
                throw [Microsoft.PowerShell.Commands.HttpResponseException]::new('fixture', $response)
            }
            [IO.File]::WriteAllText($OutFile, 'tampered translation')
        }
        foreach ($fixture in @(@(503, 1, 2), @(429, 3, 3), @(404, 3, 1), @(200, 0, 1))) {
            $status, $failures, $expected = $fixture
            $probe = [pscustomobject]@{ Requests = 0 }
            $reason = ''
            $retries = @()
            try {
                & (Join-Path $PSScriptRoot 'ci-inno-language.ps1') -Destination $destination -WarningAction SilentlyContinue -WarningVariable retries
            }
            catch { $reason = $_.Exception.Message }
            if (!$reason -or $probe.Requests -ne $expected -or $retries.Count -ne ($expected - 1) -or (Test-Path -LiteralPath $destination)) {
                throw "Unexpected Inno request result for $status ($($probe.Requests) calls, $reason)."
            }
            if ($failures -lt $expected -and $reason -notmatch 'checksum') { throw "Missing integrity failure: $reason" }
        }
    }
    Write-Host 'Verified bounded transient retries, terminal HTTP errors and translation integrity.'
}
finally { [IO.Directory]::Delete($temp, $true) }

. (Join-Path $PSScriptRoot 'release-build-context.ps1')
function Assert-Fails([scriptblock]$Action, [string]$Expected) {
    $errorText = ''
    try { $null = & $Action } catch { $errorText = $_.Exception.Message }
    if ($errorText -notlike "*$Expected*") { throw "Expected $Expected ($errorText)." }
}
$temp = Join-Path ([IO.Path]::GetTempPath()) ('fpstune-plan-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($temp)
try {
    $head = 'a' * 40
    $other = 'b' * 40
    foreach ($choice in @(
        @('pull_request', '', 'candidate'), @('pull_request', $head, 'candidate'),
        @('push', $other, 'candidate'), @('push', $head, 'release'), @('push', '', 'release'),
        @('workflow_dispatch', $other, 'release')
    )) {
        $mode = Get-CiPackageMode -EventName $choice[0] -SourceIdentity $head -TagCommit $choice[1]
        if ($mode -ne $choice[2]) { throw "Unexpected packaging mode for $($choice[0])." }
        $options = Get-CiPackageArguments -Root $temp -Mode $mode
        if ($mode -eq 'candidate') {
            if (!$options.Candidate -or !$options.VerifyCandidate -or
                $options.OutputDirectory -ne (Join-Path $temp 'work/ci-candidate')) { throw 'Unsafe candidate arguments.' }
        }
        elseif ($options.Count) { throw 'Formal builds must retain all normal release checks.' }
    }
    & {
        function Get-ReleaseTagCommit { return $other }
        Assert-Fails { Assert-ReleaseTagAvailable $temp '1.2.3' $head } 'already points'
        Assert-ReleaseTagAvailable $temp '1.2.3' $other
    }
    Assert-Fails { Resolve-ReleaseOutputDirectory $temp (Join-Path $temp 'work/../dist') -Candidate } 'escapes'
    Assert-Fails { Resolve-ReleaseOutputDirectory $temp (Join-Path $temp 'dist') } 'requires -Candidate'
    Assert-Fails { Resolve-ReleaseOutputDirectory $temp '' -Candidate } 'explicit'
    $payload = Join-Path $temp 'payload'
    [void][IO.Directory]::CreateDirectory($payload)
    $exe = Join-Path $payload 'FpsTune.exe'
    [IO.File]::WriteAllText($exe, 'synthetic')
    $manifest = ((Get-ReleasePayloadManifest $payload) -join "`n") + "`n"
    [IO.File]::WriteAllText((Join-Path $payload 'fpstune-install-files.txt'), $manifest)
    Assert-ReleasePayloadManifest $payload
    [IO.File]::WriteAllText($exe, 'different')
    Assert-Fails { Assert-ReleasePayloadManifest $payload } 'differ'
    $outside = Join-Path $temp 'outside'
    [void][IO.Directory]::CreateDirectory($outside)
    [IO.File]::WriteAllText((Join-Path $outside 'unexpected.dll'), 'must never be packaged')
    $link = Join-Path $payload 'linked'
    # Creating a junction on Windows does not require Developer Mode or administrator rights.
    $kind = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    [void](New-Item -Path $link -ItemType $kind -Target $outside)
    try { Assert-Fails { Get-ReleasePayloadManifest $payload } 'reparse point' }
    finally { Remove-Item -LiteralPath $link -Force }
    if (![IO.File]::Exists((Join-Path $outside 'unexpected.dll'))) { throw 'Junction target was modified.' }
    Write-Host 'Verified CI package selection, formal tag protection, candidate boundaries and payload tamper checks.'
}
finally { [IO.Directory]::Delete($temp, $true) }

# Git quotes non-ASCII file names in porcelain status by default. Test the actual Git
# boundary with a private disposable checkout, including a non-English source file.
$repo = Join-Path ([IO.Path]::GetTempPath()) ('fpstune-source-' + [guid]::NewGuid().ToString('N'))
try {
    git init --quiet $repo
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create Git fixture.' }
    $source = Join-Path $repo 'FpsTune.Wpf'
    [void][IO.Directory]::CreateDirectory($source)
    [IO.File]::WriteAllText((Join-Path $source 'App.cs'), '// tracked')
    git -C $repo config core.quotePath true
    if ($LASTEXITCODE -ne 0) { throw 'Cannot configure Git fixture.' }
    git -C $repo add -- FpsTune.Wpf
    if ($LASTEXITCODE -ne 0) { throw 'Cannot stage Git fixture.' }
    git -C $repo -c user.name=Fixture -c user.email=fixture@localhost commit --quiet --no-gpg-sign -m Initial
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create fixture commit.' }
    [IO.File]::WriteAllText((Join-Path $repo 'notes.txt'), 'ignored outside build inputs')
    $clean = Get-ReleaseSourceIdentity $repo
    if ($clean -cne (git -C $repo rev-parse HEAD)) { throw 'Wrong clean identity.' }
    Assert-ReleaseTagAvailable $repo '1.2.3' $clean
    # A shallow checkout can omit a tag pointing to an older commit. It may
    # still build a candidate, but cannot prove a formal version is unused.
    $shallow = Join-Path $repo 'shallow'
    git clone --quiet --no-local --depth=1 $repo $shallow
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create shallow Git fixture.' }
    Assert-ReleaseTagAvailable $shallow '1.2.3' $clean -Candidate
    Assert-Fails { Assert-ReleaseTagAvailable $shallow '1.2.3' $clean } 'shallow'
    $original = Get-ReleaseSourceIdentity $repo -Candidate -VerifyCandidate
    $extra = Join-Path $source '本地测试.cs'
    [IO.File]::WriteAllText($extra, '// untracked')
    Assert-Fails { Get-ReleaseSourceIdentity $repo } 'clean tracked source'
    Assert-Fails { Get-ReleaseSourceIdentity $repo -Candidate -VerifyCandidate } 'clean tracked source'
    if ($original -ceq (Get-ReleaseSourceIdentity $repo -Candidate)) { throw 'Candidate omitted untracked input.' }
    [IO.File]::Delete($extra)
    [IO.File]::WriteAllText((Join-Path $source 'App.cs'), '// modified')
    Assert-Fails { Get-ReleaseSourceIdentity $repo } 'clean tracked source'
    Write-Host 'Verified clean source, Unicode inputs, shallow checkout protection and local candidate identity.'
}
finally { if (Test-Path -LiteralPath $repo) { Remove-Item -LiteralPath $repo -Recurse -Force } }
