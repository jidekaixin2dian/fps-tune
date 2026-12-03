# Build final release: offline self-contained folder + lite framework-dependent folder + portable zip.
#
# Directory deployment (no single-file self-extraction) eliminates the ~1.3s cold
# extraction overhead while keeping both an offline full installer and a ~3-4 MB
# framework-dependent portable/lite installer.
#
# A release build requires clean committed source. A local candidate uses a
# separate output directory and embeds a hash of the actual worktree inputs.
[CmdletBinding()]
param(
    [switch]$Candidate,
    [string]$OutputDirectory,
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$proj = Join-Path $root 'FpsTune.Wpf\FpsTune.Wpf.csproj'
$propsPath = Join-Path $root 'Directory.Build.props'
. (Join-Path $root 'tools/release-build-context.ps1')
$dist = Resolve-ReleaseOutputDirectory $root $OutputDirectory -Candidate:$Candidate

[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    throw 'git not found. A release build requires a clean committed HEAD.'
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'dotnet not found. Install .NET 10 SDK first.'
}

$sourceIdentity = Get-ReleaseSourceIdentity $root -Candidate:$Candidate
& (Join-Path $root 'tools/verify-licenses.ps1')

[xml]$propsXml = Get-Content $propsPath -Raw -Encoding UTF8
$versionPrefix = $null
$versionSuffix = $null
foreach ($pg in @($propsXml.Project.PropertyGroup)) {
    if (-not $versionPrefix -and $pg.VersionPrefix) { $versionPrefix = ([string]$pg.VersionPrefix).Trim() }
    if (-not $versionSuffix -and $pg.VersionSuffix) { $versionSuffix = ([string]$pg.VersionSuffix).Trim() }
}
$version = $versionPrefix
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    throw 'Directory.Build.props 缺少有效的三段 VersionPrefix'
}
$displayVersion = if ($versionSuffix) { "$versionPrefix-$versionSuffix" } else { $versionPrefix }
Assert-ReleaseTagAvailable $root $displayVersion $sourceIdentity -Candidate:$Candidate

$offlineOut = Join-Path $dist "offline-folder-$version"
$folderOut = Join-Path $dist "folder-$version"
$publishTmp = Join-Path $dist "publish-tmp-$version"
$offlineBld = Join-Path $publishTmp 'offline-bld'
$folderBld = Join-Path $publishTmp 'folder-bld'
$zipName = "FpsTune-Portable-$version.zip"
$zip = Join-Path $dist $zipName
$manifest = Join-Path $dist "SHA256SUMS-v$version.txt"
$informationalVersion = "$displayVersion+$sourceIdentity"

New-Item -ItemType Directory -Path $dist -Force | Out-Null

function Assert-DistPath {
    param([string]$Path)
    $null = Assert-ReleaseOutputPath $Path $dist
}

foreach ($path in @($offlineOut, $folderOut, $publishTmp, $zip, $manifest)) {
    Assert-DistPath $path
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
New-Item -ItemType Directory -Path $publishTmp -Force | Out-Null

function Assert-SourceStillUnchanged {
    $currentIdentity = Get-ReleaseSourceIdentity $root -Candidate:$Candidate
    if ($currentIdentity -cne $sourceIdentity) {
        throw "Source changed during packaging ($sourceIdentity to $currentIdentity)."
    }
}

function Assert-ProductIdentity {
    param([Parameter(Mandatory = $true)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "缺少发布产物：$Path"
    }
    $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    $productVersion = [string]$info.ProductVersion
    if ($productVersion -cne $informationalVersion) {
        throw "Unexpected ProductVersion '$productVersion' at '$Path'. Expected '$informationalVersion'."
    }
    Write-Host "  ProductVersion: $productVersion  [$Path]"
}

function Invoke-SmokeCli {
    param(
        [Parameter(Mandatory = $true)][string]$WorkingDir,
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )
    $previous = Get-Location
    try {
        Set-Location $WorkingDir
        return (& (Join-Path $root 'tools/invoke-cli-check.ps1') -Executable $Executable -CliArguments $Arguments | Out-String).Trim()
    }
    finally {
        Set-Location $previous
    }
}

try {
    $restoreOptions = @()
    if ($Offline -or $Candidate) {
        $emptyFeed = Join-Path $publishTmp 'empty-feed'
        New-Item -ItemType Directory -Path $emptyFeed | Out-Null
        $restoreOptions += "/p:RestoreSources=$emptyFeed", '/p:NuGetAudit=false'
    }

    Write-Host "Publishing offline self-contained folder v$version from $sourceIdentity..."
    $offlineArgs = @(
        'publish', $proj,
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        '/p:RestoreLockedMode=true',
        '/p:PublishSingleFile=false',
        '/p:DebugType=none',
        "/p:InformationalVersion=$informationalVersion",
        '/p:IncludeSourceRevisionInInformationalVersion=false',
        "/p:SourceRevisionId=$sourceIdentity",
        "/p:OutDir=$offlineBld",
        '-o', $offlineOut
    )
    & dotnet @offlineArgs @restoreOptions | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'offline folder publish failed' }

    Write-Host "Publishing lite framework-dependent folder v$version..."
    $folderArgs = @(
        'publish', $proj,
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'false',
        '/p:RestoreLockedMode=true',
        '/p:PublishSingleFile=false',
        '/p:DebugType=none',
        "/p:InformationalVersion=$informationalVersion",
        '/p:IncludeSourceRevisionInInformationalVersion=false',
        "/p:SourceRevisionId=$sourceIdentity",
        "/p:OutDir=$folderBld",
        '-o', $folderOut
    )
    & dotnet @folderArgs @restoreOptions | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'lite folder publish failed' }

    Assert-SourceStillUnchanged

    $offlineExe = Join-Path $offlineOut 'FpsTune.exe'
    $folderExe = Join-Path $folderOut 'FpsTune.exe'
    Assert-ProductIdentity $offlineExe
    Assert-ProductIdentity $folderExe

    foreach ($outputDir in @($offlineOut, $folderOut)) {
        $packagedDocs = @(Get-ChildItem -LiteralPath $outputDir -Recurse -File | Where-Object {
            $_.Extension -match '^\.(md|rst|adoc|docx?|pdf|html?)$'
        })
        if ($packagedDocs.Count) {
            throw ('Release packages must not include development documents: ' +
                ($packagedDocs.FullName -join ', '))
        }
        Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $outputDir 'LICENSE')
        Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.txt') -Destination (Join-Path $outputDir 'THIRD-PARTY-NOTICES.txt')
        foreach ($pdb in @(Get-ChildItem -LiteralPath $outputDir -Recurse -File |
                Where-Object { $_.Extension -eq '.pdb' })) {
            Remove-Item -LiteralPath $pdb.FullName -Force
        }
        $payloadManifest = ((Get-ReleasePayloadManifest $outputDir) -join "`n") + "`n"
        [IO.File]::WriteAllText((Join-Path $outputDir 'fpstune-install-files.txt'), $payloadManifest, [Text.UTF8Encoding]::new($false))
    }

    Write-Host 'Creating portable zip (framework-dependent)...'
    Compress-Archive -Path (Join-Path $folderOut '*') -DestinationPath $zip -CompressionLevel Optimal
    if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw 'portable zip was not created' }

    $zipCheck = Join-Path $publishTmp 'zip-check'
    Expand-Archive -LiteralPath $zip -DestinationPath $zipCheck -Force
    Assert-ProductIdentity (Join-Path $zipCheck 'FpsTune.exe')
    Assert-ReleasePayloadManifest $zipCheck
    if ((Get-FileHash -LiteralPath (Join-Path $folderOut 'fpstune-install-files.txt')).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $zipCheck 'fpstune-install-files.txt')).Hash) {
        throw 'Portable archive differs from the reviewed lite payload.'
    }
    foreach ($legalFile in @('LICENSE', 'THIRD-PARTY-NOTICES.txt')) {
        if ((Get-FileHash (Join-Path $zipCheck $legalFile)).Hash -ne (Get-FileHash (Join-Path $root $legalFile)).Hash) {
            throw "Portable archive license differs: $legalFile"
        }
    }

    foreach ($payload in @($offlineOut, $zipCheck)) {
        $exe = Join-Path $payload 'FpsTune.exe'
        $versionResult = Invoke-SmokeCli $payload $exe @('-Version')
        if ($versionResult -cne "FpsTune $displayVersion") {
            throw "-Version check failed at '$payload': $versionResult"
        }
        $licenseResult = Invoke-SmokeCli $payload $exe @('-License')
        $licenseOutput = $licenseResult.Replace("`r`n", "`n")
        if (-not $licenseOutput.Contains([IO.File]::ReadAllText((Join-Path $root 'LICENSE')).Replace("`r`n", "`n").Trim()) -or
            -not $licenseOutput.Contains([IO.File]::ReadAllText((Join-Path $root 'THIRD-PARTY-NOTICES.txt')).Replace("`r`n", "`n").Trim())) {
            throw "Payload lacks the complete embedded license/notices ($payload)."
        }
        $installCheck = Invoke-SmokeCli $payload $exe @('-InstallCheck', '-Json')
        if (($installCheck | ConvertFrom-Json).managed -ne $false) {
            throw "Uninstalled payload check failed at '$payload': $installCheck"
        }
    }
    if (-not $Candidate) {
        $detectJson = Invoke-SmokeCli $offlineOut $offlineExe @('-Detect', '-Json') | ConvertFrom-Json
        if ($null -eq $detectJson.hardware -or $null -eq $detectJson.items) {
            throw '-Detect JSON needs hardware/items fields.'
        }
    }
    Write-Host 'Offline and portable CLI checks passed.'

    $hashLines = @(
        "$((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash)  $zipName"
    )
    [System.IO.File]::WriteAllLines($manifest, [string[]]$hashLines, [System.Text.UTF8Encoding]::new($false))

    Assert-SourceStillUnchanged
}
finally {
    if (Test-Path -LiteralPath $publishTmp) {
        Assert-DistPath $publishTmp
        Remove-Item -LiteralPath $publishTmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ''
Write-Host "Done: $dist"
$artifacts = @(
    @{ Label = 'offline folder'; Path = $offlineOut },
    @{ Label = 'lite folder'; Path = $folderOut },
    @{ Label = 'portable zip'; Path = $zip },
    @{ Label = 'manifest'; Path = $manifest }
)
foreach ($a in $artifacts) {
    if (Test-Path -LiteralPath $a.Path -PathType Leaf) {
        $mb = [math]::Round((Get-Item -LiteralPath $a.Path).Length / 1MB, 1)
        Write-Host ("  {0,-16} {1}  ({2} MB)" -f $a.Label, $a.Path, $mb)
    }
    elseif (Test-Path -LiteralPath $a.Path -PathType Container) {
        $sum = (Get-ChildItem -LiteralPath $a.Path -Recurse -File | Measure-Object -Property Length -Sum).Sum
        $mb = [math]::Round($sum / 1MB, 1)
        Write-Host ("  {0,-16} {1}  ({2} MB uncompressed)" -f $a.Label, $a.Path, $mb)
    }
}
