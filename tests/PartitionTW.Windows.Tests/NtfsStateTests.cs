using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using PartitionTW.Core;

namespace PartitionTW.Windows.Tests;

// Runs against real NTFS under %ProgramData%. Requires an elevated (administrator) process,
// which is also how the application runs.
[SupportedOSPlatform("windows")]
public sealed class NtfsStateTests : IDisposable
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private readonly string parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PartitionTW-NtfsTest-" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(parent, "state");

    public NtfsStateTests()
    {
        Assert.True(OperatingSystem.IsWindows(), "These tests require Windows.");
        using var identity = WindowsIdentity.GetCurrent();
        Assert.True(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), "Run these tests from an elevated prompt.");
        Directory.CreateDirectory(parent);
    }

    public void Dispose()
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
            if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(entry);
        try { Directory.Delete(parent, true); } catch (IOException) { }
    }

    private SecureStateDirectory Area(List<string>? notices = null) => new(new WindowsStateFileSystem(), Root, notices is null ? null : notices.Add);

    private static void AssertAdminOnly(FileSystemSecurity security, bool directory)
    {
        Assert.Contains(security.GetOwner(typeof(SecurityIdentifier)), new IdentityReference[] { Administrators, LocalSystem });
        // Directories and the files created inside them both carry a protected DACL (D:P).
        Assert.True(security.AreAccessRulesProtected, directory ? "Inheritance must be disabled." : "File DACL must be protected.");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        Assert.NotEmpty(rules);
        Assert.All(rules, rule => Assert.True(rule.AccessControlType == AccessControlType.Deny ||
            rule.IdentityReference.Equals(Administrators) || rule.IdentityReference.Equals(LocalSystem), rule.IdentityReference.Value));
    }

    [Fact] public void StateDirectoryAndFilesGrantOnlyAdministratorsAndSystem()
    {
        var area = Area();
        area.Write("pending-merge.json", "{}"u8);
        area.Child("move-0").Write("move-stage.bin", new byte[4096]);
        area.Append("operations.log", "line"u8);
        AssertAdminOnly(new DirectoryInfo(Root).GetAccessControl(), true);
        AssertAdminOnly(new DirectoryInfo(Path.Combine(Root, "move-0")).GetAccessControl(), true);
        foreach (var file in new[] { "pending-merge.json", Path.Combine("move-0", "move-stage.bin"), "operations.log" })
            AssertAdminOnly(new FileInfo(Path.Combine(Root, file)).GetAccessControl(), false);
        Assert.False(File.Exists(Path.Combine(Root, "pending-merge.json.new")));
        Assert.Equal("{}"u8.ToArray(), area.Read("pending-merge.json"));
        Assert.Null(StateAclPolicy.Check(new WindowsStateFileSystem().Inspect(Root)!, true));
        // Regression for the BY_HANDLE_FILE_INFORMATION layout: a fresh file has exactly one link,
        // and a second overwrite of the same file must succeed.
        var inspected = new WindowsStateFileSystem().Inspect(Path.Combine(Root, "pending-merge.json"))!;
        Assert.Equal(1u, inspected.LinkCount);
        Assert.StartsWith("O:BAG:SYD:P", inspected.Sddl, StringComparison.Ordinal);
        Assert.Null(StateAclPolicy.Check(inspected, false));
        area.Write("pending-merge.json", "{\"second\":true}"u8);
        Assert.Equal("{\"second\":true}"u8.ToArray(), area.Read("pending-merge.json"));
        area.Append("operations.log", "line2"u8);
        Assert.Equal(1u, new WindowsStateFileSystem().Inspect(Path.Combine(Root, "operations.log"))!.LinkCount);
    }

    [Fact] public void StateOverwriteAndDeleteRecoverWhenNtfsStopsDenyingDeleteSharing()
    {
        const string name = "move-journal.json";
        var path = Path.Combine(Root, name);
        var delays = new List<int>();
        FileStream? blocker = null;
        var fs = new WindowsStateFileSystem(delay =>
        {
            delays.Add(delay);
            Thread.Sleep(50);
            blocker?.Dispose();
        });
        var area = new SecureStateDirectory(fs, Root);
        area.Write(name, "{}"u8);

        // Omit FileShare.Delete so the first atomic replacement really fails on NTFS.
        using (blocker = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            area.Write(name, "{\"step\":1}"u8);
        Assert.Equal([10], delays);
        Assert.Equal("{\"step\":1}"u8.ToArray(), area.Read(name));
        Assert.False(File.Exists(path + ".new"));
        var inspected = fs.Inspect(path)!;
        Assert.Equal(1u, inspected.LinkCount);
        Assert.Null(StateAclPolicy.Check(inspected, false));
        AssertAdminOnly(new FileInfo(path).GetAccessControl(), false);

        delays.Clear();
        using (blocker = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            area.Delete(name);
        Assert.Equal([10], delays);
        Assert.Null(area.Read(name));
    }

    [Fact] public void DirectoryPreCreatedWithUserAccessIsMovedAsideAndRecreated()
    {
        Directory.CreateDirectory(Root);
        var security = new DirectoryInfo(Root).GetAccessControl();
        security.AddAccessRule(new(Users, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Root).SetAccessControl(security);
        File.WriteAllText(Path.Combine(Root, "pending-merge.json"), "{\"planted\":true}");
        var notices = new List<string>();
        Assert.Null(Area(notices).Read("pending-merge.json"));
        Assert.Single(notices);
        Assert.Single(Directory.GetDirectories(parent, "state.untrusted-*"));
        AssertAdminOnly(new DirectoryInfo(Root).GetAccessControl(), true);
    }

    [Fact] public void SymbolicLinkAndJunctionRootsAreNeverFollowed()
    {
        var target = Path.Combine(parent, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "pending-merge.json"), "{\"planted\":true}");
        Directory.CreateSymbolicLink(Root, target);
        Assert.Null(Area([]).Read("pending-merge.json"));
        Assert.False(new DirectoryInfo(Root).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.True(File.Exists(Path.Combine(target, "pending-merge.json")));

        var second = Path.Combine(parent, "junction-state");
        Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c", "mklink", "/J", second, target);
        Assert.True(new DirectoryInfo(second).Attributes.HasFlag(FileAttributes.ReparsePoint));
        var area = new SecureStateDirectory(new WindowsStateFileSystem(), second, _ => { });
        Assert.Null(area.Read("pending-merge.json"));
        Assert.False(new DirectoryInfo(second).Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    [Fact] public void FileSymbolicLinksAndHardLinksInsideTheStateAreaAreRejected()
    {
        var area = Area();
        area.EnsureReady();
        var outside = Path.Combine(parent, "outside.json");
        File.WriteAllText(outside, "{}");
        File.CreateSymbolicLink(Path.Combine(Root, "pending-create.json"), outside);
        Assert.Throws<StateSecurityException>(() => area.Read("pending-create.json"));
        Assert.Throws<StateSecurityException>(() => area.Write("pending-create.json", "{}"u8));
        Assert.True(CreateHardLinkW(Path.Combine(Root, "pending-recovery.json"), outside, IntPtr.Zero));
        Assert.Throws<StateSecurityException>(() => area.Read("pending-recovery.json"));
    }

    [Fact] public void InterruptedMoveResumesFromProtectedStage()
    {
        var area = Area().Child("move-0");
        var image = Path.Combine(parent, "disk.bin");
        var original = new byte[6 * (int)PartitionRules.MiB];
        Random.Shared.NextBytes(original);
        File.WriteAllBytes(image, original);
        var engine = new MoveEngine(area);
        using (var disk = new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<OperationCanceledException>(() => engine.CopyRight(disk, "disk-1", PartitionRules.MiB, 2 * PartitionRules.MiB, 3 * PartitionRules.MiB, (int)PartitionRules.MiB,
                (done, _) => { if (done >= PartitionRules.MiB) throw new OperationCanceledException(); }));
        AssertAdminOnly(new FileInfo(Path.Combine(Root, "move-0", "move-journal.json")).GetAccessControl(), false);
        using (var disk = new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            engine.CopyRight(disk, "disk-1", PartitionRules.MiB, 2 * PartitionRules.MiB, 3 * PartitionRules.MiB, (int)PartitionRules.MiB);
        engine.Clear();
        Assert.Equal(original.AsSpan((int)PartitionRules.MiB, 3 * (int)PartitionRules.MiB).ToArray(), File.ReadAllBytes(image).AsSpan(2 * (int)PartitionRules.MiB, 3 * (int)PartitionRules.MiB).ToArray());
        Assert.Empty(Directory.GetFiles(Path.Combine(Root, "move-0")));
    }

    [Fact] public void StageFileIsRewrittenInPlaceThenZeroedAndDeleted()
    {
        var area = Area().Child("move-0");
        var path = Path.Combine(Root, "move-0", "move-stage.bin");
        area.OverwriteInPlace("move-stage.bin", Enumerable.Repeat((byte)0xAB, 8192).ToArray());
        var first = new FileInfo(path).CreationTimeUtc;
        AssertAdminOnly(new FileInfo(path).GetAccessControl(), false);
        area.OverwriteInPlace("move-stage.bin", Enumerable.Repeat((byte)0xCD, 4096).ToArray());
        Assert.Equal(4096, new FileInfo(path).Length);
        Assert.Equal(first, new FileInfo(path).CreationTimeUtc); // same file object, not a replacement
        Assert.All(area.Read("move-stage.bin")!, b => Assert.Equal(0xCD, b));
        Assert.Equal(1u, new WindowsStateFileSystem().Inspect(path)!.LinkCount);
        area.ZeroAndDelete("move-stage.bin");
        Assert.False(File.Exists(path));
        area.ZeroAndDelete("move-stage.bin"); // missing file is ignored
    }

    [Fact] public void EmptyMoveDirectoryIsRemovedButNonEmptyIsKept()
    {
        var root = Area();
        root.Child("move-0").Write("move-journal.json", "{}"u8);
        Assert.False(root.DeleteEmptyDirectory("move-0"));
        Assert.True(Directory.Exists(Path.Combine(Root, "move-0")));
        root.Child("move-0").Delete("move-journal.json");
        Assert.True(root.DeleteEmptyDirectory("move-0"));
        Assert.False(Directory.Exists(Path.Combine(Root, "move-0")));
        Assert.False(root.DeleteEmptyDirectory("move-0"));
    }

    [Fact] public void StatusFolderGrantsUsersReadOnly()
    {
        var statusRoot = Path.Combine(parent, "status");
        var status = new SecureStateDirectory(new WindowsStateFileSystem(), statusRoot, policy: StatePolicy.Status);
        status.Write(StatusBeacon.FileName, "{}"u8);
        foreach (var security in new FileSystemSecurity[] { new DirectoryInfo(statusRoot).GetAccessControl(), new FileInfo(Path.Combine(statusRoot, StatusBeacon.FileName)).GetAccessControl() })
        {
            Assert.True(security.AreAccessRulesProtected);
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            var users = Assert.Single(rules, x => x.IdentityReference.Equals(Users));
            Assert.Equal(AccessControlType.Allow, users.AccessControlType);
            Assert.Equal((FileSystemRights)0, users.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes));
            Assert.All(rules.Where(x => !x.IdentityReference.Equals(Users)), x => Assert.True(x.IdentityReference.Equals(Administrators) || x.IdentityReference.Equals(LocalSystem)));
        }
        Assert.Null(StateAclPolicy.CheckStatus(new WindowsStateFileSystem().Inspect(statusRoot)!, true));
        Assert.Null(StateAclPolicy.CheckStatus(new WindowsStateFileSystem().Inspect(Path.Combine(statusRoot, StatusBeacon.FileName))!, false));
        // The protected state policy must not accept the status folder's Users ACE.
        Assert.NotNull(StateAclPolicy.Check(new WindowsStateFileSystem().Inspect(statusRoot)!, true));
    }

    // 825-r4: operations-summary.log must carry the status descriptor on real NTFS, operations.log must not.
    [Fact] public void StatusSummaryLogGrantsUsersReadAndStateLogStaysAdminOnly()
    {
        var statusRoot = Path.Combine(parent, "status");
        var fs = new WindowsStateFileSystem();
        var status = new SecureStateDirectory(fs, statusRoot, policy: StatePolicy.Status);
        var state = Area();
        status.Append(StatusBeacon.SummaryFileName, "Execute: done\n"u8);
        state.Append("operations.log", "MERGE start\n"u8);
        status.Append(StatusBeacon.SummaryFileName, "Resume: done\n"u8);
        state.Append("operations.log", "MERGE done\n"u8);
        var summaryPath = Path.Combine(statusRoot, StatusBeacon.SummaryFileName);
        var logPath = Path.Combine(Root, "operations.log");
        var summary = fs.Inspect(summaryPath)!;
        var log = fs.Inspect(logPath)!;
        Assert.Equal("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)", summary.Sddl);
        Assert.Equal("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)", log.Sddl);
        Assert.Equal(1u, summary.LinkCount);
        Assert.Null(StateAclPolicy.CheckStatus(summary, false));
        Assert.Null(StateAclPolicy.Check(log, false));
        AssertAdminOnly(new FileInfo(logPath).GetAccessControl(), false);
        var users = Assert.Single(new FileInfo(summaryPath).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>(), x => x.IdentityReference.Equals(Users));
        Assert.Equal(AccessControlType.Allow, users.AccessControlType);
        Assert.Equal((FileSystemRights)0, users.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes));
        Assert.Equal("Execute: done\nResume: done\n", System.Text.Encoding.UTF8.GetString(status.Read(StatusBeacon.SummaryFileName)!));

        // A summary log left administrator-only by an earlier 0.4.0 build is replaced once with the status descriptor.
        File.Delete(summaryPath);
        fs.AppendFile(summaryPath, "old\n"u8, _ => null, StateAclPolicy.ProtectedFileSddl);
        Assert.Equal("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)", fs.Inspect(summaryPath)!.Sddl);
        status.Append(StatusBeacon.SummaryFileName, "new\n"u8);
        Assert.Equal("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)", fs.Inspect(summaryPath)!.Sddl);
        Assert.Equal("old\nnew\n", System.Text.Encoding.UTF8.GetString(status.Read(StatusBeacon.SummaryFileName)!));
        Assert.False(File.Exists(summaryPath + ".new"));
    }

    [Fact] public void PowerShellResolvesFromTheRealSystemDirectory()
    {
        Assert.True(File.Exists(SystemTools.PowerShell(Environment.SystemDirectory)));
        Assert.True(Directory.Exists(SystemTools.PowerShellModules(Environment.SystemDirectory)));
        Assert.True(Directory.Exists(Path.Combine(SystemTools.PowerShellModules(Environment.SystemDirectory), "Storage")));
    }

    private static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);
}
