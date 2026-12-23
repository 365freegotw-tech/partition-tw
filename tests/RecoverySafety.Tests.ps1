# Behavior tests against the production PowerShell guards; no disks are mounted or modified.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\src\PartitionTW.Worker\Storage\PartitionGuards.ps1')
. (Join-Path $PSScriptRoot '..\src\PartitionTW.Worker\Storage\RecoverySafety.ps1')
# Tools are resolved through Get-SystemTool and the staged image through $script:SystemDirectory;
# both are redirected to a temporary test tree here.
function Get-SystemTool([string]$Name) { $Name }
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('PartitionTW-safety-' + [guid]::NewGuid())
$script:enabled = $false
$script:passed = 0
function reagentc.exe {
  $global:LASTEXITCODE = 0
  if ($script:enabled) { 'Windows RE status: Enabled' } else { 'Windows RE status: Disabled' }
}
function Check([string]$Name, [bool]$Expected) {
  $actual = $false
  try { $actual = Test-StandardRecoveryTree (Join-Path $testRoot 'volume') } catch { $actual = $false }
  if ($actual -ne $Expected) { throw "FAIL $Name expected=$Expected actual=$actual" }
  $script:passed++
  "PASS $Name"
}
function Check-Bridge([string]$Action, [string]$Disk, [string]$Partition, [string]$Value, [string]$Extra, [string]$ExpectedError = '') {
  $actualError = ''
  try { Assert-BridgeRequest $Action $Disk $Partition $Value $Extra }
  catch { $actualError = $_.Exception.Message }
  if ($actualError -ne $ExpectedError) { throw "FAIL bridge $Action expected='$ExpectedError' actual='$actualError'" }
  $script:passed++
}

try {
  $valid = @(
    @('read-disks', -1, -1, '', ''),
    @('read-disk', 0, -1, '', ''),
    @('read-partitions', 0, -1, '', ''),
    @('read-safety', 0, 0, '', ''),
    @('read-volume', 0, 0, '', ''),
    @('read-limits', 0, 0, '', ''),
    @('read-letters', -1, -1, '', ''),
    @('letter-free', -1, -1, 'Z', ''),
    @('resize', 0, 3, '18446744073709551615', ''),
    @('create', 0, -1, '1048576', '4294967296'),
    @('format', 0, 4, 'NTFS', ''),
    @('format', 0, 4, 'exFAT', ''),
    @('label', 0, 4, ' 資料 Data_01 ', ''),
    @('label', 0, 4, '', ''),
    @('letter', 0, 4, 'E', ''),
    @('delete', 0, 4, '', ''),
    @('scan', 0, 4, '', ''),
    @('schedule', -1, -1, 'C', ''),
    @('repair', -1, -1, 'D', ''),
    @('recovery-info', -1, -1, '', ''),
    @('winre-size', -1, -1, '', ''),
    @('winre-size', -1, -1, '\\?\globalroot\Device\HardDisk0\Partition4\Recovery\WindowsRE', ''),
    @('winre-hash', -1, -1, '', ''),
    @('winre-hash', -1, -1, '\\?\globalroot\Device\HardDisk0\Partition4\Recovery\WindowsRE', ''),
    @('recovery-standard', 0, 4, '', ''),
    @('recovery-disable', -1, -1, '', ''),
    @('recovery-stage', 0, 4, '', ''),
    @('recovery-enable', -1, -1, '', ''),
    @('recovery-delete', 0, 4, '1000:2000', ' Disk identity '),
    @('recovery-create', 0, -1, '1048576', '1073741824'),
    @('recovery-prepare', 0, 4, '', ''),
    @('recovery-register', 1023, 1023, '', '')
  )
  foreach ($request in $valid) { Check-Bridge @request }
  $actions = @($valid | ForEach-Object { $_[0] } | Sort-Object -Unique)
  if ($actions.Count -ne 28 -or @(Compare-Object $actions @($script:BridgeTargets.Keys) -CaseSensitive).Count -ne 0) {
    throw 'Bridge test cases must cover all actions'
  }

  $targetError = 'Disk or partition number does not match the action'
  $numberError = 'Invalid disk or partition number'
  $argumentError = 'Bridge request arguments rejected'
  Check-Bridge 'read-disks' 0 -1 '' '' $targetError
  Check-Bridge 'read-disk' 0 1 '' '' $targetError
  Check-Bridge 'read-disk' 1024 -1 '' '' $targetError
  Check-Bridge 'read-disk' -2 -1 '' '' $numberError
  Check-Bridge 'read-disk' '' -1 '' '' $numberError
  Check-Bridge 'read-disk' "0`n" -1 '' '' $numberError
  Check-Bridge 'read-volume' 0 -1 '' '' $targetError
  Check-Bridge 'read-limits' 0 1024 '' '' $targetError
  Check-Bridge 'resize' 0 0 '1' '' $targetError
  Check-Bridge 'resize' 0 -1 '1' '' $targetError
  Check-Bridge 'create' 0 0 '1' '1' $targetError
  Check-Bridge 'READ-DISKS' -1 -1 '' '' 'Unsupported bridge action'
  Check-Bridge ('read-disks' + [char]0xad) -1 -1 '' '' 'Unsupported bridge action'
  Check-Bridge 'read-letters' -1 -1 ' ' '' $argumentError
  Check-Bridge 'resize' 0 3 '0' '' $argumentError
  Check-Bridge 'resize' 0 3 '18446744073709551616' '' $argumentError
  Check-Bridge 'resize' 0 3 "1`n" '' $argumentError
  Check-Bridge 'create' 0 -1 '1' '0' $argumentError
  Check-Bridge 'schedule' -1 -1 'C & unexpected' '' $argumentError
  Check-Bridge 'letter' 0 4 "E`n" '' $argumentError
  Check-Bridge 'format' 0 4 'ntfs' '' $argumentError
  Check-Bridge 'format' 0 4 ('NTFS' + [char]0xad) '' $argumentError
  Check-Bridge 'label' 0 4 ('data' + [char]0x85) '' $argumentError
  Check-Bridge 'label' 0 4 'a"b' '' $argumentError
  Check-Bridge 'label' 0 4 ('x' * 33) '' $argumentError
  Check-Bridge 'winre-size' -1 -1 'C:\Users\Public\winre' '' $argumentError
  Check-Bridge 'winre-size' -1 -1 ("\\?\GLOBALROOT\device\harddisk0\partition4\Recovery\WindowsRE" + [char]10) '' $argumentError
  Check-Bridge 'scan' 0 4 '' '/f' $argumentError
  Check-Bridge 'recovery-delete' 0 4 '0:2000' 'disk' $argumentError
  Check-Bridge 'recovery-delete' 0 4 '1000:18446744073709551616' 'disk' $argumentError
  Check-Bridge 'recovery-delete' 0 4 '1000:2000' ([string][char]0x2003) $argumentError
  Check-Bridge 'recovery-delete' 0 4 '1000:2000' ('disk' + [char]0x85) $argumentError
  Check-Bridge 'recovery-delete' 0 4 '1000:2000' ('x' * 513) $argumentError
  "PASS bridge requests ($script:passed cases, $($actions.Count) actions)"

  $script:SystemDirectory = Join-Path $testRoot 'Windows\System32'
  $stage = Join-Path $script:SystemDirectory 'Recovery'
  $volume = Join-Path $testRoot 'volume'
  $folder = Join-Path $volume 'Recovery\WindowsRE'
  New-Item -ItemType Directory $stage,$folder -Force | Out-Null
  [IO.File]::WriteAllBytes((Join-Path $stage 'winre.wim'), [byte[]](1,2,3))
  [IO.File]::WriteAllBytes((Join-Path $folder 'winre.wim'), [byte[]](1,2,3))
  $script:enabled = $true
  Check 'standard enabled image' $true
  Remove-Item $folder -Recurse -Force
  Check 'missing WindowsRE with enabled WinRE' $false
  $script:enabled = $false
  Check 'Win10 removed WindowsRE with staged image' $true
  [IO.File]::WriteAllText((Join-Path $volume 'Recovery\oem.dat'),'keep')
  Check 'OEM file beside missing WindowsRE' $false
  Remove-Item (Join-Path $volume 'Recovery\oem.dat') -Force
  Remove-Item (Join-Path $volume 'Recovery') -Recurse -Force
  Check 'Win10 removed entire Recovery with staged image' $true
  [IO.File]::WriteAllText((Join-Path $volume 'personal.txt'),'keep')
  Check 'extra root file' $false
  Remove-Item (Join-Path $volume 'personal.txt') -Force
  [IO.File]::WriteAllBytes((Join-Path $stage 'winre.wim'), [byte[]]@())
  Check 'empty staged image' $false
  Remove-Item (Join-Path $stage 'winre.wim') -Force
  Check 'missing staged image' $false
  [IO.File]::WriteAllBytes((Join-Path $stage 'winre.wim'), [byte[]](1,2,3))
  New-Item -ItemType Directory $folder -Force | Out-Null
  [IO.File]::WriteAllText((Join-Path $folder 'oem.dat'),'keep')
  Check 'extra file inside WindowsRE' $false
  Remove-Item (Join-Path $folder 'oem.dat') -Force
  [IO.File]::WriteAllText((Join-Path $folder 'SrSettings.ini'),'nonempty')
  Check 'nonempty SrSettings.ini' $false
  [IO.File]::WriteAllText((Join-Path $folder 'SrSettings.ini'),'')
  Check 'empty SrSettings.ini' $true
  New-Item -ItemType Directory (Join-Path $folder 'winre.wim') | Out-Null
  Check 'directory named winre.wim' $false
  Remove-Item (Join-Path $folder 'winre.wim') -Force
  Remove-Item $folder -Recurse -Force
  $linkType = if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) { 'Junction' } else { 'SymbolicLink' }
  New-Item -ItemType $linkType -Path $folder -Target $stage | Out-Null
  Check 'WindowsRE reparse point' $false
  # Remove the link itself, without traversing its target.
  [IO.Directory]::Delete($folder)
  "Passed: $script:passed; Failed: 0"
} finally {
  Remove-Item function:Get-SystemTool
  Remove-Item $testRoot -Recurse -Force -ErrorAction SilentlyContinue
  Remove-Item function:reagentc.exe
}
