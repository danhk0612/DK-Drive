# Build a per-user MSI using the Windows Installer database API. No custom actions.
param([string]$Payload, [string]$Destination, [string]$Work, [ValidateSet('1.1.0')][string]$Version = '1.1.0')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-ComMember($Object, $Name, [object[]]$Values = @(), $Mode = 'InvokeMethod') {
    $Object.GetType().InvokeMember($Name, $Mode, $null, $Object, $Values)
}
function Add-Table([string]$Name, [string]$Columns, [string]$Types, [string]$Keys, [string[]]$Rows) {
    $lines = @($Columns, $Types, "$Name|$Keys") + $Rows
    $lines = $lines.ForEach({ $_.Replace('|', "`t").Replace('~', '|') })
    [IO.File]::WriteAllText("$Work\$Name.idt", ($lines -join "`r`n") + "`r`n", [Text.Encoding]::ASCII)
    Invoke-ComMember $database Import @($Work, "$Name.idt")
}

$installer = New-Object -ComObject WindowsInstaller.Installer
$database = Invoke-ComMember $installer OpenDatabase @($Destination, 3)
$summary = Invoke-ComMember $database SummaryInformation @(12) GetProperty
foreach ($pair in @(@(1,1252), @(2,'Installation Database'), @(3,'DK-Drive'), @(4,'DK-Drive'),
    @(7,'x64;1033'), @(9,([guid]::NewGuid().ToString('B').ToUpperInvariant())), @(14,500), @(15,10), @(18,'DK-Drive'))) {
    Invoke-ComMember $summary Property $pair SetProperty
}
Invoke-ComMember $summary Persist

# Keep the stable MSI family and install directory separate from Inno Setup 0.9.3.
$family = '{6676E992-FC50-4682-A481-D98F92385405}'
$properties = @(
    'ProductCode|{B0DA361F-474A-45DF-84A2-18E38B194D3B}',
    "UpgradeCode|$family",
    'ProductName|DK-Drive',
    'Manufacturer|DK-Drive',
    'ProductLanguage|1033',
    "ProductVersion|$Version",
    'SecureCustomProperties|DKOLDER;DKNEWER',
    'ARPPRODUCTICON|DKDrive.exe',
    'ARPNOMODIFY|1',
    'ARPNOREPAIR|1'
)
Add-Table Property 'Property|Value' 's72|l0' Property $properties
# VersionMinInclusive (256) for 1.0.0. OnlyDetect (2) for later releases.
$upgrades = @("$family|1.0.0|$Version||256|ALL|DKOLDER", "$family|$Version|||2||DKNEWER")
Add-Table Upgrade 'UpgradeCode|VersionMin|VersionMax|Language|Attributes|Remove|ActionProperty' 's38|S20|S20|S255|i4|S255|s72' 'UpgradeCode|VersionMin|VersionMax|Language|Attributes' $upgrades
$conditions = @('Installed OR NOT DKNEWER|A newer version of DK-Drive is already installed.')
Add-Table LaunchCondition 'Condition|Description' 's255|l255' Condition $conditions
Add-Table Directory 'Directory|Directory_Parent|DefaultDir' 's72|S72|l255' Directory @(
    'TARGETDIR||SourceDir', 'LocalAppDataFolder|TARGETDIR|.', 'ProgramMenuFolder|TARGETDIR|.',
    'USERPROGRAMS|LocalAppDataFolder|Programs', 'APPDIR|USERPROGRAMS|DKDRIVE1~DK-Drive 1'
)
Add-Table Feature 'Feature|Feature_Parent|Title|Description|Display|Level|Directory_|Attributes' 's38|S38|L64|L255|I2|i2|S72|i2' Feature @(
    'Main||DK-Drive||1|1|APPDIR|0'
)
Add-Table Component 'Component|ComponentId|Directory_|Attributes|Condition|KeyPath' 's72|S38|s72|i2|S255|S72' Component @(
    'App|{1407C92C-0733-42F5-AA31-ABA36EB591F9}|APPDIR|256||AppExe'
)
Add-Table FeatureComponents 'Feature_|Component_' 's38|s72' 'Feature_|Component_' @('Main|App')
$shortcuts = @('StartMenu|ProgramMenuFolder|DK-Drive|App|Main||DK-Drive||DKDrive.exe|0|1|APPDIR')
Add-Table Shortcut 'Shortcut|Directory_|Name|Component_|Target|Arguments|Description|Hotkey|Icon_|IconIndex|ShowCmd|WkDir' 's72|s72|l128|s72|s72|S255|L255|I2|S72|I2|I2|S72' Shortcut $shortcuts
$sequence = @(
    'FindRelatedProducts||25', 'LaunchConditions||100',
    'CostInitialize||800', 'FileCost||900', 'CostFinalize||1000', 'InstallValidate||1400',
    'InstallInitialize||1500', 'RemoveExistingProducts|DKOLDER|1510', 'ProcessComponents||1600', 'UnpublishFeatures||1800',
    'RemoveShortcuts||3200', 'RemoveFiles||3500', 'InstallFiles||4000', 'CreateShortcuts||4500',
    'RegisterUser||6000', 'RegisterProduct||6100', 'PublishFeatures||6300',
    'PublishProduct||6400', 'InstallFinalize||6600'
)
Add-Table InstallExecuteSequence 'Action|Condition|Sequence' 's72|S255|I2' Action $sequence

# Keep the DDF ASCII and use relative source paths so non-ASCII worktree names are safe.
$files = @(Get-ChildItem -LiteralPath $Payload -File | Sort-Object Name)
$directives = @('.OPTION EXPLICIT', '.Set CabinetNameTemplate=data.cab', '.Set DiskDirectory1=.',
    '.Set MaxDiskSize=0', '.Set Cabinet=ON', '.Set Compress=ON', '.Set CompressionType=MSZIP')
$rows = for ($i = 1; $i -le $files.Count; $i++) {
    $file = $files[$i-1]
    $key = if ($file.Name -eq 'DK-Drive.exe') { 'AppExe' } else { "F$i" }
    $directives += "payload\$($file.Name) $key"
    # CostFinalize evaluates the installed key file before RemoveExistingProducts.
    # An unversioned AppExe can skip the entire component during a major upgrade.
    $fileVersion = if ($key -eq "AppExe") { "$Version.0" } else { "" }
    "$key|App|D$i.bin~$($file.Name)|$($file.Length)|$fileVersion||512|$i"
}
Add-Table File 'File|Component_|FileName|FileSize|Version|Language|Attributes|Sequence' 's72|s72|l255|i4|S72|S20|I2|i2' File $rows
Add-Table Media 'DiskId|LastSequence|DiskPrompt|Cabinet|VolumeLabel|Source' 'i2|i4|L64|S255|S32|S72' DiskId @("1|$($files.Count)||#data.cab||")
Push-Location -LiteralPath $Work
try {
    $directives | Set-Content -LiteralPath payload.ddf -Encoding ascii
    & "$env:SystemRoot\System32\makecab.exe" /F payload.ddf | Out-Null
    if ($LASTEXITCODE) { throw "Cabinet generation failed" }
} finally { Pop-Location }
# Advertised shortcuts require an EXE icon stream matching the target extension.
Add-Table Icon 'Name|Data' 's72|v0' Name @()
$iconRecord = Invoke-ComMember $installer CreateRecord @(1)
Invoke-ComMember $iconRecord SetStream @(1, "$Payload\DK-Drive.exe")
$iconView = Invoke-ComMember $database OpenView @('INSERT INTO `Icon` (`Name`,`Data`) VALUES (''DKDrive.exe'', ?)')
Invoke-ComMember $iconView Execute @($iconRecord)
Invoke-ComMember $iconView Close
$record = Invoke-ComMember $installer CreateRecord @(1)
Invoke-ComMember $record SetStream @(1, "$Work\data.cab")
$view = Invoke-ComMember $database OpenView @('INSERT INTO `_Streams` (`Name`,`Data`) VALUES (''data.cab'', ?)')
Invoke-ComMember $view Execute @($record)
Invoke-ComMember $view Close
Invoke-ComMember $database Commit
foreach ($item in @($view,$record,$iconView,$iconRecord,$summary,$database)) {
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($item)
}

# Reopen the MSI read-only. Verify the embedded stream length and every source CAB member.
$check = Invoke-ComMember $installer OpenDatabase @($Destination, 0)
$metadata = Invoke-ComMember $check SummaryInformation @(0) GetProperty
if ((Invoke-ComMember $metadata Property @(7) GetProperty) -ne 'x64;1033' -or
    (Invoke-ComMember $metadata Property @(15) GetProperty) -ne 10) { throw 'Unexpected MSI architecture or privilege flags.' }
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($metadata)
$tables = @{File=$rows.Replace('~', '|'); InstallExecuteSequence=$sequence; Property=$properties
    Upgrade=$upgrades; LaunchCondition=$conditions; Shortcut=$shortcuts}
foreach ($table in $tables.Keys) {
    $view = Invoke-ComMember $check OpenView @(('SELECT * FROM `' + $table + '`'))
    Invoke-ComMember $view Execute
    $actual = @(while ($r = Invoke-ComMember $view Fetch) {
        $count = Invoke-ComMember $r FieldCount @() GetProperty
        $fields = for ($i = 1; $i -le $count; $i++) { Invoke-ComMember $r StringData @($i) GetProperty }
        $fields -join '|'
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($r)
    })
    $expected = $tables[$table]
    if (Compare-Object $expected $actual -CaseSensitive) { throw "MSI table mismatch: $table" }
    Invoke-ComMember $view Close
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
}
$iconView = Invoke-ComMember $check OpenView @('SELECT `Data` FROM `Icon` WHERE `Name`=''DKDrive.exe''')
Invoke-ComMember $iconView Execute
$iconRecord = Invoke-ComMember $iconView Fetch
if ((Invoke-ComMember $iconRecord DataSize @(1) GetProperty) -ne (Get-Item "$Payload\DK-Drive.exe").Length) {
    throw 'Embedded application icon length mismatch.'
}
Invoke-ComMember $iconView Close
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($iconRecord)
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($iconView)
$view = Invoke-ComMember $check OpenView @('SELECT `Data` FROM `_Streams` WHERE `Name`=''data.cab''')
Invoke-ComMember $view Execute
$stream = Invoke-ComMember $view Fetch
$size = Invoke-ComMember $stream DataSize @(1) GetProperty
if ($size -ne (Get-Item -LiteralPath "$Work\data.cab").Length) { throw 'Embedded CAB length mismatch' }
Invoke-ComMember $view Close
foreach ($item in @($stream,$view,$check,$installer)) {
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($item)
}
New-Item -ItemType Directory -Path "$Work\unpack" | Out-Null
Push-Location -LiteralPath $Work
try {
    & "$env:SystemRoot\System32\expand.exe" -F:* data.cab unpack | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot extract embedded cabinet' }
} finally { Pop-Location }
foreach ($row in $rows) {
    $parts = $row.Split('|')
    $name = $parts[2].Split('~')[1]
    if ((Get-FileHash -LiteralPath "$Work\unpack\$($parts[0])").Hash -ne
        (Get-FileHash -LiteralPath "$Payload\$name").Hash) { throw "MSI payload mismatch: $name" }
}
