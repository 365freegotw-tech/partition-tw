param([ValidateSet('worker','read-disks','read-disk','read-partitions','read-safety','read-volume','read-limits','read-letters','letter-free','resize','create','format','label','letter','delete','scan','schedule','repair','recovery-info','winre-size','recovery-standard','recovery-disable','recovery-stage','recovery-enable','recovery-delete','recovery-create','recovery-prepare','recovery-register')][string]$Action,
      [string]$DiskNumber, [string]$PartitionNumber, [string]$Value, [string]$Extra)
$ErrorActionPreference = 'Stop'
function Invoke-Observed([string]$Name, [scriptblock]$Body) {
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $result = 'ok'
  [Console]::Error.WriteLine("CMDLET START $Name")
  try { & $Body }
  catch { $result = 'failed'; throw }
  finally { [Console]::Error.WriteLine("CMDLET END $Name elapsed_ms=$($watch.ElapsedMilliseconds) result=$result") }
}
function Invoke-TemporaryPartitionPath([int]$Disk, [int]$Partition, [scriptblock]$Body) {
  $p = Get-Partition -DiskNumber $Disk -PartitionNumber $Partition -ErrorAction Stop
  if (([string]$p.DriveLetter).Trim([char]0, ' ') -match '^[A-Za-z]$') { throw 'Recovery partition unexpectedly has a drive letter' }
  $parent = Join-Path $env:ProgramData 'PartitionTW'
  New-Item -ItemType Directory -Path $parent -Force -ErrorAction Stop | Out-Null
  $mount = Join-Path $parent "RecoveryMount-$Disk-$Partition"
  New-Item -ItemType Directory -Path $mount -Force -ErrorAction Stop | Out-Null
  $access = "$mount\"
  $attached = @($p.AccessPaths | Where-Object { $_.TrimEnd([char]92) -eq $mount }).Count -gt 0
  if (-not $attached) {
    if (@(Get-ChildItem -LiteralPath $mount -Force -ErrorAction Stop).Count -gt 0) { throw 'Recovery mount directory is occupied' }
    Add-PartitionAccessPath -DiskNumber $Disk -PartitionNumber $Partition -AccessPath $access -ErrorAction Stop | Out-Null
  }
  try { & $Body $access }
  finally {
    Remove-PartitionAccessPath -DiskNumber $Disk -PartitionNumber $Partition -AccessPath $access -ErrorAction Stop | Out-Null
    Remove-Item -LiteralPath $mount -Force -ErrorAction SilentlyContinue
  }
}
function Invoke-BridgeAction([string]$Action, [string]$DiskNumber, [string]$PartitionNumber, [string]$Value, [string]$Extra) {
  switch ($Action) {
    'read-disks' {
      $items = @(Invoke-Observed 'Get-CimInstance Win32_DiskDrive' { Get-CimInstance Win32_DiskDrive -ErrorAction Stop } | ForEach-Object {
        @{ Number = [int]$_.Index; Size = [UInt64]$_.Size; Style = 'Other'; BusType = ''; IsDynamic = $false; IsStorageSpaces = $false; IsRaid = $false; IsOffline = $false; IsReadOnly = $false }
      })
      ConvertTo-Json -InputObject $items -Compress -Depth 5
    }
    'read-disk' {
      $d = Invoke-Observed 'Get-Disk' { Get-Disk -Number ([int]$DiskNumber) -ErrorAction Stop }
      $old = @(Invoke-Observed 'Get-CimInstance Win32_DiskPartition' { Get-CimInstance Win32_DiskPartition -Filter "DiskIndex = $DiskNumber" -ErrorAction Stop })
      @{ Number = [int]$d.Number; Size = [UInt64]$d.Size
         Style = if ($d.PartitionStyle -eq 'GPT' -or $d.PartitionStyle -eq 2) { 'Gpt' } elseif ($d.PartitionStyle -eq 'MBR' -or $d.PartitionStyle -eq 1) { 'Mbr' } else { 'Other' }
         BusType = [string]$d.BusType; IsDynamic = [bool](@($old | Where-Object Type -Match 'Logical Disk Manager').Count -gt 0)
         IsStorageSpaces = [bool]($d.BusType -eq 'Spaces'); IsRaid = [bool]($d.BusType -eq 'RAID')
         IsOffline = [bool]$d.IsOffline; IsReadOnly = [bool]$d.IsReadOnly
         Identity = if ($d.UniqueId) { [string]$d.UniqueId } else { [string]$d.SerialNumber } } | ConvertTo-Json -Compress
    }
    'read-partitions' {
      $old = @(Invoke-Observed 'Get-CimInstance Win32_DiskPartition' { Get-CimInstance Win32_DiskPartition -Filter "DiskIndex = $DiskNumber" -ErrorAction Stop })
      $items = @(Invoke-Observed 'Get-Partition' { Get-Partition -DiskNumber ([int]$DiskNumber) -ErrorAction Stop } | ForEach-Object {
        $p = $_
        $legacy = $old | Where-Object { [UInt64]$_.StartingOffset -eq [UInt64]$p.Offset } | Select-Object -First 1
        $letter = ([string]$p.DriveLetter).Trim([char]0, ' ')
        @{ DiskNumber = [int]$p.DiskNumber; Number = [int]$p.PartitionNumber; Offset = [UInt64]$p.Offset; Size = [UInt64]$p.Size
           Letter = if ($letter -match '^[A-Za-z]$') { $letter.ToUpperInvariant() } else { $null }
           FileSystem = ''; Label = ''; FreeBytes = [UInt64]0; GptType = [string]$p.GptType; MbrType = [int]$p.MbrType
           IsSystem = [bool]$p.IsSystem; IsBoot = [bool]$p.IsBoot; IsHidden = [bool]$p.IsHidden
           IsReadOnly = [bool]$p.IsReadOnly; IsOffline = [bool]$p.IsOffline; NoDefaultDriveLetter = [bool]$p.NoDefaultDriveLetter
           IsActive = [bool]$p.IsActive; IsOem = [bool]($p.Type -match 'OEM'); IsDirty = $false; IsEncrypted = $false
           SupportedMin = [UInt64]0; SupportedMax = [UInt64]0
           IsPrimary = [bool]($p.MbrType -notin @(5,15,133) -and ($null -eq $legacy -or $legacy.PrimaryPartition))
           IsPageFile = $false }
      })
      ConvertTo-Json -InputObject $items -Compress -Depth 5
    }
    'read-safety' {
      $p = Invoke-Observed 'Get-Partition' { Get-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop }
      $letter = ([string]$p.DriveLetter).Trim([char]0, ' ').ToUpperInvariant()
      if ($letter -notmatch '^[A-Z]$') { throw '分割區沒有磁碟代號' }
      $volume = Invoke-Observed 'Get-CimInstance Win32_Volume' { Get-CimInstance Win32_Volume -Filter "DriveLetter = '${letter}:'" -ErrorAction Stop } | Select-Object -First 1
      if ($null -eq $volume -or $null -eq $volume.DirtyBitSet) { throw "Win32_Volume 未回傳 ${letter}: 的 DirtyBitSet" }
      $dirty = [bool]$volume.DirtyBitSet
      $encrypted = $false
      if (-not $dirty) {
        try {
          $bit = Invoke-Observed 'Get-BitLockerVolume' { Get-BitLockerVolume -MountPoint "${letter}:" -ErrorAction Stop }
          $encrypted = [bool]($bit.VolumeStatus -notin @('FullyDecrypted', 0) -or $bit.ProtectionStatus -notin @('Off', 0) -or $bit.EncryptionPercentage -ne 0)
        } catch {
          $wmiBit = Invoke-Observed 'Get-CimInstance Win32_EncryptableVolume' { Get-CimInstance -Namespace 'Root\CIMV2\Security\MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume -Filter "DriveLetter = '${letter}:'" -ErrorAction Stop } | Select-Object -First 1
          if ($null -eq $wmiBit) { throw "BitLocker 狀態無法確認：${letter}:" }
          $encrypted = [bool]($wmiBit.ConversionStatus -ne 0 -or $wmiBit.ProtectionStatus -ne 0)
        }
      }
      if ($dirty -or $encrypted) {
        @{ IsDirty = $dirty; IsEncrypted = $encrypted; IsPageFile = $false } | ConvertTo-Json -Compress
      } else {
        $pageFiles = @(Invoke-Observed 'Get-CimInstance Win32_PageFileUsage' { Get-CimInstance Win32_PageFileUsage -ErrorAction Stop } | ForEach-Object { [string]$_.Name })
        $pageFiles += @(Invoke-Observed 'Get-CimInstance Win32_PageFileSetting' { Get-CimInstance Win32_PageFileSetting -ErrorAction Stop } | ForEach-Object { [string]$_.Name })
        @{ IsDirty = $dirty; IsEncrypted = $encrypted; IsPageFile = [bool](@($pageFiles | Where-Object { $_ -and $_.StartsWith("${letter}:\", [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) } | ConvertTo-Json -Compress
      }
    }
    'read-volume' {
      $p = Invoke-Observed 'Get-Partition' { Get-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop }
      $letter = ([string]$p.DriveLetter).Trim([char]0, ' ').ToUpperInvariant()
      $v = $null
      $isRecovery = ([string]$p.GptType).Trim('{}') -eq 'de94bba4-06d1-4d40-a16a-bfd50179d6ac' -or [int]$p.MbrType -eq 39
      try { $v = Invoke-Observed 'Get-Volume' { $p | Get-Volume -ErrorAction Stop } }
      catch { if ($isRecovery -or $letter -match '^[A-Z]$') { throw } }
      if ($null -eq $v -and ($isRecovery -or $letter -match '^[A-Z]$')) { throw 'Windows 未回傳分割區的卷資訊' }
      $otherWindows = if ($letter -match '^[A-Z]$') { Invoke-Observed 'Test-Path Windows' { Test-Path -LiteralPath "${letter}:\Windows\System32\config\SYSTEM" -PathType Leaf } } else { $false }
      @{ FileSystem = [string]$v.FileSystem; Label = [string]$v.FileSystemLabel; FreeBytes = [UInt64]$v.SizeRemaining; OtherWindows = [bool]$otherWindows } | ConvertTo-Json -Compress
    }
    'read-limits' {
      $limits = Invoke-Observed 'Get-PartitionSupportedSize' { Get-PartitionSupportedSize -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop }
      @{ SupportedMin = [UInt64]$limits.SizeMin; SupportedMax = [UInt64]$limits.SizeMax } | ConvertTo-Json -Compress
    }
    'read-letters' {
      $letters = @(Invoke-Observed 'Get-CimInstance Win32_Volume' { Get-CimInstance Win32_Volume -ErrorAction Stop } | ForEach-Object { ([string]$_.DriveLetter).Trim([char]0, ' ', ':') } | Where-Object { $_ -match '^[A-Za-z]$' } | ForEach-Object { $_.ToUpperInvariant() } | Sort-Object -Unique)
      ConvertTo-Json -InputObject $letters -Compress
    }
    'letter-free' {
      $assigned = @(Invoke-Observed 'Get-CimInstance Win32_Volume' { Get-CimInstance Win32_Volume -Filter "DriveLetter = '$($Value.ToUpperInvariant()):'" -ErrorAction Stop })
      ($assigned.Count -eq 0).ToString().ToLowerInvariant()
    }
    'resize' { Resize-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -Size ([UInt64]$Value) -Confirm:$false -ErrorAction Stop | Out-Null }
    'create' { $new = New-Partition -DiskNumber ([int]$DiskNumber) -Offset ([UInt64]$Value) -Size ([UInt64]$Extra) -ErrorAction Stop; [string][int]$new.PartitionNumber }
    'format' {
      $p = Get-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop
      Format-Volume -Partition $p -FileSystem $Value -Confirm:$false -ErrorAction Stop | Out-Null
    }
    'label' {
      $p = Get-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop
      $v = $p | Get-Volume -ErrorAction Stop
      Set-Volume -InputObject $v -NewFileSystemLabel $Value -ErrorAction Stop | Out-Null
    }
    'letter' { Add-PartitionAccessPath -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -AccessPath "$Value`:" -ErrorAction Stop | Out-Null }
    'delete' { & (Join-Path $PSScriptRoot 'DeleteService.ps1') -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) }
    'recovery-info' {
      $result = & reagentc.exe /info 2>&1 | Out-String
      if ($LASTEXITCODE -ne 0) { throw $result }
      $result.Trim()
    }
    'winre-size' {
      if ([string]::IsNullOrWhiteSpace($Value)) {
        $path = Join-Path $env:SystemRoot 'System32\Recovery\winre.wim'
        $item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if ($item.PSIsContainer) { throw 'winre.wim is missing' }
        [string][UInt64]$item.Length
      } else {
        $location = [regex]::Match($Value, 'harddisk([0-9]+)\\partition([0-9]+)', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if (-not $location.Success) { throw 'WinRE location cannot be mapped to a partition' }
        Invoke-TemporaryPartitionPath ([int]$location.Groups[1].Value) ([int]$location.Groups[2].Value) {
          param($root)
          $item = Get-Item -LiteralPath (Join-Path $root 'Recovery\WindowsRE\winre.wim') -Force -ErrorAction Stop
          if ($item.PSIsContainer) { throw 'winre.wim is missing' }
          [string][UInt64]$item.Length
        }
      }
    }
    'recovery-standard' {
      Invoke-TemporaryPartitionPath ([int]$DiskNumber) ([int]$PartitionNumber) {
        param($root)
        $allowedRoot = @('Recovery', 'System Volume Information', '$RECYCLE.BIN')
        $allowedImage = @('winre.wim', 'ReAgent.xml', 'boot.sdi', 'SrSettings.ini')
        $ok = @((Get-ChildItem -LiteralPath $root -Force -ErrorAction Stop | Where-Object { $_.Name -notin $allowedRoot })).Count -eq 0
        $folder = Join-Path $root 'Recovery'
        if ($ok) { $ok = (Test-Path -LiteralPath (Join-Path $folder 'WindowsRE') -PathType Container) }
        if ($ok) { $ok = @((Get-ChildItem -LiteralPath $folder -Force -ErrorAction Stop | Where-Object { $_.Name -ne 'WindowsRE' })).Count -eq 0 }
        if ($ok) { $ok = @((Get-ChildItem -LiteralPath (Join-Path $folder 'WindowsRE') -Force -ErrorAction Stop | Where-Object { $_.Name -notin $allowedImage -or $_.PSIsContainer -or ($_.Name -eq 'SrSettings.ini' -and $_.Length -ne 0) })).Count -eq 0 }
        $ok.ToString().ToLowerInvariant()
      }
    }
    'recovery-disable' {
      $result = & reagentc.exe /disable 2>&1 | Out-String
      if ($LASTEXITCODE -ne 0) { throw $result }
      $result.Trim()
    }
    'recovery-stage' {
      $staged = Join-Path $env:SystemRoot 'System32\Recovery\winre.wim'
      if (-not (Test-Path -LiteralPath $staged -PathType Leaf)) {
        $p = Get-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop
        if (([string]$p.GptType).Trim('{}') -ne 'de94bba4-06d1-4d40-a16a-bfd50179d6ac' -and [int]$p.MbrType -ne 39) { throw 'Image staging requires the original recovery partition' }
        Invoke-TemporaryPartitionPath ([int]$DiskNumber) ([int]$PartitionNumber) {
          param($root)
          $image = Join-Path $root 'Recovery\WindowsRE\winre.wim'
          $item = Get-Item -LiteralPath $image -Force -ErrorAction Stop
          if ($item.PSIsContainer -or $item.Length -eq 0) { throw 'Recovery image is empty' }
          $temporary = $staged + '.PartitionTW.tmp'
          try {
            Copy-Item -LiteralPath $image -Destination $temporary -Force -ErrorAction Stop
            Move-Item -LiteralPath $temporary -Destination $staged -Force -ErrorAction Stop
          } finally { Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue }
        }
      }
    }
    'recovery-enable' {
      $result = & reagentc.exe /enable 2>&1 | Out-String
      if ($LASTEXITCODE -ne 0) { throw $result }
      $result.Trim()
    }
    'recovery-delete' {
      $fields = $Value -split ':', 2
      if ($fields.Length -ne 2) { throw 'Expected recovery geometry is missing' }
      & (Join-Path $PSScriptRoot 'DeleteService.ps1') -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -RecoveryRebuild -ExpectedOffset ([UInt64]$fields[0]) -ExpectedSize ([UInt64]$fields[1]) -ExpectedIdentity $Extra
    }
    'recovery-create' {
      $new = New-Partition -DiskNumber ([int]$DiskNumber) -Offset ([UInt64]$Value) -Size ([UInt64]$Extra) -ErrorAction Stop
      [string][int]$new.PartitionNumber
    }
    'recovery-prepare' {
      $p = Get-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop
      if (([string]$p.DriveLetter).Trim([char]0, ' ') -match '^[A-Za-z]$' -or [UInt64]$p.Size -lt 1GB) { throw 'New recovery geometry is unsafe' }
      $v = $null
      try { $v = $p | Get-Volume -ErrorAction Stop } catch { }
      if ($null -ne $v -and $v.FileSystem -and $v.FileSystem -notin @('NTFS', 'RAW', 'Unknown')) { throw 'New recovery partition has a different file system' }
      if ($null -eq $v -or $v.FileSystem -ne 'NTFS') { Format-Volume -Partition $p -FileSystem NTFS -NewFileSystemLabel Recovery -Confirm:$false -ErrorAction Stop | Out-Null }
      elseif ($v.FileSystemLabel -ne 'Recovery') { Set-Volume -InputObject $v -NewFileSystemLabel Recovery -ErrorAction Stop | Out-Null }
      $d = Get-Disk -Number ([int]$DiskNumber) -ErrorAction Stop
      $scriptPath = [IO.Path]::GetTempFileName()
      try {
        $commands = if ($d.PartitionStyle -eq 'GPT') {
          @("select disk $DiskNumber", "select partition $PartitionNumber", 'set id=de94bba4-06d1-4d40-a16a-bfd50179d6ac override', 'gpt attributes=0x8000000000000001')
        } elseif ($d.PartitionStyle -eq 'MBR') {
          @("select disk $DiskNumber", "select partition $PartitionNumber", 'set id=27 override')
        } else { throw 'Unsupported partition style' }
        [IO.File]::WriteAllLines($scriptPath, $commands, [Text.Encoding]::ASCII)
        $output = & diskpart.exe /s $scriptPath 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0) { throw $output }
      } finally { Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue }
      $after = Get-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop
      if ($d.PartitionStyle -eq 'GPT') {
        if (([string]$after.GptType).Trim('{}') -ne 'de94bba4-06d1-4d40-a16a-bfd50179d6ac') { throw 'Recovery GPT type did not apply' }
        # Non-basic GPT partitions can return null NoDefaultDriveLetter. Verify the actual on-disk attributes.
        $detailPath = [IO.Path]::GetTempFileName()
        try {
          [IO.File]::WriteAllLines($detailPath, @("select disk $DiskNumber", "select partition $PartitionNumber", 'detail partition'), [Text.Encoding]::ASCII)
          $detail = & diskpart.exe /s $detailPath 2>&1 | Out-String
          if ($LASTEXITCODE -ne 0) { throw $detail }
          $attributes = [regex]::Match($detail, '^[^\r\n:：]*[:：]\s*0x([a-f0-9]{16})\s*$', [Text.RegularExpressions.RegexOptions]'Multiline,IgnoreCase')
          if (-not $attributes.Success -or $attributes.Groups[1].Value -ne '8000000000000001') { throw 'Recovery GPT attributes could not be verified' }
        } finally { Remove-Item -LiteralPath $detailPath -Force -ErrorAction SilentlyContinue }
      }
      if ($d.PartitionStyle -eq 'MBR' -and [int]$after.MbrType -ne 39) { throw 'Recovery MBR type did not apply' }
    }
    'recovery-register' {
      $p = Get-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop
      $isRecovery = ([string]$p.GptType).Trim('{}') -eq 'de94bba4-06d1-4d40-a16a-bfd50179d6ac' -or [int]$p.MbrType -eq 39
      if (-not $isRecovery -or ([string]$p.DriveLetter).Trim([char]0, ' ') -match '^[A-Za-z]$') { throw 'Recovery partition identity changed' }
      $staged = Join-Path $env:SystemRoot 'System32\Recovery\winre.wim'
      if (-not (Test-Path -LiteralPath $staged -PathType Leaf)) { throw 'Staged winre.wim is missing' }
      Invoke-TemporaryPartitionPath ([int]$DiskNumber) ([int]$PartitionNumber) {
        param($root)
        $folder = Join-Path $root 'Recovery\WindowsRE'
        New-Item -ItemType Directory -Path $folder -Force -ErrorAction Stop | Out-Null
        Copy-Item -LiteralPath $staged -Destination (Join-Path $folder 'winre.wim') -Force -ErrorAction Stop
        $result = & reagentc.exe /setreimage /path $folder 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0) { throw $result }
        $result.Trim()
      }
    }
    'scan' {
      $p = Get-Partition -DiskNumber ([int]$DiskNumber) -PartitionNumber ([int]$PartitionNumber) -ErrorAction Stop
      $v = $p | Get-Volume -ErrorAction Stop
      $result = [string]($v | Repair-Volume -Scan -ErrorAction Stop)
      if ($result.Trim() -notin @('NoErrorsFound','ErrorsFound','NeedsRepair','RepairNeeded','ScanNeeded','SpotFixNeeded','FullRepairNeeded')) { throw "Repair-Volume -Scan returned unknown status: $result" }
      @{ Disk = [int]$DiskNumber; Partition = [int]$PartitionNumber; Letter = if ($p.DriveLetter) { [string]$p.DriveLetter } else { $null }; HasErrors = [bool]($result.Trim() -ne 'NoErrorsFound'); Message = $result.Trim() } | ConvertTo-Json -Compress
    }
    'schedule' {
      $output = cmd.exe /c "echo Y|chkdsk $Value`: /f" 2>&1 | Out-String
      if ($LASTEXITCODE -gt 1) { throw $output }
      $output.Trim()
    }
    'repair' { Repair-Volume -DriveLetter $Value -OfflineScanAndFix -Confirm:$false -ErrorAction Stop | Out-String }
  }
}
try {
  [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
  [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
  if ($Action -eq 'worker') {
    Invoke-Observed 'Import-Module Storage' { Import-Module Storage -ErrorAction Stop } | Out-Null
    [Console]::Out.WriteLine('@@READY@@')
    [Console]::Out.Flush()
    while ($null -ne ($line = [Console]::In.ReadLine())) {
      if ([string]::IsNullOrWhiteSpace($line)) { continue }
      $parts = $line -split "`t", 6
      $id = $parts[0]
      $act = if ($parts.Length -gt 1) { $parts[1] } else { '' }
      $disk = if ($parts.Length -gt 2) { $parts[2] } else { '0' }
      $part = if ($parts.Length -gt 3) { $parts[3] } else { '0' }
      $val = if ($parts.Length -gt 4) { $parts[4] } else { '' }
      $ext = if ($parts.Length -gt 5) { $parts[5] } else { '' }
      try {
        $res = @(Invoke-BridgeAction -Action $act -DiskNumber $disk -PartitionNumber $part -Value $val -Extra $ext) -join "`n"
        [Console]::Out.WriteLine("@@BEGIN:$id@@")
        if (-not [string]::IsNullOrEmpty($res)) { [Console]::Out.WriteLine($res.Trim()) }
        [Console]::Out.WriteLine("@@END:$id`:OK@@")
        [Console]::Out.Flush()
      } catch {
        $err = ($_.Exception.Message -replace "[\r\n]+", " ").Trim()
        [Console]::Out.WriteLine("@@BEGIN:$id@@")
        [Console]::Out.WriteLine($err)
        [Console]::Out.WriteLine("@@END:$id`:ERR@@")
        [Console]::Out.Flush()
      }
    }
    exit 0
  }
  if ($Action -notin @('read-disks', 'read-letters')) { Invoke-Observed 'Import-Module Storage' { Import-Module Storage -ErrorAction Stop } | Out-Null }
  Invoke-BridgeAction -Action $Action -DiskNumber $DiskNumber -PartitionNumber $PartitionNumber -Value $Value -Extra $Extra
} catch {
  [Console]::Error.WriteLine($_.Exception.Message)
  exit 1
}
