#Requires -Version 5.1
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
