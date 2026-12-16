# Build offline full + lite online installers with Inno Setup
[CmdletBinding()]
param(
    [string]$IsccPath = $env:ISCC_PATH,
    [switch]$CheckOnly,
    [switch]$Candidate,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $root 'tools/release-build-context.ps1')

$propsPath = Join-Path $root 'Directory.Build.props'
[xml]$propsXml = Get-Content $propsPath -Raw -Encoding UTF8
$version = $null
foreach ($pg in @($propsXml.Project.PropertyGroup)) { if ($pg.VersionPrefix) { $version = [string]$pg.VersionPrefix; break } }
if (-not $version) { Write-Error 'Directory.Build.props 缺少 <VersionPrefix>'; exit 1 }
$version = $version.Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { Write-Error 'Directory.Build.props 的 <VersionPrefix> 必须是三段版本号'; exit 1 }

$isccCandidates = @()
if ($IsccPath) {
    $isccCandidates += $IsccPath
}
else {
    $command = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { $isccCandidates += $command.Source }
    foreach ($base in @(${env:ProgramFiles(x86)}, $env:ProgramFiles, $(if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Programs' }))) {
        if ($base) { $isccCandidates += Join-Path $base 'Inno Setup 6\ISCC.exe' }
    }
}
$probeErrors = @()
$iscc = $isccCandidates | Where-Object {
    Test-Path -LiteralPath $_ -PathType Leaf -ErrorAction SilentlyContinue -ErrorVariable +probeErrors
} | Select-Object -First 1
if (-not $iscc) {
    throw ("Cannot locate ISCC.exe in this execution environment (user: $([Environment]::UserName)). " +
        "Pass -IsccPath or set ISCC_PATH. Checked: " + ($isccCandidates -join '; ') +
        $(if ($probeErrors.Count) { ". Access errors: " + (($probeErrors | ForEach-Object Exception | ForEach-Object Message) -join '; ') }))
}
$iscc = (Get-Item -LiteralPath $iscc).FullName
Write-Host "Using Inno Setup: $iscc"
try {
    $probe = New-Object System.Diagnostics.Process
    $probe.StartInfo.FileName = $iscc
    $probe.StartInfo.Arguments = '/?'
    $probe.StartInfo.UseShellExecute = $false
    $probe.StartInfo.CreateNoWindow = $true
    $probe.StartInfo.RedirectStandardOutput = $true
    $probe.StartInfo.RedirectStandardError = $true
    [void]$probe.Start()
    $stdout = $probe.StandardOutput.ReadToEndAsync()
    $stderr = $probe.StandardError.ReadToEndAsync()
    $probe.WaitForExit()
    $compilerHelp = $stdout.Result + $stderr.Result
    $compilerExit = $probe.ExitCode
}
catch {
    throw "ISCC.exe exists at '$iscc', but could not be started. Details: $($_.Exception.Message)"
}
finally {
    if ($probe) { $probe.Dispose() }
}
if ($compilerExit -notin @(0, 1) -or ($compilerHelp -join "`n") -notmatch 'Inno Setup.*Command-Line Compiler') {
    throw "ISCC.exe probe failed (exit=$compilerExit): $compilerHelp"
}
if ($CheckOnly) {
    Write-Host 'Inno Setup compiler execution verified.'
    return
}

$dist = Resolve-ReleaseOutputDirectory $root $OutputDirectory -Candidate:$Candidate
$offlineDir = Assert-ReleaseOutputPath (Join-Path $dist "offline-folder-$version") $dist
$liteDir = Assert-ReleaseOutputPath (Join-Path $dist "folder-$version") $dist
$offlineExe = Join-Path $offlineDir 'FpsTune.exe'
$liteExe = Join-Path $liteDir 'FpsTune.exe'
$portableZip = Assert-ReleaseOutputPath (Join-Path $dist "FpsTune-Portable-$version.zip") $dist
$installerDir = Assert-ReleaseOutputPath (Join-Path $dist 'installer') $dist
$manifest = Assert-ReleaseOutputPath (Join-Path $dist "SHA256SUMS-v$version.txt") $dist
$artifactNames = @("FpsTune-Setup-$version.exe", "FpsTune-Setup-Lite-$version.exe")

foreach ($required in @($offlineExe, $liteExe, $portableZip)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        Write-Error "Required publish payload not found: $required. Run .\publish-release.ps1 first."
        exit 1
    }
}

Write-Host "App version: $version"
& (Join-Path $root 'tools/verify-licenses.ps1')
$sourceIdentity = Get-ReleaseSourceIdentity $root -Candidate:$Candidate
$suffix = [string]$propsXml.Project.PropertyGroup.VersionSuffix
$displayVersion = if ($suffix) { "$version-$suffix" } else { $version }
Assert-ReleaseTagAvailable $root $displayVersion $sourceIdentity -Candidate:$Candidate
foreach ($exe in @($offlineExe, $liteExe)) {
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion -cne "$displayVersion+$sourceIdentity") {
        throw "Executable is not from the current packaging source ($exe)."
    }
}
foreach ($dir in @($offlineDir, $liteDir)) {
    Assert-ReleasePayloadManifest $dir
    foreach ($legalFile in @('LICENSE','THIRD-PARTY-NOTICES.txt')) {
        $packaged = Join-Path $dir $legalFile
        if (-not (Test-Path -LiteralPath $packaged) -or
            (Get-FileHash -LiteralPath $packaged).Hash -ne (Get-FileHash (Join-Path $root $legalFile)).Hash) {
            throw "Installer payload lacks the reviewed license ($dir): $legalFile"
        }
    }
}

$runtimeConfig = Get-Content -LiteralPath (Join-Path $liteDir 'FpsTune.runtimeconfig.json') -Raw | ConvertFrom-Json
$frameworks = @($runtimeConfig.runtimeOptions.frameworks | Where-Object name -in @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App'))
$runtimeVersions = @($frameworks.version | Sort-Object -Unique)
if ($frameworks.Count -ne 2 -or $runtimeVersions.Count -ne 1 -or $runtimeVersions[0] -notmatch '^10\.0\.\d+$') {
    throw 'Lite payload does not declare the expected .NET 10 and Windows Desktop runtime versions.'
}
$runtimeVersion = [version]$runtimeVersions[0]

$oldHashes = Get-Content -LiteralPath $manifest
$expectedZip = (Get-FileHash -LiteralPath $portableZip).Hash + '  ' + "FpsTune-Portable-$version.zip"
if ($expectedZip -notin $oldHashes) { throw 'Portable zip changed since publication gate.' }

$stage = Assert-ReleaseOutputPath (Join-Path $dist ('installer-build-' + [guid]::NewGuid().ToString('N'))) $dist
$art = Join-Path $stage 'art'
try {
    & (Join-Path $root 'tools\generate-installer-art.ps1') -OutputDirectory $art -Candidate:$Candidate

    foreach ($flavor in @(@{ Name = 'offline'; Payload = $offlineDir }, @{ Name = 'lite'; Payload = $liteDir })) {
        Write-Host "Building $($flavor.Name) installer..."
        $compilerArgs = @("/DMyAppVersion=$version", "/DMyAppFlavor=$($flavor.Name)", "/DMyAppPayloadDir=$($flavor.Payload)",
            "/DMyAppOutputDir=$stage", "/DMyAppArtDir=$art", "/DDotNetDesktopMinPatch=$($runtimeVersion.Build)", (Join-Path $root 'installer\setup.iss'))
        & $iscc @compilerArgs
        if ($LASTEXITCODE -ne 0) { throw "Inno compilation failed ($($flavor.Name))." }
    }
    if ((Get-ReleaseSourceIdentity $root -Candidate:$Candidate) -cne $sourceIdentity) {
        throw 'Source changed while compiling the installers.'
    }
    Assert-ReleasePayloadManifest $offlineDir
    Assert-ReleasePayloadManifest $liteDir
    $currentZip = (Get-FileHash -LiteralPath $portableZip).Hash + '  ' + "FpsTune-Portable-$version.zip"
    if ($currentZip -cne $expectedZip) { throw 'Portable zip changed while compiling the installers.' }

    $hashLines = @($expectedZip)
    foreach ($name in $artifactNames) {
        $compiled = Join-Path $stage $name
        if (-not (Test-Path -LiteralPath $compiled -PathType Leaf)) { throw "Installer did not produce $name." }
        $hashLines += "$((Get-FileHash -LiteralPath $compiled -Algorithm SHA256).Hash)  $name"
    }
    New-Item -ItemType Directory -Path $installerDir -Force | Out-Null
    foreach ($name in $artifactNames) {
        $destination = Assert-ReleaseOutputPath (Join-Path $installerDir $name) $dist
        Move-Item -LiteralPath (Join-Path $stage $name) -Destination $destination -Force
    }
    [IO.File]::WriteAllText($manifest, ($hashLines -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
}
finally {
    if (Test-Path -LiteralPath $stage) {
        $null = Assert-ReleaseOutputPath $stage $dist
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
Write-Host "SHA256 manifest written: $manifest"
Write-Host 'Offline full + lite installers built successfully.'
