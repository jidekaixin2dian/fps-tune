#Requires -Version 7.2
<#
.SYNOPSIS
  Run the same Windows verification steps locally and in the build workflow.
.EXAMPLE
  pwsh -NoProfile -File ./tools/ci.ps1
.EXAMPLE
  pwsh -NoProfile -File ./tools/ci.ps1 -Fast
.EXAMPLE
  pwsh -NoProfile -File ./tools/ci.ps1 -Stage Gates
.NOTES
  The default runs all four stages. Only use -Stage Test after a Release build.
  Packaging, installation and publication are separate workflow steps.
#>
[CmdletBinding()]
param(
    [ValidateSet('All','Gates','Restore','Build','Test')][string]$Stage = 'All',
    [switch]$Fast
)
$ErrorActionPreference = 'Stop'
if ($Fast -and $Stage -notin 'All','Test') { throw '-Fast only applies to All or Test.' }
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    $project = 'FpsTune.Wpf.Tests/FpsTune.Wpf.Tests.csproj'
    if ($Stage -in 'All','Gates') {
        . ./tools/release-build-context.ps1
        $tracked = @(git -c core.quotePath=false ls-files)
        if ($LASTEXITCODE -ne 0 -or !$tracked.Count) { throw 'Cannot enumerate tracked files.' }
        Assert-TrackedFiles -Paths $tracked
        ./tools/test-tracked-files.ps1
        ./tools/test-ci-report.ps1
        ./tools/test-release-checks.ps1
        ./tools/test-cli-check.ps1
    }
    if ($Stage -in 'All','Restore') {
        dotnet restore $project --locked-mode
        if ($LASTEXITCODE -ne 0) { throw "Locked restore failed ($LASTEXITCODE)." }
    }
    if ($Stage -in 'All','Build') {
        # Build the app through the project reference, including its license target.
        dotnet build $project -c Release --no-restore -warnaserror
        if ($LASTEXITCODE -ne 0) { throw "Release build failed ($LASTEXITCODE)." }
    }
    if ($Stage -in 'All','Test') {
        ./tools/test.ps1 -NoBuild -NoRestore -Full:(!$Fast) -Fast:$Fast
        if ($LASTEXITCODE -ne 0) { throw 'Tests or TRX validation failed.' }
    }
}
finally { Pop-Location }
