param([int]$DiskNumber, [int]$PartitionNumber)
$ErrorActionPreference = 'Stop'
Remove-Partition -DiskNumber $DiskNumber -PartitionNumber $PartitionNumber -Confirm:$false -ErrorAction Stop | Out-Null
