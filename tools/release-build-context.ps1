# Shared source and path checks for the two release build steps.

function Assert-ReleaseOutputPath {
    param([string]$Path, [string]$Boundary, [switch]$AllowBoundary)
    $boundaryFull = [IO.Path]::GetFullPath($Boundary).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $pathFull = [IO.Path]::GetFullPath($Path).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $prefix = $boundaryFull + [IO.Path]::DirectorySeparatorChar
    if (-not $pathFull.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -and
        -not ($AllowBoundary -and $pathFull.Equals($boundaryFull, [StringComparison]::OrdinalIgnoreCase))) {
        throw "Output path escapes $boundaryFull ($pathFull)."
    }

    $cursor = $pathFull
    while ($cursor -and $cursor.Length -ge $boundaryFull.Length) {
        if (Test-Path -LiteralPath $cursor) {
            if ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Output path is a reparse point ($cursor)."
            }
        }
        $cursor = [IO.Path]::GetDirectoryName($cursor)
    }
    return $pathFull
}

function Resolve-ReleaseOutputDirectory {
    param([string]$Root, [string]$OutputDirectory, [switch]$Candidate)
    if ($Candidate) {
        if (-not $OutputDirectory) { throw 'Candidate builds require an explicit -OutputDirectory under work/.' }
        return Assert-ReleaseOutputPath ([IO.Path]::GetFullPath($OutputDirectory)) (Join-Path $Root 'work')
    }
    if ($OutputDirectory) { throw 'A custom -OutputDirectory requires -Candidate.' }
    $dist = Join-Path $Root 'dist'
    return Assert-ReleaseOutputPath $dist $dist -AllowBoundary
}

function Assert-TrackedFiles {
    param([Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Paths)
    $public = @('README.md', 'README.en.md', 'SKILL.md', 'CHANGELOG.md', 'SECURITY.md')
    $blocked = foreach ($path in $Paths) {
        $name = $path.Replace('\', '/')
        if ($name -match '^(docs|dev-docs|development|work|dist|review-output|\.agents|\.codex|\.cursor)/' -or
            $name -eq '.cursorrules' -or
            ($name -match '\.(md|mdc|rst|adoc|docx?|pdf|html?)$' -and $name -notin $public)) {
            $path
        }
    }
    if ($blocked) { throw ('Development documents must remain local: ' + ($blocked -join ', ')) }
}

function Get-ReleaseSourceIdentity {
    param([string]$Root, [switch]$Candidate)
    if (-not $Candidate) {
        $head = (& git -C $Root rev-parse HEAD | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[0-9a-f]{40}$') { throw 'Cannot identify committed build source.' }

        $status = @(& git -C $Root status --porcelain --untracked-files=all 2>$null)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot read Git worktree state.' }
        $unexpected = @($status | Where-Object {
            $_ -and ($_ -notmatch '^\?\?' -or $_ -match '^\?\?\s+(FpsTune\.Wpf/|catalog/|licenses/|installer/|Directory\.Build\.|LICENSE|THIRD-PARTY|global\.json|NuGet\.Config|publish-release\.ps1|build-installer\.ps1|tools/(verify-licenses|generate-installer-art|invoke-cli-check|cli-contract|release-build-context)\.ps1)')
        })
        if ($unexpected.Count) {
            throw ("Release builds require clean tracked source and packaging inputs." +
                [Environment]::NewLine + ($unexpected -join [Environment]::NewLine))
        }

        $tracked = @(& git -C $Root -c core.quotePath=false ls-files)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot check tracked publication contents.' }
        Assert-TrackedFiles -Paths $tracked

        return $head
    }

    $inputs = @('FpsTune.Wpf', 'catalog', 'licenses', 'installer', 'Directory.Build.*', 'LICENSE',
        'THIRD-PARTY-NOTICES.txt', 'global.json', 'NuGet.Config', 'publish-release.ps1',
        'build-installer.ps1', 'tools/verify-licenses.ps1', 'tools/generate-installer-art.ps1', 'tools/invoke-cli-check.ps1',
        'tools/cli-contract.ps1', 'tools/release-build-context.ps1')
    [string[]]$files = @(& git -C $Root -c core.quotePath=false ls-files --cached --others --exclude-standard -- @inputs |
        Select-Object -Unique)
    if ($LASTEXITCODE -ne 0 -or -not $files.Count) { throw 'Cannot identify candidate build inputs.' }
    [Array]::Sort($files, [StringComparer]::Ordinal)
    $manifest = foreach ($relative in $files) {
        $path = Join-Path $Root $relative
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            "$( (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash )  $relative"
        }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($manifest -join "`n"))
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return 'local.' + ([BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant()) }
    finally { $sha.Dispose() }
}

function Get-ReleasePayloadManifest {
    param([string]$Directory)
    $directoryFull = [IO.Path]::GetFullPath($Directory).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $files = Get-ChildItem -LiteralPath $directoryFull -File -Recurse -Force
    $entries = foreach ($file in $files) {
        $relative = $file.FullName.Substring($directoryFull.Length + 1).Replace('\', '/')
        if ($relative -eq 'fpstune-install-files.txt') { continue }
        if ($relative -notmatch '^[a-zA-Z0-9_][a-zA-Z0-9_.-]*(/[a-zA-Z0-9_][a-zA-Z0-9_.-]*)*$' -or
            $relative -match '\.(?:/|$)' -or $file.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unsupported release payload path ($relative)."
        }
        "$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)  $relative"
    }
    [string[]]$sorted = @($entries)
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    return $sorted
}

function Assert-ReleaseTagAvailable {
    param([string]$Root, [string]$DisplayVersion, [string]$SourceIdentity, [switch]$Candidate)
    if ($Candidate) { return }
    $tag = "v$DisplayVersion"
    $tagged = (& git -C $Root rev-parse --quiet --verify "refs/tags/$tag^{commit}" | Out-String).Trim()
    if ($LASTEXITCODE -eq 0 -and $tagged -cne $SourceIdentity) {
        throw "Release tag $tag already points to $tagged. Current source is $SourceIdentity."
    }
}

function Assert-ReleasePayloadManifest {
    param([string]$Directory)
    $path = Join-Path $Directory 'fpstune-install-files.txt'
    $expected = [IO.File]::ReadAllText($path)
    $actual = ((Get-ReleasePayloadManifest $Directory) -join "`n") + "`n"
    if ($expected -cne $actual) { throw "Payload contents differ from the manifest ($Directory)." }
}
