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
# One deadline includes exit AND both pipe drains (a descendant could inherit a handle).
$process = New-Object System.Diagnostics.Process
$file = Get-Item -LiteralPath $Executable
$process.StartInfo.FileName = $file.FullName
if ($Check) { $process.StartInfo.WorkingDirectory = $file.DirectoryName }
$process.StartInfo.Arguments = ($CliArguments | ForEach-Object { ConvertTo-NativeArgument $_ }) -join ' '
$process.StartInfo.UseShellExecute = $false
$process.StartInfo.CreateNoWindow = $true
$process.StartInfo.RedirectStandardOutput = $true
$process.StartInfo.RedirectStandardError = $true
$process.StartInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
$process.StartInfo.StandardErrorEncoding = [Text.Encoding]::UTF8
$label = if ($Check) { $Check } else { 'CLI' }
try {
    $timeout = $TimeoutSeconds * 1000
    $clock = [Diagnostics.Stopwatch]::StartNew()
    if (!$process.Start()) { throw "$label did not start." }
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (!$process.WaitForExit($timeout)) {
        if (!$process.HasExited) {
            if ($PSVersionTable.PSEdition -eq 'Core') { $process.Kill($true) } else { $process.Kill() }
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
    if ($process.ExitCode -ne 0) { throw "$label failed (exit $($process.ExitCode))." }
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
}
finally { $process.Dispose() }
