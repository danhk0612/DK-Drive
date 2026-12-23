#requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Windows x64 PowerShell 7 환경이 필요합니다.'
}

$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'obj/verify-beta'
$selected = Import-Csv (Join-Path $root 'tests/beta-cases.csv') | Where-Object Group -eq Host
if (-not $selected -or ($selected.Method -notmatch '^[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*$')) {
    throw '검사 목록이 비었거나 메서드 이름에 필터 연산자가 있습니다.'
}
$filter = ($selected.Method | ForEach-Object { "FullyQualifiedName=$_" }) -join '|'

foreach ($project in 'DK-Drive.slnx', 'trials/WinFsp/Trial.csproj', 'trials/Development/Development.csproj') {
    dotnet build (Join-Path $root $project) -c Release --artifacts-path $out -v:q
    if ($LASTEXITCODE) { throw "빌드 실패 $project" }
}

# Never fall back to unfiltered discovery. A new GUI or mount test must not run on a user's host.
$report = "host-$([Guid]::NewGuid().ToString('N')).trx"
dotnet test (Join-Path $root 'tests/DKDrive.Tests.csproj') -c Release --no-build --artifacts-path $out `
    --filter $filter --results-directory $out --logger "trx;LogFileName=$report" -v:q
if ($LASTEXITCODE) { throw '호스트 단위 검사 실패' }
$run = ([xml](Get-Content -Raw -LiteralPath (Join-Path $out $report))).TestRun
$expected = ($selected | Measure-Object -Property Count -Sum).Sum
$counts = $run.ResultSummary.Counters
if ([int]$counts.total -ne $expected -or [int]$counts.passed -ne $expected) {
    throw "호스트 단위 검사 수 불일치 ($($counts.passed)/$expected)"
}
$methods = $run.TestDefinitions.UnitTest.TestMethod |
    Group-Object { "$($_.className).$($_.name)" } -AsHashTable -AsString
foreach ($case in $selected) {
    if ($methods[$case.Method].Count -ne [int]$case.Count) { throw "검사 누락 또는 사례 수 변경 $($case.Method)" }
}

& (Join-Path $out 'bin/Trial/release/DKDrive.Tests.exe') --no-mount
if ($LASTEXITCODE) { throw 'WinFsp 무마운트 검사 실패' }
$runner = Join-Path $out 'bin/Development/release/DKDrive.Tests.exe'
& $runner
if ($LASTEXITCODE) { throw '기본 콜백 검사 실패' }
foreach ($check in 'edit-base', 'explorer-writes', 'bulk-stop', 'retention', 'notifications', 'watch',
    'offline-changes', 'origins', 'replace-guard', 'recovery', 'startup', 'queue', 'crash', 'space',
    'batch', 'cache-race', 'cache-history', 'fit', 'reclaim', 'pressure', 'first-read', 'cleanup', 'cache', 'transfer') {
    & $runner "--verify-$check"
    if ($LASTEXITCODE) { throw "콜백 검사 실패 $check" }
}
