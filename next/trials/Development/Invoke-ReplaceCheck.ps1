param(
    [Parameter(Mandatory)][ValidateSet('ntfs','edit')][string]$Kind,
    [Parameter(Mandatory)][ValidateSet('plain','ignore','backup','backup-ignore','locked','backup-locked','source-locked','backup-source-locked','controls','restart')][string]$Mode,
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_-]{1,48}$')][string]$RunId
)

$ErrorActionPreference = 'Stop'
if ($env:DK_VM_REPLACE -cne 'isolated' -or
    (Get-CimInstance Win32_ComputerSystem).Manufacturer -notlike 'VMware*' -or
    (Get-Process -Name 'DKDrive.Tests' -ErrorAction SilentlyContinue) -or
    (Get-NetAdapter | Where-Object Status -eq 'Up') -or
    (Test-Path '\\vmware-host\Shared Folders\')) {
    throw 'Check guest isolation and snapshot first'
}
$disk = Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='D:'"
if ($disk.DriveType -ne 3 -or $disk.FileSystem -ne 'NTFS') { throw 'Local NTFS evidence disk required' }
if (Test-Path 'D:\DKDrive-*\stop.flag') { throw 'Previous trial timed out' }
$exe = Join-Path $AppDirectory 'DKDrive.Tests.exe'
$dir = "D:\DKDrive-$RunId-$Kind-$Mode"
New-Item -ItemType Directory -Path $dir | Out-Null
$watch = Join-Path $dir 'watch.txt'
"$(Get-Date -Format o) start" | Set-Content $watch
$process = Start-Process -FilePath $exe -ArgumentList @('--vm-replace',$Kind,$Mode,$dir) -WindowStyle Hidden -PassThru
"$(Get-Date -Format o) pid=$($process.Id)" | Add-Content $watch -ErrorAction Continue
# Keep the deadline independent of the mounted volume, including setup and detach.
if (-not $process.WaitForExit(30000)) {
    New-Item -ItemType File -Path "$dir\stop.flag" | Out-Null
    "$(Get-Date -Format o) TIMEOUT" | Add-Content $watch
    throw 'Stop all trials and preserve the isolated VM'
}
"$(Get-Date -Format o) exit=$($process.ExitCode)" | Add-Content $watch
if ($process.ExitCode -ne 0 -or [string](Get-Content "$dir\log.txt" -Tail 1) -cnotmatch ' PASS$') {
    throw "Inspect $dir before continuing"
}
