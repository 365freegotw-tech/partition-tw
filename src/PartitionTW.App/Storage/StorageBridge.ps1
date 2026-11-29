param([ValidateSet('worker','read-disks','read-disk','read-partitions','read-safety','read-volume','read-limits','read-letters','letter-free','resize','create','format','label','letter','delete','scan','schedule','repair')][string]$Action,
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
      try { $v = Invoke-Observed 'Get-Volume' { $p | Get-Volume -ErrorAction Stop } }
      catch { if ($letter -match '^[A-Z]$') { throw } }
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
