# PartitionTW 0.4.0 security architecture

PartitionTW adjusts Windows partitions and can rebuild the standard Windows Recovery Environment (WinRE) partition. This document describes the privilege boundary, disk safeguards, interrupted-operation state, and checks a reviewer can reproduce.

## 1. Process and privilege boundary

```text
Start menu / portable App
    PartitionTW.App.exe  [asInvoker, uiAccess=false]
    Standard launch → Medium integrity, no UAC
    Disk map, preview, status summary, external links, session-log export
          |
          | User chooses an administrator action
          | ShellExecuteExW("runas") → Windows UAC consent or credentials
          | Versioned, validated operation intent on the command line
          v
    PartitionTW.Worker.exe  [requireAdministrator, uiAccess=false]
    High integrity → re-read and plan → independent confirmation → run → exit
          |
          └── Process exit code + one bounded JSON result on a local one-way pipe
```

The MSIX has one application entry, for the App. The Worker is an ordinary executable in the same package directory. The App passes its full sibling path to the shell. This uses the package installed under WindowsApps, where a standard user cannot replace its binaries. The Worker has no execution alias. The portable distribution also uses sibling executables. Its directory is protected only by the filesystem permissions of the extraction location.

A standard launch reads disk geometry and layout with a zero-access device handle and read-only IOCTLs, supplemented by local Windows storage queries. Full scan is explicit because it needs privileged checks such as BitLocker status and resize limits. The App caches the successful scan in memory for up to 10 minutes. A detected layout change or a write task invalidates it. The Worker independently checks live data even when a scan is cached. The App reads a separate status hint for unfinished work and opens the official website and DiskCheck TW links in the browser.

The Worker accepts exactly five named arguments. Its request is a versioned, base64url-encoded JSON object limited to 8 KiB. The tasks are `probe`, `execute`, `resume`, `abandon`, `retry-winre`, `repair`, and `schedule-chkdsk`. Requests describe intent and optional disk and partition anchors. There is no command string, script path, or caller-supplied snapshot. A global mutex serializes Worker tasks. The Worker starts only for the requested task and checks for a High-integrity administrator token.

The App owns the single-instance, local-only inbound pipe. Its protected DACL grants access to the current user's SID and built-in Administrators, including the account used for over-the-shoulder UAC. The Worker is a write-only client, checks the server PID, and connects with anonymous impersonation. The App checks the client's PID against the process started by the shell, bounds the result, and matches the protocol version, nonce and process exit code. A missing or invalid pipe response leaves the process exit code available. The pipe carries no commands. The Worker contains no networking, browser launch, server endpoint, service, or app startup registration. The separately confirmed system-volume repair can request a Windows disk check at the next boot.

## 2. Independent confirmation and protected partitions

For a new operation, the Worker re-reads disk identity, partition geometry and protection information, then recalculates the requested plan. Resume and abandon read the protected record and use the applicable runner's live-state checks. The Worker presents its own native `TaskDialogIndirect` confirmation for every task other than the read-only disk probe. For a new change it shows the operation, disk identity and affected partition geometry, along with resulting geometry and WinRE or move details as applicable. Resume shows the stored operation and stage. The dialog defaults to Cancel. Confirmation requires checking the backup box, two seconds of dialog lifetime and one second in the foreground. It times out after 15 minutes. Destructive actions use a stronger visual indicator. Windows User Interface Privilege Isolation (UIPI) restricts lower-integrity processes from driving this elevated dialog through window messages or synthetic input. UAC and the confirmation are distinct steps.

The two layers are the elevated C# planner and runners, and the PowerShell bridge guards immediately before supported cmdlet operations. Eligibility depends on operation and disk type. Normal changes are limited to eligible GPT basic data and supported MBR data partitions. EFI, Microsoft Reserved, system-reserved, OEM, hidden, offline and read-only entries are protected. Dynamic disks, Storage Spaces and RAID are unsupported. Checks include BitLocker or unknown protection status, dirty/unknown volume state, the boot/system volume, mounted volumes and restrictions for another Windows installation. Deleting or formatting the running Windows partition is blocked. Resizing eligible data requires NTFS and conservative geometry. The special WinRE path requires the running Windows installation's single standard recovery partition, verifies its contents and saves and verifies its image before removal. It rebuilds and registers WinRE separately from ordinary data operations.

## 3. Privileged API and operation inventory

| API or Windows tool | Purpose and scope |
| --- | --- |
| `CreateFileW`, `SetFilePointerEx`, `ReadFile`, `WriteFile`, `FlushFileBuffers` | Worker raw disk reads and writes for a planned GPT move, with per-block verification. The basic view opens a zero-access handle and calls only query IOCTLs. |
| `IOCTL_DISK_GET_DRIVE_LAYOUT_EX`, `IOCTL_DISK_GET_DRIVE_GEOMETRY_EX` | Read physical layout and disk geometry. |
| `IOCTL_DISK_SET_DRIVE_LAYOUT_EX` | Worker writes the verified GPT fence and the final start offset and restored attributes. |
| `FSCTL_LOCK_VOLUME`, `FSCTL_DISMOUNT_VOLUME` | Worker locks and dismounts a volume before a move. When it resumes a move whose partition is already fenced and has no drive letter, it opens `\\?\GLOBALROOT\Device\HarddiskN\PartitionM` by the live partition number. If that path does not match, it falls back to a `\\?\Volume{...}` path enumerated with `FindFirstVolumeW`/`FindNextVolumeW`. It locks and dismounts only a volume whose geometry matches. |
| `IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS` (`0x00560000`) | Before that lock, the Worker requires the volume to have exactly one extent on the expected disk, with the recorded start offset and size. |
| `FlushFileBuffers` on the staged `winre.wim` and the system volume | Before deleting the old recovery partition, the Worker flushes the staged image (when write access is granted) and then opens the online system volume (`\\.\C:`) with `GENERIC_WRITE`, shared read/write, without locking or dismounting it, and flushes it. Any flush failure stops before the deletion. |
| `Resize-Partition`, `New-Partition`, `Format-Volume`, `Set-Volume`, `Set-Partition`, `Remove-Partition` | Checked bridge actions for size, creation, formatting, label, drive letter, recovery type and deletion. The Worker does not directly issue `FSCTL_EXTEND_VOLUME` or `IOCTL_DISK_SET_PARTITION_INFO_EX`. |
| `reagentc.exe` | Read, disable, register or enable WinRE for the guarded recovery workflow. |
| `Repair-Volume`, `chkdsk.exe` | Read-only post-operation checking and separate, confirmed repair or boot-time check where appropriate. |
| `SetThreadExecutionState`, power status | Worker keeps the system awake and checks AC power at move chunk boundaries. |

The embedded PowerShell bridge accepts the following **28 actions**, with the argument whitelist enforced in both C# and PowerShell. Windows tools are resolved from the Windows system directory. The Worker verifies the embedded bridge scripts when materializing them in protected storage and owns the lifetime of the bridge process.

| Scope | Allowed actions |
| --- | --- |
| Disk and volume queries | `read-disks`, `read-disk`, `read-partitions`, `read-safety`, `read-volume`, `read-limits`, `read-letters`, `letter-free` |
| Standard data changes | `resize`, `create`, `format`, `label`, `letter`, `delete` |
| Recovery inspection | `recovery-info`, `winre-size`, `winre-hash`, `recovery-standard` |
| Recovery changes | `recovery-disable`, `recovery-stage`, `recovery-enable`, `recovery-delete`, `recovery-create`, `recovery-prepare`, `recovery-register` |
| Filesystem checks and repair | `scan`, `schedule`, `repair` |

## 4. Interruption and recovery

The tables describe 42 interruption scenarios. They include fault-injection points, nearby Windows-operation boundaries, and cases that require inspecting live state. For an interruption during a Windows storage call, the app can act only on what Windows reports after restarting. Checks can stop an operation and retain its record when the observed state is ambiguous.

### Create after shrinking an existing volume

| Point | State on disk | Next action |
| --- | --- | --- |
| Create 01 | Before saving shrink intent | No change and no resume record. |
| Create 02 | Shrink in progress | Check the original partition size against the intended size. Stop on unexpected geometry. A partially resized filesystem is outside the simulated guarantee. |
| Create 03 | Shrink committed before the next record save | Accept the expected new source size and free interval. Continue or restore. |
| Create 04 | Shrunk record saved | Continue to create, or restore the source size if the space is still free. |
| Create 05 | Creating record saved, creation in progress | Create if the expected gap is still empty. Adopt only an unambiguous new partition. |
| Create 06 | New RAW partition created before the next record save | Compare saved and current partition offsets and require exactly the expected new RAW, unlettered partition with unchanged neighbors. |
| Create 07 | Created record saved, formatting not started | Check geometry and format the new partition. |
| Create 08 | New-volume format in progress | Inspect filesystem and geometry. Retry only for the validated new partition when the expected filesystem is absent and the state permits. |
| Create 09 | Format finished, label update interrupted | Read back and set the intended label if needed. |
| Create 10 | Drive-letter assignment interrupted | Keep the expected letter if already set, assign it if free, or stop on conflict. |
| Create 11 | All changes finished before record cleanup | Verify size, position, filesystem, label and letter. Run the read-only scan and clear the record. |
| Create 12 | Creating directly in an existing free interval | A failure may leave a new partition without a shrink/resume record. Refresh and inspect it before attempting any further change. |

### Recovery rebuild

| Point | State on disk / in WinRE | Next action |
| --- | --- | --- |
| Recovery 01 | WinRE disabled | Resume staging the image, using the saved plan and observed location. |
| Recovery 02 | Image copy interrupted | Recopy if needed. Verify the staged image before removal can proceed. |
| Recovery 03 | Staged image present, old partition present | Recheck the standard-content guard plus image size and SHA-256, and flush the staged image and system volume to disk, before deleting. |
| Recovery 04 | Old partition just removed | Recognize the missing old partition at its recorded location and continue if geometry matches. |
| Recovery 05 | Windows partition expansion interrupted | Recognize the old or expected new geometry. Filesystem-only partial completion needs real-Windows verification. |
| Recovery 06 | New recovery partition creation interrupted | Reuse only the matching recovery position and size or create it if the verified layout permits. |
| Recovery 07 | Preparing the new recovery partition | Revalidate the partition, prepare its format and recovery type, and continue. |
| Recovery 08 | Copy/registration interrupted | Recheck the staged image hash, retry registration as needed and compare the new image with its expected hash. |
| Recovery 09 | WinRE enable fails | Retain the record when recovery cannot finish. Use **Retry enabling WinRE only** when appropriate. |
| Recovery 10 | Successfully enabled before record cleanup | Recheck the live WinRE location and disk layout, scan, and clear the record. |

### Merge and raw move

| Point | State on disk / in journal | Next action |
| --- | --- | --- |
| Move 01 | Before saving the merge plan | No move to resume. |
| Move 02 | WinRE disable, stage or delete step interrupted | Re-enter the recovery step, checking the image and whether the original partition remains. |
| Move 03 | Before applying GPT fence | Recheck the source and lock/dismount before fencing. |
| Move 04 | Fence applied, no data moved | Recognize the expected attributes. Continue or, when safe, abandon and remove the fence. |
| Move 05 | Reading source or staging interrupted | With no committed staged entry, read the source again. |
| Move 06 | Staging written, staged journal entry not committed | Overwrite the unreferenced staging file from the source. |
| Move 07 | Staged journal entry committed | Verify staged length and hash, then write the destination. |
| Move 08 | Destination partially written | Reapply the staged block, then read back and verify. Source bytes may already overlap the destination. |
| Move 09 | Destination written, read-back pending | Reapply the staged block safely and verify the destination. |
| Move 10 | Destination verification fails | Stop. Continue only when the staged block and completed regions pass validation. |
| Move 11 | Data verified, completion record not committed | Reapply and verify the recorded staged block. |
| Move 12 | Completion record committed | Verify completed destination blocks before resuming. Observe AC state at chunk boundaries and periodically recheck the active layout. |
| Move 13 | Copy complete, GPT offset still original | Validate the completed blocks and live geometry before the final layout write. |
| Move 14 | GPT update interrupted | Continue only if Windows presents a readable layout matching the expected old fenced state or the committed new state. |
| Move 15 | GPT offset committed, move artifacts remain | Recognize the committed offset and restored attributes, then clear staging and journal. |
| Move 16 | Original drive letter not restored | Check the live partition and restore the old letter if it is available. Stop on conflict. |
| Move 17 | Moves complete, recovery rebuild pending | Apply the recovery preparation, registration, verification and enable sequence. |
| Move 18 | WinRE rebuild/enable fails late | Preserve the record. Retry the interrupted step or select the independent WinRE enable action when applicable. |
| Move 19 | Final resize interrupted | Check the target's geometry. Continue from a recognized size or stop. |
| Move 20 | Final read-only scan reports issues | Keep an operation-complete record and offer confirmed repair or safe abandon. |

**G1 — Identifying an interrupted create.** The pending record captures existing offsets before partition creation on the shrink path. Resume adopts a newly seen partition only at the expected offset and size, with the expected RAW state and no drive letter.

**G2 — GPT fence during a move.** The Worker sets Hidden and NoDefaultDriveLetter before copying and verifies the result immediately. These attributes keep Windows from assigning a drive letter or mount point after an unexpected restart, so the half-moved partition does not appear in File Explorer or `mountvol`. They do not stop the Windows kernel from mounting NTFS on the hidden volume at boot. Windows refuses raw writes into a mounted volume. So before a resumed copy, the Worker locks and dismounts the hidden volume (§3), using the partition number from the current layout. Deleting the recovery partition can renumber partitions, so the number recorded at the start may no longer apply. If the lock or dismount fails, the Worker stops before writing to the disk and keeps the record. The lock is held through the remaining copy and the final layout change. That change sets the new start and restores the original attributes. On Windows 10 (10.0.19045), a forced VM power cut during a fenced move left the partition hidden on reboot, with no drive letter or usable access path. The Worker used the live partition number to lock and dismount the volume before resuming raw writes, and the move reached 100%. All 13 test files matched their pre-move SHA-256 digests.

**G3 — AC power, layout and sleep.** The Worker requests that Windows stay awake while working, checks AC between chunks, and periodically rechecks the active move's layout. Broader changes can be caught by later whole-layout checks. This does not make an operation atomic across an OS or hardware failure.

**G4 — WinRE image verification.** The Worker records the hash of `winre.wim`, checks the staged copy before deleting the old recovery slot and checks the copy on the new slot after registration. Legacy records without a hash use an available original image as a comparison source and can have only the earlier size check where the original is unavailable. If Windows cannot re-enable WinRE, preserve the image at the reported Windows recovery path and use the retry action or administrator recovery guidance. On a typical Windows installation the preserved staging image is `C:\Windows\System32\Recovery\winre.wim`. Keep that image. If the retry action fails, use `reagentc /enable` from an administrator command prompt and verify the result with `reagentc /info`. A late mismatch may occur after the old partition is already gone.

The staged copy is written through the Windows file cache, and the hash check can read it back from memory. So before the old partition is deleted, the Worker forces the staged image and the system volume to disk with `FlushFileBuffers` (§3); if that fails, it stops and re-enables WinRE on the intact old partition. The bridge also flushes the copy on the new partition before registering it. Before copying, the Worker checks the staged image's size and SHA-256 again. After the old partition is gone, a hash mismatch (staged copy or new copy) never re-enables WinRE, and **Retry enabling WinRE only** refuses as well: `reagentc /enable` would register the damaged image and delete the staged copy. The record is kept with the code `WINRE_HASH_MISMATCH`. On Windows 10 (10.0.19045), the pre-deletion flush completed successfully in about 2.4 seconds before an abrupt VM power cut later in the move. After resuming, the Worker expanded the Windows volume by 4 GiB and rebuilt and enabled WinRE on the new recovery partition. Read-only `chkdsk` found zero errors. Automated fault tests exercise the same-size image hash mismatch and the refusal to enable WinRE.

Safe abandon is limited to four cases checked by the Worker: the disk is definitively absent, no raw bytes have been written and any temporary fence can be removed safely, the new data partition was never created, or the merge completed and only the scan-issues record remains. A missing disk with ambiguous inventory or a damaged/unverified record requires a safe stop.

## 5. Staged data, ACLs and threat model

| Object | Creation SDDL |
| --- | --- |
| `%ProgramData%\PartitionTWState` | `O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)` |
| Protected files, including journals and staged blocks | `O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)` |
| `%ProgramData%\PartitionTWStatus` | `O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FR;;;BU)` |
| `status.json` and `operations-summary.log` | `O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)` (passed to `CreateFileW` for both atomic writes and appends; an existing administrator-only `operations-summary.log` is replaced once, atomically, with this descriptor) |

The Worker verifies owner and access control and rejects redirected objects and multiply linked files before using protected state. Windows can permit a trusted SYSTEM owner as well as the Administrators group owner. The status summary carries operation kind, stage, disk number, step, time and a bounded failure indicator. It contains no raw blocks, hashes, file paths or full resume records. A missing or invalid status hint does not authorize anything. The Worker always reads the protected records itself.

The Worker validates strict schemas and ranges, verifies a SHA-256 envelope over the stored JSON payload, and checks the live disk against the record. Protected 0.3.2 records can be read and rewritten in version 2 after validation. The older 0.3.1 migration path has been removed. A move stages one block at a time, flushes it before committing its journal entry, writes and flushes the destination, then reads it back. A move uses a fixed staging file, overwriting it in place and zero-filling it before deletion on successful cleanup or safe abandon. The Worker moves untrusted state directories aside without using their contents.

This protects against ordinary standard-account reads and writes of protected state and helps identify partial writes or corruption. A standard user can request elevation through Windows, and the elevated Worker still requires its own validation and confirmation. Administrators, SYSTEM, a compromised kernel, and a tampered portable extraction directory are outside this boundary. SHA-256 here detects corruption or unauthorized changes by parties unable to rewrite protected state. An administrator can change both payload and digest. Logical zero-fill cannot guarantee physical erasure on SSDs, storage remapping, snapshots, backups, or VSS.

## 6. Reproduce the checks

1. On Windows 10 or 11 x64, install the MSIX or extract the portable archive. Open the App normally. Task Manager should show **Elevated: No** and a basic disk map without a UAC prompt.
2. Choose **Full scan (administrator)**. Approve UAC for the Worker, check that the App receives the scan, and confirm the Worker exits and the App stays Medium. Test cancelling UAC and, when available, a true standard login with separate administrator credentials.
3. With a disposable disk, preview an eligible operation. Start it and check the Worker's independent confirmation. Cancel first and verify the layout is unchanged. Repeat with your test backup and confirm the operation to check its result. Use a disposable environment for interrupted-operation testing.
4. In Windows PowerShell, run the verification script from the source checkout against the published or unpacked payload. The package checks read the actual PE process manifests.

   ```powershell
   .\scripts\verify-security.ps1 -PackageDir .\publish\PartitionTW
   .\scripts\verify-security.ps1 -PackageDir .\publish\msix-stage -CheckAcl -CheckAppToken
   .\scripts\verify-security.ps1 -PackageDir .\publish\msix-stage -AfterOperation
   ```

   Use `-CheckAcl` in an administrator session after the first full scan. Use `-AfterOperation` after a completed test to check cleanup. Use `-StandardAccount` in a separate, interactive non-administrator login after the administrator run has created the two state areas. For that test, place a copy of the published payload and script in a directory the standard account can access. The test opens existing objects with requested access and never writes to them. Use `-CheckInstalled` from an account able to inspect the registered WindowsApps directory together with `-PackageDir` set to that installation path. The script also checks for a leftover Worker process and common persistence entries.
5. Run the cross-platform suite with `dotnet test tests/PartitionTW.Tests/PartitionTW.Tests.csproj`. On an elevated Windows test host run `dotnet test tests/PartitionTW.Windows.Tests/PartitionTW.Windows.Tests.csproj` for NTFS checks. The build and MSIX workflows run the suite, record TRX output, exercise the static boundaries, and verify the merged Windows executables. The MSIX workflow checks the generated package manifest before packing when Store identity variables are configured. [GitHub Actions build runs](https://github.com/365freegotw-tech/partition-tw/actions/workflows/build.yml), [MSIX runs](https://github.com/365freegotw-tech/partition-tw/actions/workflows/msix.yml).

| Automated evidence | Scenario families |
| --- | --- |
| Cross-platform unit suite | 905 passed, 0 failed, 0 skipped. |
| Windows NTFS fixtures and PowerShell 5.1 storage guards | 11 NTFS tests and 78 PowerShell tests passed on Windows 10 (10.0.19045). |
| `RunnerTests.Faults` | Shrink record/save, recovery after new partition creation, format/label/letter interruption, restoring source space. |
| `RecoveryRebuildTests.Faults`, `RecoveryRebuildTests.WinReDurability` | Recovery plan, disable/stage/delete, expand/create/prepare/register/enable, mismatched WinRE image. Flush before deletion and a flush failure; a staged image corrupted after deletion is never copied or enabled. |
| `MergeRunnerTests.Faults` | Fence, pending merge, commit and letter boundaries, AC, layout drift, WinRE and abandon checks. Includes resuming a fenced, renumbered hidden volume: it must be locked by its live number before raw writes, and a failed lock leaves the disk unchanged. |
| `MergeRunnerTests.WinReDurability` | Order disable → staged hash → flush → delete; a flush failure keeps the old partition and re-enables WinRE; a staged or copied image that no longer matches is never enabled, including by the retry action. |
| `MoveEngineFaultTests` | Stage and journal order, partial raw writes, verification, completed progress, zero-fill. |
| `StateEnvelopeTests`, `StatusBeaconTests`, `WorkerProtocolTests`, `AppStaticBoundaryTests`, `WorkerStaticTests` | Malformed/tampered state, status isolation, intent validation and static boundaries. |

The interruption matrix includes several in-progress Windows cmdlet states that fault injection outside the cmdlet cannot reproduce. The following results come from Windows sessions running the same test-signed release-build MSIX on both Windows versions.

| Installed MSIX evidence | Observed result |
| --- | --- |
| Windows 10 (10.0.19045), launch and elevation | The App opened at Medium integrity without UAC. An interactive non-administrator local account supplied separate administrator credentials through over-the-shoulder (OTS) UAC. The Worker ran at High integrity. All 16 lower-integrity input vectors tested against the native confirmation were blocked, and confirmation became available after about two seconds. |
| Windows 10 (10.0.19045), forced VM power cut | The pre-deletion flush completed in about 2.4 seconds. Following reboot, the GPT fence kept the volume hidden. The Worker resumed to 100% after `FSCTL_LOCK_VOLUME` and `FSCTL_DISMOUNT_VOLUME`. All 13 test-file SHA-256 digests matched. The Windows volume expanded, WinRE was enabled on the new recovery partition, and read-only `chkdsk` found zero errors. |
| Windows 11 (10.0.26300), launch and cross-WinRE merge | The App opened at Medium integrity with zero UAC prompts. Task Manager showed Elevated: No for the App and Yes for the Worker. The merge expanded the Windows volume, rebuilt WinRE, and passed read-only `chkdsk`. |
| Windows 10 and Windows 11, post-operation verification | All `verify-security.ps1 -AfterOperation` checks passed, including ACLs for both `PartitionTWState` and `PartitionTWStatus`, the `operations-summary.log` SDDL, staged-file cleanup, and Worker exit. |

## 7. Privacy and version history

PartitionTW has no telemetry. Diagnostic records stay local. Opening a website is user-initiated in the App. The App can export its session log and the recent action/outcome summary to a user-selected destination. Detailed Worker diagnostics stay in the protected state directory. [Privacy policy](https://keelungit.com/partition-tw/privacy/).

Version 0.3.2 protected resume and staging data in a restricted directory. Version 0.4.0 separates the interface from elevated execution, adds independent confirmation and a Users-readable status hint, and strengthens interruption checkpoints, data verification and staged-file cleanup.
