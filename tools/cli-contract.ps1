#Requires -Version 5.1
# Use one deadline for the child and both redirected streams. A descendant may have
# inherited a pipe. The caller validates the tool-specific exit code and response.
function Invoke-BoundedProbe {
    param(
        [Parameter(Mandatory)][Diagnostics.ProcessStartInfo]$StartInfo,
        [Parameter(Mandatory)][string]$Label,
        [Parameter(Mandatory)][ValidateRange(1,600)][int]$TimeoutSeconds
    )
    $StartInfo.UseShellExecute = $false
    $StartInfo.CreateNoWindow = $true
    $StartInfo.RedirectStandardOutput = $true
    $StartInfo.RedirectStandardError = $true
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $StartInfo
    try {
        $timeout = $TimeoutSeconds * 1000
        $clock = [Diagnostics.Stopwatch]::StartNew()
        if (!$process.Start()) { throw "$label did not start." }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $remaining = [Math]::Max(0, [int]($timeout - $clock.ElapsedMilliseconds))
        if (!$process.WaitForExit($remaining)) {
            if (!$process.HasExited) {
                try {
                    if ($PSVersionTable.PSEdition -eq 'Core' -and $PSVersionTable.PSVersion.Major -ge 7) { $process.Kill($true) }
                    else { $process.Kill() }
                }
                catch { if (!$process.HasExited) { throw } }
                if (!$process.WaitForExit(5000)) { throw "$label timed out and could not be stopped." }
            }
            throw "$label timed out after $TimeoutSeconds seconds."
        }
        $remaining = [Math]::Max(0, [int]($timeout - $clock.ElapsedMilliseconds))
        if (![Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), $remaining)) {
            throw "$label timed out draining redirected output."
        }
        $output = $stdout.GetAwaiter().GetResult()
        $errors = $stderr.GetAwaiter().GetResult()
        return [pscustomobject]@{ ExitCode = $process.ExitCode; OutputText = $output; ErrorText = $errors }
    }
    finally { $process.Dispose() }
}

# The machine protocol uses the numeric prefix. The human version also carries the prerelease suffix.
function Get-ProductVersion {
    param([string]$Root)
    [xml]$props = [IO.File]::ReadAllText((Join-Path $Root 'Directory.Build.props'))
    $prefix = $suffix = ''
    foreach ($group in @($props.Project.PropertyGroup)) {
        if (!$prefix -and $group.VersionPrefix) { $prefix = ([string]$group.VersionPrefix).Trim() }
        if (!$suffix -and $group.VersionSuffix) { $suffix = ([string]$group.VersionSuffix).Trim() }
    }
    if ($prefix -notmatch '^\d+\.\d+\.\d+$' -or ($suffix -and $suffix -notmatch '^[0-9a-z-]+(\.[0-9a-z-]+)*$')) {
        throw 'Invalid VersionPrefix or VersionSuffix in Directory.Build.props.'
    }
    $display = if ($suffix) { "$prefix-$suffix" } else { $prefix }
    return [pscustomobject]@{ Prefix = $prefix; Display = $display }
}

function ConvertFrom-CliObject {
    param([string]$Text, [string]$Check)
    # ConvertFrom-Json can unwrap a single-item array or coerce a string to a Boolean in comparisons.
    $message = "$Check requires one JSON object."
    if (!$Text.TrimStart().StartsWith('{')) { throw $message }
    try { $value = ConvertFrom-Json -InputObject $Text -ErrorAction Stop }
    catch { throw $message }
    if ($value -isnot [pscustomobject]) { throw $message }
    return $value
}

function Assert-CliOutput {
    param(
        [ValidateSet('Version','License','Detect','ListRestore','Installed','Uninstalled')][string]$Check,
        [string]$Text,
        [string]$Root
    )
    $text = $Text.Trim()
    if ($Check -eq 'License') {
        $normalized = $text.Replace("`r`n", "`n")
        foreach ($name in @('LICENSE','THIRD-PARTY-NOTICES.txt')) {
            $expected = [IO.File]::ReadAllText((Join-Path $Root $name)).Replace("`r`n", "`n").Trim()
            if (!$expected -or !$normalized.Contains($expected)) { throw "License output lacks the complete $name." }
        }
        return
    }
    if ($Check -in @('Version','Detect','ListRestore')) { $version = Get-ProductVersion $Root }
    if ($Check -eq 'Version') {
        if ($text -cne "FpsTune $($version.Display)") { throw "Version mismatch, expected FpsTune $($version.Display)." }
        return
    }
    $response = ConvertFrom-CliObject $text $Check
    if ($Check -in @('Installed','Uninstalled')) {
        if ($response.managed -isnot [bool] -or $response.managed -ne ($Check -eq 'Installed') -or
            ($Check -eq 'Installed' -and ($response.complete -isnot [bool] -or !$response.complete))) {
            throw "$Check integrity check failed."
        }
        return
    }
    if ($response.tool -isnot [string] -or $response.tool -cne 'fps-tune' -or
        $response.version -isnot [string] -or $response.version -cne $version.Prefix -or $response.mode -isnot [string]) {
        throw "$Check returned an unexpected tool, version or mode."
    }
    if ($Check -eq 'Detect') {
        if ($response.mode -cne 'detect' -or $response.hardware -isnot [pscustomobject] -or
            $response.items -isnot [array] -or !$response.items.Count) { throw 'Detect requires hardware and items.' }
        foreach ($item in $response.items) {
            if ($item.id -isnot [string] -or !$item.id.Trim()) { throw 'Detect item has no identifier.' }
        }
    }
    elseif ($response.mode -cne 'list-restore' -or $response.backups -isnot [array] -or
        ($response.count -isnot [int] -and $response.count -isnot [long]) -or $response.count -ne $response.backups.Count) {
        throw 'ListRestore requires a backup array and a matching integer count.'
    }
}
