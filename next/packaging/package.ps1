#requires -Version 7.0
[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\obj\release-package'))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use PowerShell 7 x64 on Windows.' }
$version = '1.1.0'
$base = "DK-Drive-v$version-win-x64"
$next = (Resolve-Path "$PSScriptRoot\..").Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    if (Get-ChildItem -LiteralPath $output -Force) { throw "Select an empty output directory: $output" }
}
$work = (New-Item -ItemType Directory -Path "$next\obj\pack-$([guid]::NewGuid().ToString('N'))" -Force).FullName
$payload = (New-Item -ItemType Directory "$work\payload").FullName
$publish = "$work\publish"
dotnet publish "$next\src\DKDrive\DKDrive.csproj" -c Release -o $publish --artifacts-path "$work\artifacts" --no-self-contained -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -p:Version=$version -v:q
if ($LASTEXITCODE) { throw 'Product publish failed' }

# Only the product and the four reviewed NuGet runtime assemblies can ship.
$required = @('DK-Drive.exe','DK-Drive.dll','DK-Drive.deps.json','DK-Drive.runtimeconfig.json',
    'BouncyCastle.Cryptography.dll','Microsoft.Extensions.DependencyInjection.Abstractions.dll',
    'Microsoft.Extensions.Logging.Abstractions.dll','Renci.SshNet.dll')
$published = @(Get-ChildItem -LiteralPath $publish -File -Filter '*.dll' |
    Where-Object Name -ne 'winfsp-msil.dll' | Select-Object -ExpandProperty Name)
if (Compare-Object ($required -like '*.dll') $published) { throw 'Review the runtime dependency list.' }
foreach ($name in $required) { Copy-Item -LiteralPath "$publish\$name" -Destination $payload }
# Omitting the PDB file alone leaves its absolute path in the DLL's CodeView record.
$assembly = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead("$payload\DK-Drive.dll"))
try {
    if ($assembly.ReadDebugDirectory() | Where-Object { $_.Type -in 'CodeView','EmbeddedPortablePdb' }) {
        throw 'Remove product debug records from the release payload.'
    }
} finally { $assembly.Dispose() }
$exe = Get-Item "$payload\DK-Drive.exe"
$pe = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($exe.FullName))
try {
    if ($pe.PEHeaders.CoffHeader.Machine -ne 'Amd64' -or $exe.VersionInfo.ProductVersion.Split('+')[0] -ne $version -or
        $exe.VersionInfo.FileVersion -ne "$version.0") {
        throw 'Unexpected PE architecture or product version.'
    }
} finally { $pe.Dispose() }
# Verify each image in the product icon is present in the published apphost
# before using its PE resources for both the shortcut and Installed Apps.
$icon = [IO.File]::ReadAllBytes("$next\src\DKDrive\DK-Drive.ico")
$images = [BitConverter]::ToUInt16($icon, 4)
if (!$images -or [BitConverter]::ToUInt32($icon, 0) -ne 65536) { throw 'Invalid product icon.' }
$appHex = [Convert]::ToHexString([IO.File]::ReadAllBytes($exe.FullName))
for ($i = 0; $i -lt $images; $i++) {
    $length = [BitConverter]::ToInt32($icon, 14 + 16 * $i)
    $offset = [BitConverter]::ToInt32($icon, 18 + 16 * $i)
    if ($length -le 0 -or !$appHex.Contains([Convert]::ToHexString($icon, $offset, $length))) {
        throw "Missing product icon image $i in apphost."
    }
}
$config = Get-Content "$payload\DK-Drive.runtimeconfig.json" -Raw | ConvertFrom-Json
if (!($config.runtimeOptions.frameworks | Where-Object { $_.name -eq 'Microsoft.WindowsDesktop.App' -and $_.version -like '10.*' })) {
    throw 'Expected framework-dependent .NET 10 Desktop application.'
}

Copy-Item -LiteralPath "$next\..\LICENSE" -Destination "$payload\LICENSE.txt"
Copy-Item -LiteralPath "$PSScriptRoot\START-HERE.txt" -Destination $payload
$dotnet = Split-Path (Get-Command dotnet.exe).Source
$notice = "$payload\THIRD-PARTY.txt"
function Add-Notice([string]$Label, [string]$File) {
    if (!(Test-Path -LiteralPath $File -PathType Leaf)) { throw "Missing notice for $Label" }
    Add-Content -LiteralPath $notice -Encoding utf8 -Value "`n==== $Label ====`n"
    Get-Content -LiteralPath $File -Raw | Add-Content -LiteralPath $notice -Encoding utf8
}
Add-Notice '.NET apphost' "$dotnet\LICENSE.txt"
Add-Notice '.NET notices' "$dotnet\ThirdPartyNotices.txt"
$nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME\.nuget\packages" }
$deps = Get-Content "$payload\DK-Drive.deps.json" -Raw | ConvertFrom-Json
$packages = @($deps.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' })
if ($packages.Count -ne 4) { throw 'Review package licenses before distribution.' }
foreach ($package in $packages) {
    $folder = Join-Path $nuget $package.Value.path
    switch -Wildcard ($package.Name) {
        'SSH.NET/*' {
            # This package supplies MIT metadata, but no separate license file.
            [xml]$spec = Get-Content "$folder\ssh.net.nuspec" -Raw
            if ($spec.package.metadata.license.InnerText -ne 'MIT') { throw 'Review SSH.NET license' }
            $mit = Get-Content "$payload\LICENSE.txt" -Raw
            $mit = $mit.Replace('Copyright (c) 2026 DKDrive contributors', $spec.package.metadata.copyright)
            Add-Content -LiteralPath $notice -Encoding utf8 -Value "`n==== $($package.Name) ====`n$mit"
        }
        'BouncyCastle.Cryptography/*' { Add-Notice $package.Name "$folder\LICENSE.md" }
        'Microsoft.Extensions.*' {
            Add-Notice $package.Name "$folder\LICENSE.TXT"
            Add-Notice $package.Name "$folder\THIRD-PARTY-NOTICES.TXT"
        }
        default { throw "Unknown dependency $($package.Name)" }
    }
}
$zip = "$work\$base.zip"
$msi = "$work\$base-setup.msi"
[IO.Compression.ZipFile]::CreateFromDirectory($payload, $zip)
[IO.Compression.ZipFile]::ExtractToDirectory($zip, "$work\zip-check")
foreach ($file in Get-ChildItem -LiteralPath $payload -File) {
    if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne
        (Get-FileHash -LiteralPath "$work\zip-check\$($file.Name)").Hash) { throw "ZIP mismatch: $($file.Name)" }
}
& "$PSScriptRoot\installer.ps1" -Payload $payload -Work $work -Destination $msi -Version $version
$hashes = foreach ($path in @($zip,$msi)) {
    (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($path)
}
$hashes | Set-Content "$work\SHA256SUMS.txt" -Encoding ascii
if (!(Test-Path -LiteralPath $output)) { New-Item -ItemType Directory -Path $output | Out-Null }
foreach ($path in @($zip,$msi,"$work\SHA256SUMS.txt")) {
    [IO.File]::Copy($path, (Join-Path $output ([IO.Path]::GetFileName($path))), $false)
}
Write-Host "Verified package files in $output"
$hashes
