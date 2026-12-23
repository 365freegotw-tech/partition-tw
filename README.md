# PartitionTW

Official website: [keelungit.com/partition-tw](https://keelungit.com/partition-tw/) (guide, download, FAQ)

PartitionTW is a Windows partition manager by keelungIT. It offers Traditional Chinese and English interfaces. License: MIT. Copyright © 2026 keelungIT.

Current version: **v0.4.0**.

The disk map opens under your current account without a UAC prompt. Choose **Full scan (administrator)** before planning changes. Applying a change starts a separate administrator Worker that rechecks the disk and asks for confirmation. The Worker exits when the task ends.

The Worker protects resume records and staged blocks in `%ProgramData%\PartitionTWState`. The App reads only the separate Users-readable status summary. This release adds integrity checks on resume records, safer restart checkpoints for shrink-and-create and GPT moves, AC power checks between chunks, and SHA-256 verification of the WinRE image. Eligible protected 0.3.2 records can be imported. The old 0.3.1 migration path has been removed. [Security architecture and verification](docs/SECURITY-ARCHITECTURE.md).

## Download

Download the **win-x64 portable zip** from [GitHub Releases](https://github.com/365freegotw-tech/partition-tw/releases), extract it, and open `PartitionTW.App.exe` normally from the extracted folder. There is no installer. The [official website](https://keelungit.com/partition-tw/) has more information.

## Features

- Shrink an eligible NTFS partition to create an NTFS or exFAT partition, or create one in existing unallocated space. Choose the size, label, and available drive letter.
- Expand an eligible NTFS partition into unallocated space immediately to its right. When a single standard Windows Recovery partition sits between the target and free space, a guided rebuild can temporarily disable WinRE, recreate its partition at the end of that free interval, and then re-enable WinRE. Resizing keeps the target partition's starting Offset unchanged.
- To keep D and add the space left by E to C, delete E, open **Merge unallocated space**, choose C and check E’s unallocated area. The app moves D to the right without changing its size or files, rebuilds the standard Windows Recovery partition when needed, and expands C. You can select multiple unallocated areas. After an interruption, reopen the App and choose **Check and continue (administrator)**. If no banner appears after upgrading from 0.3.2, run a full scan to check for an existing record. The Worker also offers safe abandon and a separate WinRE enable retry when applicable.
- Delete or format an eligible data partition after explicit confirmation. Protected and current Windows partitions cannot be deleted or formatted.
- Preview the layout before proceeding. Check **I have backed up my data** and review the target and effect in the confirmation dialog. Each write is read back before the next step.
- Run a read-only volume check after eligible operations. A result needing repair is shown in the selected language; repair requires a separate button press. The exportable session log includes scan results for troubleshooting. Detailed Worker diagnostics are stored in the protected directory.

## Requirements and limits

Windows 10/11 x64 is required. Administrator consent or credentials are required for the full scan and changes. Dynamic disks, Storage Spaces, RAID, active or unknown BitLocker status, dirty volumes, and resizing non-NTFS partitions are unsupported. The move workflow supports GPT only; MBR remains available for the existing resize operations. The recovery rebuild requires a single standard WinRE partition belonging to the running Windows; OEM tools, multiple recovery partitions, missing winre.wim, and insufficient system-drive free space block that option. It does not convert MBR to GPT or edit boot entries. EFI, MSR, system-reserved, hidden, and OEM partitions remain protected. Recovery partitions cannot be directly deleted or formatted; the guided rebuild is the sole exception. Connect laptops to AC power.

Deleting or formatting permanently erases the selected partition's data. Back up important files before any change. Consider checking drive health with the free [DiskCheck TW on Microsoft Store](https://apps.microsoft.com/detail/9mwcnh334443) or its [official site](https://keelungit.com/diskcheck-tw/). If an operation is interrupted, inspect the current Windows partition layout before trying again.

## Source and support

Source code: [github.com/365freegotw-tech/partition-tw](https://github.com/365freegotw-tech/partition-tw). Report problems through [GitHub Issues](https://github.com/365freegotw-tech/partition-tw/issues). See the [Traditional Chinese README](README.zh-TW.md).

To build from source, install the .NET 10 SDK and run `dotnet test tests/PartitionTW.Tests/PartitionTW.Tests.csproj -c Release` and `bash build/publish.sh`. The resulting portable zip includes the .NET runtime.
