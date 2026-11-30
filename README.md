# PartitionTW

PartitionTW is a Windows partition manager by keelungIT that can merge space into C: past the Windows Recovery partition. It offers Traditional Chinese and English interfaces. License: MIT. Copyright © 2026 keelungIT.

## Download

Download the **win-x64 portable zip** from [GitHub Releases](https://github.com/365freegotw-tech/partition-tw/releases), extract it, and run PartitionTW.App.exe as administrator. There is no installer. The [official website](https://keelungit.com/partition-tw/) has more information.

## Features

- Merge space into C: past a single standard Windows Recovery partition. After confirmation, PartitionTW temporarily disables WinRE, expands C:, recreates the Recovery partition to the right, and re-enables WinRE. C: data and its starting offset stay unchanged. If interrupted, reopen PartitionTW to resume the pending operation.
- Shrink an eligible NTFS partition to create an NTFS or exFAT partition, or create one in existing unallocated space. Choose the size, label, and available drive letter.
- Expand an eligible NTFS partition into unallocated space immediately to its right. The guided Recovery rebuild also supports eligible layouts with that partition between the target and free space.
- Delete or format an eligible data partition after explicit confirmation. Protected and current Windows partitions cannot be deleted or formatted.
- Preview the layout before proceeding. Confirm **I have backed up my data**; system drive operations also require typing the drive letter. Each write is read back before the next step.
- Run a read-only volume check after eligible operations. A result needing repair is shown in the selected language; repair requires a separate button press. Exportable operations.log retains the original Windows result for troubleshooting.

## Requirements and limits

Windows 10/11 x64 and administrator rights are required. Dynamic disks, Storage Spaces, RAID, active or unknown BitLocker status, dirty volumes, and resizing non-NTFS partitions are unsupported. PartitionTW does not move data partitions. The recovery rebuild requires a single standard WinRE partition belonging to the running Windows; OEM tools, multiple recovery partitions, missing winre.wim, and insufficient system-drive free space block that option. Keeping a data partition to the right while also merging space past it into C: requires moving that partition and is planned for the next version. It does not convert MBR to GPT or edit boot entries. EFI, MSR, system-reserved, hidden, and OEM partitions remain protected. Recovery partitions cannot be directly deleted or formatted; the guided rebuild is the sole exception. Connect laptops to AC power.

Deleting or formatting permanently erases the selected partition's data. Back up important files before any change. Consider checking drive health with the free [DiskCheck TW on Microsoft Store](https://apps.microsoft.com/detail/9mwcnh334443) or its [official site](https://keelungit.com/diskcheck-tw/). If a Recovery rebuild is interrupted, inspect the current Windows partition layout and reopen PartitionTW to resume the pending operation.

## Source and support

Source code: [github.com/365freegotw-tech/partition-tw](https://github.com/365freegotw-tech/partition-tw). Report problems through [GitHub Issues](https://github.com/365freegotw-tech/partition-tw/issues). See the [Traditional Chinese README](README.zh-TW.md).

To build from source, install the .NET 10 SDK and run dotnet test PartitionTW.slnx -c Release and bash build/publish.sh. The resulting portable zip includes the .NET runtime.
