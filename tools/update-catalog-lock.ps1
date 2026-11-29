# 更新 catalog/catalog.lock.json
#
# 什么时候跑：catalog/catalog.json 里"加了项、删了项、改了 admin/reboot/default/common/group/kind"
# 之一。只改文案（name/description/sideEffect 及英文侧）不需要跑，指纹不含文案。
#
# 跑完请把 catalog/catalog.lock.json 一起提交——它是入库的契约文件。

[CmdletBinding()]
param(
    [switch]$NoFilter
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    $env:FPS_TUNE_WRITE_CATALOG_LOCK = '1'
    try {
        & pwsh -NoProfile -ExecutionPolicy Bypass -File tools/test.ps1 `
            -Filter 'FullyQualifiedName~CatalogLockTests'
        if ($LASTEXITCODE -ne 0) { throw "写锁文件失败（测试进程退出码 $LASTEXITCODE）" }
    }
    finally {
        Remove-Item Env:FPS_TUNE_WRITE_CATALOG_LOCK -ErrorAction SilentlyContinue
    }

    $lock = Join-Path $repo 'catalog/catalog.lock.json'
    if (-not (Test-Path $lock)) { throw "没有生成 $lock" }

    $json = Get-Content -LiteralPath $lock -Raw -Encoding UTF8 | ConvertFrom-Json
    Write-Host ""
    Write-Host "已写入 catalog/catalog.lock.json" -ForegroundColor Green
    Write-Host ("  catalogVersion = {0}" -f $json.catalogVersion)
    Write-Host ("  itemCount      = {0}" -f $json.itemCount)
    Write-Host ("  fingerprint    = {0}" -f $json.fingerprint)
    Write-Host ("  rebootItems    = {0}" -f (($json.rebootItems) -join ', '))
    Write-Host ""
    Write-Host "记得一起提交：git add catalog/catalog.lock.json" -ForegroundColor Yellow
}
finally {
    Pop-Location
}
