#Requires -Version 5.1
# Run the process checks with the current PowerShell executable as an isolated child.
$ErrorActionPreference = 'Stop'
$tool = Join-Path $PSScriptRoot 'invoke-cli-check.ps1'
$hostExe = (Get-Process -Id $PID).Path

function Assert-Rejected([scriptblock]$Action, [string]$Pattern) {
    $failure = ''
    try { $null = & $Action }
    catch { $failure = $_.Exception.Message }
    if (!$failure -or $failure -notmatch $Pattern -or $failure.Contains('PRIVATE_PAYLOAD')) {
        throw "CLI gate did not safely report $Pattern."
    }
}
function Invoke-Fixture([string]$Code, [int]$Seconds = 15) {
    & $tool -Executable $hostExe -CliArguments @('-NoProfile', '-NonInteractive', '-Command', $Code) -RequireSuccessJson -TimeoutSeconds $Seconds
}
Assert-Rejected { Invoke-Fixture '''{"ok":"True"}''' } 'success'
Assert-Rejected { Invoke-Fixture '''[{"ok":true}]''' } 'success'
Assert-Rejected { Invoke-Fixture "'PRIVATE_PAYLOAD'; exit 9" } 'exit 9'
Assert-Rejected { Invoke-Fixture 'Start-Sleep -Seconds 30' 1 } 'timed out'
$reply = Invoke-Fixture '[Console]::Error.Write("x" * 100000); ''{"ok":true}'''
if (($reply | ConvertFrom-Json).ok -isnot [bool]) { throw 'Legacy output was lost.' }

. (Join-Path $PSScriptRoot 'cli-contract.ps1')
$probe = [Diagnostics.ProcessStartInfo]::new()
$probe.FileName = $hostExe
$probe.Arguments = '-NoProfile -NonInteractive -Command "[Console]::Error.Write(''Inno Setup Command-Line Compiler''); exit 1"'
$reply = Invoke-BoundedProbe -StartInfo $probe -Label 'compiler help' -TimeoutSeconds 15
if ($reply.ExitCode -ne 1 -or $reply.ErrorText -notmatch 'Inno Setup.*Command-Line Compiler') {
    throw 'Lost a compiler help reply on the error stream.'
}
$probe.Arguments = '-NoProfile -NonInteractive -Command "Start-Sleep -Seconds 30"'
Assert-Rejected { Invoke-BoundedProbe -StartInfo $probe -Label 'compiler help' -TimeoutSeconds 1 } 'compiler help timed out'
$root = Split-Path -Parent $PSScriptRoot
$version = Get-ProductVersion -Root $root
$detect = [ordered]@{
    tool = 'fps-tune'; mode = 'detect'; version = $version.Prefix
    hardware = @{ cpu = 'PRIVATE_PAYLOAD'; gpu = '' }; items = @(@{ id = 'demo' })
}
$list = [ordered]@{ tool = 'fps-tune'; mode = 'list-restore'; version = $version.Prefix; count = 0; backups = @() }
$license = [IO.File]::ReadAllText((Join-Path $root 'LICENSE'))
$notices = [IO.File]::ReadAllText((Join-Path $root 'THIRD-PARTY-NOTICES.txt'))
$cases = @{
    Detect = ($detect | ConvertTo-Json -Depth 5); ListRestore = ($list | ConvertTo-Json)
    Version = "FpsTune $($version.Display)"; License = $license + "`r`n" + $notices
    Installed = '{"managed":true,"complete":true}'; Uninstalled = '{"managed":false}'
}
foreach ($name in $cases.Keys) {
    $messages = @(Assert-CliOutput -Check $name -Text $cases[$name] -Root $root)
    if ($messages.Count) { throw "Unexpected raw output for $name." }
    Assert-Rejected { Assert-CliOutput -Check $name -Text 'PRIVATE_PAYLOAD' -Root $root } $name
}
$detect.items = 'value'
$list.count = 1
Assert-Rejected { Assert-CliOutput Detect ($detect | ConvertTo-Json) $root } 'Detect'
Assert-Rejected { Assert-CliOutput ListRestore ($list | ConvertTo-Json) $root } 'ListRestore'
Assert-Rejected { Assert-CliOutput License $license $root } 'License'
Assert-Rejected { Assert-CliOutput Version "FpsTune $($version.Display)-extra" $root } 'Version'
Assert-Rejected { Assert-CliOutput Installed '{"managed":true,"complete":false}' $root } 'Installed'
Assert-Rejected { Assert-CliOutput Uninstalled '{"managed":"False"}' $root } 'Uninstalled'
Write-Host 'Verified CLI deadlines, exit codes, pipe draining, typed responses, versions and license texts.'
