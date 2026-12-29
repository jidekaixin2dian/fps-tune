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
        if ($name.StartsWith('"') -or
            $name -match '^(docs|dev-docs|development|work|dist|review-output|\.agents|\.codex|\.cursor)/' -or
            $name -eq '.cursorrules' -or
            ($name -match '\.(md|mdc|rst|adoc|docx?|pdf|html?)$' -and $name -notin $public)) {
            $path
        }
    }
    if ($blocked) { throw ('Development documents must remain local: ' + ($blocked -join ', ')) }
}

function Get-ReleaseSourceIdentity {
    param([string]$Root, [switch]$Candidate, [switch]$VerifyCandidate)
    if ($VerifyCandidate -and !$Candidate) { throw '-VerifyCandidate requires -Candidate.' }
    $inputs = @('FpsTune.Wpf', 'catalog', 'licenses', 'installer', 'Directory.Build.*', 'Directory.Packages.props',
        'LICENSE*', 'THIRD-PARTY*', 'global.json', 'NuGet.Config', 'publish-release.ps1',
        'build-installer.ps1', 'tools/verify-licenses.ps1', 'tools/generate-installer-art.ps1', 'tools/invoke-cli-check.ps1',
        'tools/cli-contract.ps1', 'tools/release-build-context.ps1')
    # Ask Git to match the paths. Parsing "?? <path>" misses quoted names such as Chinese
    # source files. Match case-insensitively even when validating a Windows checkout elsewhere.
    $paths = @($inputs | ForEach-Object { ":(icase)$_" })
    # CI candidates retain the clean checkout and publication gates as well as their content hash.
    if (-not $Candidate -or $VerifyCandidate) {
        $head = (& git -C $Root rev-parse HEAD | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[0-9a-f]{40}$') { throw 'Cannot identify committed build source.' }

        $status = @(& git -C $Root status --porcelain --untracked-files=no 2>$null)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot read Git worktree state.' }
        $untracked = @(& git -C $Root -c core.quotePath=false ls-files --others --exclude-standard -- @paths)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot check untracked build inputs.' }
        $unexpected = $status + $untracked
        if ($unexpected.Count) {
            throw ("Release builds require clean tracked source and packaging inputs." +
                [Environment]::NewLine + ($unexpected -join [Environment]::NewLine))
        }

        $tracked = @(& git -C $Root -c core.quotePath=false ls-files)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot check tracked publication contents.' }
        Assert-TrackedFiles -Paths $tracked

        if (!$Candidate) { return $head }
    }

    [string[]]$files = @(& git -C $Root -c core.quotePath=false ls-files --cached --others --exclude-standard -- @paths |
        Select-Object -Unique)
    if ($LASTEXITCODE -ne 0 -or -not $files.Count) { throw 'Cannot identify candidate build inputs.' }
    [Array]::Sort($files, [StringComparer]::Ordinal)
    $manifest = foreach ($relative in $files) {
        if ($relative.StartsWith('"')) { throw 'Unsupported quoted candidate path.' }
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
    # Inspect directories as well as files, before traversal. Recursive enumeration may
    # silently skip a junction or follow it outside the audited payload.
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($directoryFull))
    $entries = while ($pending.Count) {
        $dir = $pending.Pop()
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Release payload directory is a reparse point ($dir)."
        }
        foreach ($file in $dir.GetFileSystemInfos()) {
            $relative = $file.FullName.Substring($directoryFull.Length + 1).Replace('\', '/')
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Release payload contains a reparse point ($relative)."
            }
            if ($relative -notmatch '^[a-zA-Z0-9_][a-zA-Z0-9_.-]*(/[a-zA-Z0-9_][a-zA-Z0-9_.-]*)*$' -or
                $relative -match '\.(?:/|$)') {
                throw "Unsupported release payload path ($relative)."
            }
            if ($file -is [IO.DirectoryInfo]) { $pending.Push($file); continue }
            if ($relative -ceq 'fpstune-install-files.txt') { continue }
            "$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)  $relative"
        }
    }
    [string[]]$sorted = @($entries)
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    return $sorted
}

function Get-ReleaseTagCommit {
    param([string]$Root, [string]$DisplayVersion)
    $ref = "refs/tags/v$DisplayVersion"
    # Failure to enumerate refs is different from a version that has never been tagged.
    $refs = @(& git -C $Root for-each-ref '--format=%(refname)' $ref)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate release tags.' }
    if ($ref -cnotin $refs) {
        $shallow = (& git -C $Root rev-parse --is-shallow-repository | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $shallow -cne 'false') {
            throw "Cannot verify absence of $ref in a shallow or incomplete repository. Fetch full history and tags."
        }
        return $null
    }
    $tagged = (& git -C $Root rev-parse --verify "$ref^{commit}" | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $tagged -notmatch '^[0-9a-f]{40}$') { throw "Invalid release tag $ref." }
    return $tagged
}

function Assert-ReleaseTagAvailable {
    param([string]$Root, [string]$DisplayVersion, [string]$SourceIdentity, [switch]$Candidate)
    if ($Candidate) { return }
    $tagged = Get-ReleaseTagCommit $Root $DisplayVersion
    if ($tagged -and $tagged -cne $SourceIdentity) {
        throw "Release tag v$DisplayVersion already points to $tagged. Current source is $SourceIdentity."
    }
}

function Get-CiPackageMode {
    param([ValidateSet('push','pull_request','workflow_dispatch')][string]$EventName,
        [ValidatePattern('^[0-9a-f]{40}$')][string]$SourceIdentity, [string]$TagCommit)
    # A PR or a follow-up push after a release must not masquerade as that version.
    # A requested formal build always goes through Assert-ReleaseTagAvailable.
    if ($EventName -eq 'pull_request' -or
        ($EventName -eq 'push' -and $TagCommit -and $TagCommit -cne $SourceIdentity)) {
        return 'candidate'
    }
    return 'release'
}

function Get-CiPackageArguments {
    param([string]$Root, [Parameter(Mandatory)][ValidateSet('candidate','release')][string]$Mode)
    if ($Mode -eq 'release') { return @{} }
    $directory = Resolve-ReleaseOutputDirectory $Root (Join-Path $Root 'work/ci-candidate') -Candidate
    return @{ Candidate = $true; VerifyCandidate = $true; OutputDirectory = $directory }
}

function Assert-ReleasePayloadManifest {
    param([string]$Directory)
    $path = Join-Path $Directory 'fpstune-install-files.txt'
    $actual = ((Get-ReleasePayloadManifest $Directory) -join "`n") + "`n"
    $expected = [IO.File]::ReadAllText($path)
    if ($expected -cne $actual) { throw "Payload contents differ from the manifest ($Directory)." }
}
