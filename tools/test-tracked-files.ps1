$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'release-build-context.ps1')

Assert-TrackedFiles -Paths @()
Assert-TrackedFiles -Paths @(
    'README.md', 'README.en.md', 'SKILL.md', 'CHANGELOG.md', 'SECURITY.md',
    'src/work/app.cs', 'workbench/app.cs', '.cursor-tools/task.yml', 'x.mdcx', 'README.md.cs',
    'distribution/a.cs', 'src/dist/main.cs', 'src/review-output/foo.cs', 'readme.MD'
)
$blocked = @(
    'docs/draft', 'dev-docs/src', 'development/file', '.agents/a', '.codex/b',
    '.cursor/rules/plain', '.cursorrules', 'sub/file.mdc', 'WORK\file.cs', '.CURSOR\foo',
    'src/README.md', 'src\SKILL.md', 'doc with spaces.PDF', 'private.rst', 'private.adoc',
    'office.doc', 'office.docx', 'hidden.htm', 'hidden.html', 'work/archive.zip',
    'dist/bundle.exe', 'review-output/log.txt', 'Nested\A.MDC', 'DOCS\2026\a.cs',
    '"docs/file\tname.md"'
)
foreach ($item in $blocked) {
    $reported = $null
    try { Assert-TrackedFiles -Paths @('README.md', $item) }
    catch { $reported = $_.Exception.Message }
    if (!$reported -or !$reported.Contains($item) -or $reported.Contains('README.md, ') -or $reported.EndsWith(', README.md')) {
        throw "Unexpected report for $item ($reported)"
    }
}
$report = $null
try { Assert-TrackedFiles -Paths $blocked } catch { $report = $_.Exception.Message }
foreach ($item in $blocked) {
    if (!$report -or !$report.Contains($item)) { throw "Missing violation: $item" }
}
Write-Host "Verified $($blocked.Count) blocked paths and public exceptions."
