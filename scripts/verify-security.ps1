# Read-only checks for a Windows x64 publish folder or extracted MSIX.
[CmdletBinding()]
param(
    [string]$PackageDir = (Join-Path $PSScriptRoot '../publish/PartitionTW'),
    [switch]$CheckAcl,
    [switch]$AfterOperation,
    [Alias('NegativeAclTest')][switch]$StandardAccount,
    [switch]$CheckInstalled,
    [switch]$CheckAppToken
)
$ErrorActionPreference = 'Stop'

if (-not ('PartitionTWReview' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class PartitionTWReview
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr FindResource(IntPtr file, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr LoadResource(IntPtr file, IntPtr resource);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern int SizeofResource(IntPtr file, IntPtr resource);
    [DllImport("kernel32.dll")]
    static extern IntPtr LockResource(IntPtr data);
    [DllImport("kernel32.dll")]
    static extern bool FreeLibrary(IntPtr file);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeWaitHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(SafeWaitHandle process, uint access, out SafeWaitHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(SafeWaitHandle token, int type, IntPtr data, int size, out int needed);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string file, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    public static string Manifest(string path)
    {
        // AS_DATAFILE | AS_IMAGE_RESOURCE maps resources without running the binary.
        IntPtr file = LoadLibraryEx(path, IntPtr.Zero, 0x22);
        if (file == IntPtr.Zero) throw new Win32Exception();
        try
        {
            IntPtr resource = FindResource(file, (IntPtr)1, (IntPtr)24);
            if (resource == IntPtr.Zero) throw new Win32Exception();
            IntPtr data = LockResource(LoadResource(file, resource));
            int size = SizeofResource(file, resource);
            if (data == IntPtr.Zero || size <= 0) throw new Win32Exception();
            byte[] bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, size);
            return Encoding.UTF8.GetString(bytes).Trim('\uFEFF', '\0');
        }
        finally { FreeLibrary(file); }
    }

    public static string IntegritySid(int pid)
    {
        using (SafeWaitHandle process = OpenProcess(0x1000, false, pid))
        {
            SafeWaitHandle token;
            if (!OpenProcessToken(process, 8, out token)) throw new Win32Exception();
            using (token)
            {
                int size;
                GetTokenInformation(token, 25, IntPtr.Zero, 0, out size);
                if (size <= 0) throw new Win32Exception();
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, 25, buffer, size, out size)) throw new Win32Exception();
                    return new System.Security.Principal.SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
    }

    public static int OpenOnly(string path, uint access, bool directory)
    {
        // OPEN_EXISTING, with OPEN_REPARSE_POINT. This never creates or writes an object.
        using (SafeFileHandle handle = CreateFile(path, access, 7, IntPtr.Zero, 3, directory ? 0x02200000u : 0x00200000u, IntPtr.Zero))
            return handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
    }
}
'@
}

$dir = (Resolve-Path -LiteralPath $PackageDir).ProviderPath
$manifestPath = Join-Path $dir 'AppxManifest.xml'
$workers = @(Get-Process -Name 'PartitionTW.Worker' -ErrorAction SilentlyContinue)
if ($workers.Count -gt 0) { throw 'A Worker is running. Repeat this verification after it exits.' }
Write-Host 'PASS: no Worker process is running.'

foreach ($exe in 'PartitionTW.App.exe', 'PartitionTW.Worker.exe') {
    $path = Join-Path $dir $exe
    [xml]$pe = [PartitionTWReview]::Manifest($path)
    $level = @($pe.SelectNodes("//*[local-name()='requestedExecutionLevel']"))
    $expected = 'asInvoker'
    if ($exe -eq 'PartitionTW.Worker.exe') { $expected = 'requireAdministrator' }
    if ($level.Count -ne 1 -or $level[0].level -cne $expected -or $level[0].uiAccess -cne 'false') {
        throw "Incorrect embedded execution level in $exe."
    }
    if ($exe -eq 'PartitionTW.Worker.exe' -and -not $pe.SelectSingleNode("//*[local-name()='assemblyIdentity' and @name='Microsoft.Windows.Common-Controls' and @version='6.0.0.0']")) {
        throw 'Missing Worker Common Controls v6 dependency.'
    }
    Write-Host "PASS: $exe -> $expected, uiAccess=false (embedded PE manifest)."
}
if (Get-ChildItem -LiteralPath $dir -Recurse -Force -File | Where-Object { $_.Extension -in '.ps1', '.pdb' }) {
    throw 'The payload contains a loose PowerShell script or debug symbol file.'
}
Write-Host 'PASS: no loose PowerShell scripts or PDB files.'

if (Test-Path -LiteralPath $manifestPath) {
    [xml]$msix = Get-Content -LiteralPath $manifestPath -Raw
    $apps = @($msix.Package.Applications.Application)
    $caps = @($msix.Package.Capabilities.ChildNodes | Where-Object { $_.NodeType -eq 'Element' })
    $capNames = ($caps | ForEach-Object { $_.GetAttribute('Name') } | Sort-Object) -join ','
    if ($apps.Count -ne 1 -or $apps[0].Id -cne 'PartitionTW' -or $apps[0].Executable -cne 'PartitionTW.App.exe' -or
        $apps[0].EntryPoint -cne 'Windows.FullTrustApplication' -or $capNames -cne 'allowElevation,runFullTrust' -or
        ($caps | Where-Object { $_.NamespaceURI -cne 'http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities' }) -or
        $msix.SelectSingleNode("//*[local-name()='Extensions' or local-name()='ExecutionAlias']")) {
        throw 'Unexpected application, capability, extension, or alias in the MSIX manifest.'
    }
    Write-Host 'PASS: one full-trust App entry, runFullTrust + allowElevation, and no extensions or execution alias.'
} else {
    if ($CheckInstalled) { throw 'The installed MSIX manifest is required.' }
    Write-Host 'SKIP: MSIX manifest absent (portable publish folder).'
}

if ($CheckInstalled) {
    $installed = Get-AppxPackage | Where-Object { $_.InstallLocation -and $_.InstallLocation.TrimEnd('\') -eq $dir.TrimEnd('\') }
    if (-not $installed -or $dir -notmatch '(?i)\\WindowsApps\\[^\\]+$') { throw 'This is not the current user''s WindowsApps package location.' }
    $systemOwners = 'S-1-5-18', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
    $parentAcl = Get-Acl -LiteralPath (Split-Path -Path $dir -Parent)
    if ($parentAcl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value -notin $systemOwners) {
        throw 'The WindowsApps directory owner must be SYSTEM or TrustedInstaller.'
    }
    $packageAcl = Get-Acl -LiteralPath $dir
    $raw = [System.Security.AccessControl.RawSecurityDescriptor]::new($packageAcl.Sddl)
    if ($raw.Owner.Value -notin $systemOwners) { throw 'The package directory owner must be SYSTEM or TrustedInstaller.' }
    if ($null -eq $raw.DiscretionaryAcl) { throw 'The package directory has a null or missing DACL.' }

    $userGroups = 'S-1-5-32-545', 'S-1-1-0', 'S-1-5-11'
    # GENERIC_WRITE, GENERIC_ALL, and specific write, delete, and security change rights.
    $writeMask = 0x40000000 -bor 0x10000000 -bor 0x000D0156
    foreach ($ace in $raw.DiscretionaryAcl) {
        if ($ace.AceQualifier -eq 'AccessAllowed' -and $ace.SecurityIdentifier.Value -in $userGroups -and
            ($ace.AccessMask -band $writeMask) -ne 0) {
            throw "The package directory DACL grants write-related rights to $($ace.SecurityIdentifier.Value)."
        }
    }
    Write-Host 'PASS: the App and Worker are siblings in the installed system-owned WindowsApps package, with no write-related grants to Users, Everyone, or Authenticated Users in the package DACL.'
}
if ($CheckAppToken) {
    $app = @(Get-Process -Name 'PartitionTW.App' -ErrorAction SilentlyContinue)
    if ($app.Count -ne 1 -or [PartitionTWReview]::IntegritySid($app[0].Id) -ne 'S-1-16-8192') { throw 'Expected one Medium-integrity App process.' }
    Write-Host 'PASS: the App is running at Medium integrity.'
}

$programData = [Environment]::GetFolderPath('CommonApplicationData')
$state = Join-Path $programData 'PartitionTWState'
$status = Join-Path $programData 'PartitionTWStatus'
$beacon = Join-Path $status 'status.json'
$diagnostics = Join-Path $state 'operations.log'

function Test-ExpectedAcl([string]$path, [bool]$directory, [bool]$publicRead) {
    $item = Get-Item -LiteralPath $path -Force
    if ($item.PSIsContainer -ne $directory -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected filesystem object at $path."
    }
    $acl = Get-Acl -LiteralPath $path
    $raw = [System.Security.AccessControl.RawSecurityDescriptor]::new($acl.Sddl)
    $flags = 0
    if ($directory) { $flags = 3 }
    $expected = @{ 'S-1-5-18' = 2032127; 'S-1-5-32-544' = 2032127 }
    if ($publicRead) { $expected['S-1-5-32-545'] = 1179785 }
    if ($raw.Owner.Value -notin 'S-1-5-32-544', 'S-1-5-18' -or -not $acl.AreAccessRulesProtected -or
        $null -eq $raw.DiscretionaryAcl -or $raw.DiscretionaryAcl.Count -ne $expected.Count) {
        throw "Unexpected owner or DACL on $path."
    }
    foreach ($ace in $raw.DiscretionaryAcl) {
        if ($ace.AceType -ne 'AccessAllowed' -or [int]$ace.AceFlags -ne $flags -or
            $ace.AccessMask -ne $expected[$ace.SecurityIdentifier.Value]) { throw "Unexpected ACE in $path." }
        $expected.Remove($ace.SecurityIdentifier.Value)
    }
    Write-Host "PASS: $path -> $($acl.Sddl)"
    & icacls.exe $path
    if ($LASTEXITCODE -ne 0) { throw "icacls failed for $path." }
}
if ($CheckAcl -or $AfterOperation) {
    Test-ExpectedAcl $state $true $false
    Test-ExpectedAcl $diagnostics $false $false
    Test-ExpectedAcl $status $true $true
    Test-ExpectedAcl $beacon $false $true
    $summaryLog = Join-Path $status 'operations-summary.log'
    if (Test-Path -LiteralPath $summaryLog) { Test-ExpectedAcl $summaryLog $false $true }
}
if ($StandardAccount) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $isAdminMember = @($identity.Groups | Where-Object { $_.Value -eq 'S-1-5-32-544' }).Count -ne 0
    if ($isAdminMember -or [PartitionTWReview]::IntegritySid($PID) -ne 'S-1-16-8192') {
        throw 'Sign in to a non-administrator local account and run from an ordinary PowerShell window.'
    }
    if ([PartitionTWReview]::OpenOnly($state, 1, $true) -ne 5 -or [PartitionTWReview]::OpenOnly($state, 2, $true) -ne 5 -or
        [PartitionTWReview]::OpenOnly($diagnostics, 1, $false) -ne 5 -or [PartitionTWReview]::OpenOnly($diagnostics, 2, $false) -ne 5 -or
        [PartitionTWReview]::OpenOnly($status, 2, $true) -ne 5 -or [PartitionTWReview]::OpenOnly($beacon, 2, $false) -ne 5) {
        throw 'Expected access denied for protected state and for write access to status.'
    }
    $sample = Get-Content -LiteralPath $beacon -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($sample.v -ne 1) { throw 'Expected a readable status summary.' }
    Write-Host 'PASS: non-administrator account can read status only. State read/write/list and status writes were denied.'
}
if ($AfterOperation) {
    $tree = @(Get-ChildItem -LiteralPath $state -Recurse -Force)
    $tree | ForEach-Object { Write-Host $_.FullName }
    $leftovers = @($tree | Where-Object {
        $_.Name -like 'pending-*' -or $_.Name -like 'move-*' -or $_.Name -like 'RecoveryMount-*' -or
        $_.Extension -in '.bin', '.new'
    })
    if ($leftovers.Count -gt 0) { throw 'Operation records, staged blocks, or temporary files remain.' }
    if ((Get-Content -LiteralPath $beacon -Raw -Encoding UTF8 | ConvertFrom-Json).pending) { throw 'Status still reports an unfinished operation.' }
    Write-Host 'PASS: no pending, move or temporary state remains.'
}
if (Get-Service -Name '*PartitionTW*' -ErrorAction SilentlyContinue) { throw 'Unexpected PartitionTW service.' }
if (Get-ScheduledTask -TaskName '*PartitionTW*' -ErrorAction SilentlyContinue) { throw 'Unexpected PartitionTW scheduled task.' }
foreach ($root in 'HKCU:', 'HKLM:') {
    foreach ($name in 'Run', 'RunOnce') {
        $key = Get-Item -LiteralPath "$root\Software\Microsoft\Windows\CurrentVersion\$name" -ErrorAction SilentlyContinue
        if ($key) {
            foreach ($entry in $key.GetValueNames()) {
                if ($entry -match 'PartitionTW' -or [string]$key.GetValue($entry) -match 'PartitionTW') { throw 'Unexpected PartitionTW startup entry.' }
            }
        }
    }
}
Write-Host 'PASS: no PartitionTW service, scheduled task, or Run/RunOnce entry was found.'
