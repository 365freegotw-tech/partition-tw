param([int]$DiskNumber, [int]$PartitionNumber, [switch]$RecoveryRebuild,
      [UInt64]$ExpectedOffset = 0, [UInt64]$ExpectedSize = 0, [string]$ExpectedIdentity = '')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PartitionGuards.ps1')
$p = Get-Partition -DiskNumber $DiskNumber -PartitionNumber $PartitionNumber -ErrorAction Stop
$gpt = ([string]$p.GptType).Trim('{}')
$recovery = $gpt -eq 'de94bba4-06d1-4d40-a16a-bfd50179d6ac' -or [int]$p.MbrType -eq 39
if ($RecoveryRebuild) {
  $d = Get-Disk -Number $DiskNumber -ErrorAction Stop
  $identity = if ($d.UniqueId) { [string]$d.UniqueId } else { [string]$d.SerialNumber }
  if (-not $recovery -or [UInt64]$p.Offset -ne $ExpectedOffset -or [UInt64]$p.Size -ne $ExpectedSize -or
      [string]::IsNullOrWhiteSpace($ExpectedIdentity) -or $identity -ne $ExpectedIdentity -or ([string]$p.DriveLetter).Trim([char]0, ' ') -match '^[A-Za-z]$') { throw 'Recovery deletion whitelist mismatch' }
  $info = & (Get-SystemTool 'reagentc.exe') /info 2>&1 | Out-String
  if ($LASTEXITCODE -ne 0 -or $info -notmatch 'Windows\s*RE\s*(status|狀態|状态)\s*[:：]\s*(Disabled|已停用|已禁用|停用|禁用)') { throw 'WinRE must be disabled before recovery deletion' }
  if (-not (Test-Path -LiteralPath (Join-Path $script:SystemDirectory 'Recovery\winre.wim') -PathType Leaf)) { throw 'Staged winre.wim is missing' }
} elseif ($recovery -or (-not $p.DriveLetter) -or ($gpt -and $gpt -ne 'ebd0a0a2-b9e5-4433-87c0-68b6b72699c7') -or
          ([int]$p.MbrType -ne 0 -and [int]$p.MbrType -ne 7) -or $p.IsSystem -or $p.IsBoot -or $p.IsOem -or
          $p.IsActive -or $p.IsHidden -or $p.IsReadOnly -or $p.NoDefaultDriveLetter) {
  throw 'Protected partition cannot be deleted'
} elseif (Test-VolumeEncrypted ([string]$p.DriveLetter).Trim([char]0, ' ').ToUpperInvariant()) {
  throw 'BitLocker volume cannot be deleted'
}
Remove-Partition -DiskNumber $DiskNumber -PartitionNumber $PartitionNumber -Confirm:$false -ErrorAction Stop | Out-Null
