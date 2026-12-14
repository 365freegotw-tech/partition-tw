function Test-StandardRecoveryTree([string]$Root) {
  # ReAgentC on Windows 10 can remove WindowsRE (or all of Recovery) after
  # moving winre.wim to Windows. Missing directories are allowed ONLY when
  # /info confirms Disabled and the staged image is a nonempty regular file.
  # Enumeration failures, reparse points and unexpected files fail closed.
  function Test-StagedDisabledImage {
    $info = & (Get-SystemTool 'reagentc.exe') /info 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -or $info -notmatch 'Windows\s*RE\s*(status|狀態|状态)\s*[:：]\s*(Disabled|已停用|已禁用|停用|禁用)') { return $false }
    $image = Get-Item -LiteralPath (Join-Path $script:SystemDirectory 'Recovery\winre.wim') -Force -ErrorAction Stop
    return (-not $image.PSIsContainer -and $image.Length -gt 0 -and -not ($image.Attributes -band [IO.FileAttributes]::ReparsePoint))
  }
  $items = @(Get-ChildItem -LiteralPath $Root -Force -ErrorAction Stop)
  if (@($items | Where-Object { $_.Name -notin @('Recovery', 'System Volume Information', '$RECYCLE.BIN') -or -not $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) }).Count -gt 0) { return $false }
  $folder = $items | Where-Object Name -eq 'Recovery'
  if ($null -eq $folder) { return (Test-StagedDisabledImage) }
  $children = @(Get-ChildItem -LiteralPath $folder.FullName -Force -ErrorAction Stop)
  if (@($children | Where-Object { $_.Name -ne 'WindowsRE' -or -not $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) }).Count -gt 0) { return $false }
  $windowsRE = $children | Where-Object Name -eq 'WindowsRE'
  if ($null -eq $windowsRE) { return (Test-StagedDisabledImage) }
  return @((Get-ChildItem -LiteralPath $windowsRE.FullName -Force -ErrorAction Stop | Where-Object {
    $_.Name -notin @('winre.wim', 'ReAgent.xml', 'boot.sdi', 'SrSettings.ini') -or $_.PSIsContainer -or
    ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or ($_.Name -eq 'SrSettings.ini' -and $_.Length -ne 0)
  })).Count -eq 0
}

function Set-RecoveryPartitionMetadata([int]$Disk, [int]$Partition, [UInt64]$Offset, [UInt64]$Size) {
  if (-not ('PartitionTW.RecoveryMetadata' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace PartitionTW {
  public static class RecoveryMetadata {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
    static byte[] Read(SafeFileHandle h) {
      var bytes = new byte[144]; int returned;
      if (!DeviceIoControl(h, 0x70048, null, 0, bytes, bytes.Length, out returned, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
      if (returned < 144) throw new IOException("Partition information is incomplete");
      return bytes;
    }
    public static void Apply(int disk, int partition, ulong offset, ulong size) {
      if (disk < 0 || partition < 1 || size < 1073741824) throw new IOException("Unsafe recovery geometry");
      using (var h = CreateFile(@"\\?\GLOBALROOT\Device\Harddisk"+disk+@"\Partition"+partition, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
        if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var before = Read(h);
        int style = BitConverter.ToInt32(before, 0);
        if (BitConverter.ToUInt64(before,8) != offset || BitConverter.ToUInt64(before,16) != size || BitConverter.ToInt32(before,24) != partition)
          throw new IOException("Recovery partition identity changed");
        var settings = new byte[120]; Array.Copy(before, 0, settings, 0, 4);
        if (style == 1) {
          var type = new Guid(new ArraySegment<byte>(before,32,16).ToArray());
          if (type != new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7") && type != new Guid("de94bba4-06d1-4d40-a16a-bfd50179d6ac")) throw new IOException("Unexpected GPT type");
          Array.Copy(before,32,settings,8,112); // Preserve GUID and name.
          new Guid("de94bba4-06d1-4d40-a16a-bfd50179d6ac").ToByteArray().CopyTo(settings,8);
          BitConverter.GetBytes(0x8000000000000001UL).CopyTo(settings,40);
        } else if (style == 0) {
          if (before[32] != 7 && before[32] != 39) throw new IOException("Unexpected MBR type");
          settings[8] = 39;
        } else throw new IOException("Unsupported partition style");
        int ignored;
        if (!DeviceIoControl(h, 0x7C04C, settings, settings.Length, null, 0, out ignored, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var after = Read(h);
        for (int i=0; i<before.Length; i++) {
          // RewritePartition/IsServicePartition are Windows-owned flags.
          if (i==28 || i==29 || (style==1 && (i>=32 && i<48 || i>=64 && i<72)) || (style==0 && (i==32 || i==34))) continue;
          if (before[i]!=after[i]) throw new IOException("Partition metadata readback mismatch");
        }
        if (style==1) {
          for (int i=0;i<112;i++) if (after[32+i]!=settings[8+i]) throw new IOException("GPT metadata did not apply");
        } else if (after[32]!=39) throw new IOException("MBR type did not apply");
      }
    }
  }
}
'@
  }
  [PartitionTW.RecoveryMetadata]::Apply($Disk, $Partition, $Offset, $Size)
}
