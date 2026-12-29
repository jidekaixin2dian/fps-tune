#Requires -Version 7.2
# Offline failure cases. No installer, user profile or network is used.
$ErrorActionPreference = 'Stop'
$temp = Join-Path ([IO.Path]::GetTempPath()) ('fpstune-release-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($temp)
try {
    $destination = Join-Path $temp 'ChineseSimplified.isl'
    & {
        function Start-Sleep { param([int]$Seconds) }
        function Invoke-WebRequest {
            param($Uri, $OutFile, $TimeoutSec)
            $probe.Requests++
            if ($probe.Requests -le $failures) {
                $response = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]$status)
                throw [Microsoft.PowerShell.Commands.HttpResponseException]::new('fixture', $response)
            }
            [IO.File]::WriteAllText($OutFile, 'tampered translation')
        }
        foreach ($fixture in @(@(503, 1, 2), @(429, 3, 3), @(404, 3, 1), @(200, 0, 1))) {
            $status, $failures, $expected = $fixture
            $probe = [pscustomobject]@{ Requests = 0 }
            $reason = ''
            $retries = @()
            try {
                & (Join-Path $PSScriptRoot 'ci-inno-language.ps1') -Destination $destination -WarningAction SilentlyContinue -WarningVariable retries
            }
            catch { $reason = $_.Exception.Message }
            if (!$reason -or $probe.Requests -ne $expected -or $retries.Count -ne ($expected - 1) -or (Test-Path -LiteralPath $destination)) {
                throw "Unexpected Inno request result for $status ($($probe.Requests) calls, $reason)."
            }
            if ($failures -lt $expected -and $reason -notmatch 'checksum') { throw "Missing integrity failure: $reason" }
        }
    }
    Write-Host 'Verified bounded transient retries, terminal HTTP errors and translation integrity.'
}
finally { [IO.Directory]::Delete($temp, $true) }
