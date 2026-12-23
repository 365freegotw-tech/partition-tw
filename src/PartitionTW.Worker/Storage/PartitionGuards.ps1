# Shared guards for the elevated bridge. Loaded by StorageBridge.ps1 and DeleteService.ps1.
# System tools resolve from GetSystemDirectoryW, never from PATH or %SystemRoot%.
$script:SystemDirectory = [Environment]::SystemDirectory
# Modules load only from the Windows PowerShell installation, not from user module folders.
$env:PSModulePath = Join-Path $PSHOME 'Modules'

function Get-SystemTool([string]$Name) {
  if ($Name -notmatch '^[A-Za-z0-9]+\.exe$') { throw 'Unsupported system tool' }
  $path = Join-Path $script:SystemDirectory $Name
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "System tool is missing: $Name" }
  return $path
}

$script:BridgeTargets = [hashtable]::new(@{
  'read-disks' = 'None'; 'read-letters' = 'None'; 'letter-free' = 'None'
  'recovery-info' = 'None'; 'winre-size' = 'None'; 'winre-hash' = 'None'; 'recovery-disable' = 'None'
  'recovery-enable' = 'None'; 'schedule' = 'None'; 'repair' = 'None'
  'read-disk' = 'Disk'; 'read-partitions' = 'Disk'; 'create' = 'Disk'; 'recovery-create' = 'Disk'
  'read-safety' = 'PartitionRead'; 'read-volume' = 'PartitionRead'; 'read-limits' = 'PartitionRead'
  'resize' = 'Partition'; 'format' = 'Partition'; 'label' = 'Partition'; 'letter' = 'Partition'
  'delete' = 'Partition'; 'scan' = 'Partition'; 'recovery-standard' = 'Partition'
  'recovery-stage' = 'Partition'; 'recovery-delete' = 'Partition'
  'recovery-prepare' = 'Partition'; 'recovery-register' = 'Partition'
}, [StringComparer]::Ordinal)

function Test-BridgePositiveNumber([string]$Text) {
  [UInt64]$number = 0
  return ($Text -cmatch '^[0-9]{1,20}\z' -and
    [UInt64]::TryParse($Text, [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$number) -and $number -gt 0)
}

# Mirrors BridgeCommand.Validate in the application. Every field is checked before any cmdlet runs.
function Assert-BridgeRequest([string]$Action, [string]$DiskNumber, [string]$PartitionNumber, [string]$Value, [string]$Extra) {
  if (-not $script:BridgeTargets.ContainsKey($Action)) { throw 'Unsupported bridge action' }
  if ($DiskNumber -cnotmatch '^(?:-1|[0-9]{1,4})\z' -or $PartitionNumber -cnotmatch '^(?:-1|[0-9]{1,4})\z') {
    throw 'Invalid disk or partition number'
  }
  $disk = [int]$DiskNumber
  $partition = [int]$PartitionNumber
  $validDisk = $disk -ge 0 -and $disk -le 1023
  $validTarget = switch ($script:BridgeTargets[$Action]) {
    'None' { $disk -eq -1 -and $partition -eq -1 }
    'Disk' { $validDisk -and $partition -eq -1 }
    'PartitionRead' { $validDisk -and $partition -ge 0 -and $partition -le 1023 }
    'Partition' { $validDisk -and $partition -ge 1 -and $partition -le 1023 }
  }
  if (-not $validTarget) { throw 'Disk or partition number does not match the action' }
  $noExtra = $Extra.Length -eq 0
  $ok = switch -CaseSensitive ($Action) {
    { $_ -cin @('letter-free','letter','schedule','repair') } { $Value -cmatch '^[A-Z]\z' -and $noExtra; break }
    'resize' { (Test-BridgePositiveNumber $Value) -and $noExtra; break }
    { $_ -cin @('create','recovery-create') } { (Test-BridgePositiveNumber $Value) -and (Test-BridgePositiveNumber $Extra); break }
    'format' { $Value -cmatch '^(?:NTFS|exFAT)\z' -and $noExtra; break }
    'label' { $Value.Length -le 32 -and $Value -cnotmatch '[\p{Cc}\\/:*?"<>|]' -and $noExtra; break }
    { $_ -cin @('winre-size','winre-hash') } {
      ($Value.Length -eq 0 -or ($Value -cnotmatch '[^\x00-\x7f]' -and
        [regex]::IsMatch($Value, '^\\\\\?\\GLOBALROOT\\device\\harddisk[0-9]{1,4}\\partition[0-9]{1,4}\\Recovery\\WindowsRE\z', 'IgnoreCase, CultureInvariant'))) -and $noExtra
      break
    }
    'recovery-delete' {
      $fields = $Value -csplit ':'
      $fields.Length -eq 2 -and (Test-BridgePositiveNumber $fields[0]) -and (Test-BridgePositiveNumber $fields[1]) -and
        $Extra.Length -le 512 -and -not [string]::IsNullOrWhiteSpace($Extra) -and $Extra -cnotmatch '\p{Cc}'
      break
    }
    default { $Value.Length -eq 0 -and $noExtra }
  }
  if (-not $ok) { throw 'Bridge request arguments rejected' }
}

# Execution-side check repeated right before a write: only basic data partitions (GPT basic data
# or MBR type 0x07) that are not EFI/MSR/recovery/OEM/hidden/read-only/offline/system may change.
function Assert-DataPartition($Partition, [switch]$AllowWindows) {
  $gpt = ([string]$Partition.GptType).Trim('{}')
  $basic = ($gpt -and $gpt -eq 'ebd0a0a2-b9e5-4433-87c0-68b6b72699c7') -or (-not $gpt -and [int]$Partition.MbrType -eq 7)
  if (-not $basic) { throw 'Protected partition type' }
  if ($Partition.IsHidden -or $Partition.IsReadOnly -or $Partition.IsOffline) { throw 'Protected partition state' }
  $windows = $AllowWindows -and [bool]$Partition.IsBoot
  if ($Partition.IsBoot -and -not $AllowWindows) { throw 'Windows partition cannot be changed this way' }
  if (($Partition.IsSystem -or $Partition.IsActive) -and -not $windows) { throw 'System partition cannot be changed' }
}

# BitLocker state of a lettered volume: true when encrypted, encrypting, decrypting or protected.
function Test-VolumeEncrypted([string]$Letter) {
  if ($Letter -cnotmatch '^[A-Z]$') { throw 'Invalid drive letter' }
  try {
    $bit = Get-BitLockerVolume -MountPoint "${Letter}:" -ErrorAction Stop
    return [bool]($bit.VolumeStatus -notin @('FullyDecrypted', 0) -or $bit.ProtectionStatus -notin @('Off', 0) -or $bit.EncryptionPercentage -ne 0)
  } catch {
    $wmiBit = Get-CimInstance -Namespace 'Root\CIMV2\Security\MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume -Filter "DriveLetter = '${Letter}:'" -ErrorAction Stop | Select-Object -First 1
    if ($null -eq $wmiBit) { throw "BitLocker state cannot be confirmed: ${Letter}:" }
    return [bool]($wmiBit.ConversionStatus -ne 0 -or $wmiBit.ProtectionStatus -ne 0)
  }
}

function Assert-NotRedirected([string]$Path) {
  $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
  if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Folder is redirected' }
}
