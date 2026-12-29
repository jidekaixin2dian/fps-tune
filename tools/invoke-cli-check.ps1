#Requires -Version 5.1
[CmdletBinding(DefaultParameterSetName='Raw')]
param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(ParameterSetName='Raw',Mandatory)][string[]]$CliArguments,
    [Parameter(ParameterSetName='Raw')][switch]$RequireSuccessJson,
    [Parameter(ParameterSetName='Verified',Mandatory)]
    [ValidateSet('Version','License','Detect','ListRestore','Installed','Uninstalled')][string]$Check,
    [ValidateRange(1,600)][int]$TimeoutSeconds = 120
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'cli-contract.ps1')
$root = Split-Path -Parent $PSScriptRoot

function ConvertTo-NativeArgument {
    param([AllowEmptyString()][string]$Value)
    # Windows command-line quoting: escape quotes and double trailing slashes.
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

if ($Check) {
    $CliArguments = switch ($Check) {
        'Version' { '-Version' }
        'License' { '-License' }
        'Detect' { '-Detect', '-Json' }
        'ListRestore' { '-ListRestore', '-Json' }
        default { '-InstallCheck', '-Json' }
    }
}
# GUI-subsystem executables do not reliably set LASTEXITCODE in Windows PowerShell.
$info = [Diagnostics.ProcessStartInfo]::new()
$file = Get-Item -LiteralPath $Executable
$info.FileName = $file.FullName
if ($Check) { $info.WorkingDirectory = $file.DirectoryName }
$info.Arguments = ($CliArguments | ForEach-Object { ConvertTo-NativeArgument $_ }) -join ' '
$info.StandardOutputEncoding = [Text.Encoding]::UTF8
$info.StandardErrorEncoding = [Text.Encoding]::UTF8
$label = if ($Check) { $Check } else { 'CLI' }
$response = Invoke-BoundedProbe -StartInfo $info -Label $label -TimeoutSeconds $TimeoutSeconds
$output = $response.OutputText
$errors = $response.ErrorText
if ($response.ExitCode -ne 0) { throw "$label failed (exit $($response.ExitCode))." }
if ($RequireSuccessJson) {
    $result = ConvertFrom-CliObject $output 'CLI success'
    if ($result.ok -isnot [bool] -or !$result.ok) { throw 'CLI did not report success.' }
}
if ($Check) {
    Assert-CliOutput -Check $Check -Text $output -Root $root
    Write-Host "Verified $Check."
}
else {
    if ($errors) { Write-Verbose $errors }
    Write-Output $output
}
