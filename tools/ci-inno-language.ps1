#Requires -Version 7.2
# Inno Setup 6.7.1 on the Windows runner omits this upstream translation.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Destination -PathType Leaf) { return }
$uri = 'https://raw.githubusercontent.com/jrsoftware/issrc/cfdf48923178df4b4f040e038b423aa555a61ffc/Files/Languages/Unofficial/ChineseSimplified.isl'
$expectedSha256 = '7d544b9bb1d142cfa11f2e5d3cc8abe2e55f8e066c5124e3772675aa236e1278'
$download = [IO.Path]::GetTempFileName()
try {
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            Invoke-WebRequest -Uri $uri -OutFile $download -TimeoutSec 30
            break
        }
        catch {
            $code = [int]$_.Exception.Response.StatusCode
            if ($attempt -eq 3 -or ($code -notin @(408, 429, 500, 502, 503, 504) -and
                $_.Exception -isnot [Threading.Tasks.TaskCanceledException])) { throw }
            Write-Warning "Transient Inno translation failure (HTTP $code, attempt $attempt of 3)."
            Start-Sleep -Seconds (2 * $attempt)
        }
    }
    # Integrity failures must never trigger another request or replace an existing compiler file.
    if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $expectedSha256) {
        throw 'Unexpected Inno Setup Simplified Chinese translation checksum.'
    }
    [IO.File]::Copy($download, $Destination, $false)
}
finally { [IO.File]::Delete($download) }
