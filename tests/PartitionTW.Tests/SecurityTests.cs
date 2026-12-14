using System.Collections;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using PartitionTW.Core;

namespace PartitionTW.Tests;

public class SecurityTests
{
    private const string Strict = StateAclPolicy.ProtectedDirectorySddl;
    private const string UserSid = "S-1-5-21-1004336348-1177238915-682003330-1001";
    // What an elevated process got from the inherited %ProgramData% ACL in the previous release.
    private const string LegacyDirectory = "O:BAG:SYD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;OICIIOID;GA;;;CO)(A;OICIID;0x1200a9;;;BU)(A;CIID;DCLCRPCR;;;BU)";
    private const string LegacyFile = "O:BAG:SYD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;0x1200a9;;;BU)";

    private static StateObject Dir(string sddl, bool reparse = false) => new(true, reparse, sddl);
    private static StateObject File(string sddl, bool reparse = false, uint links = 1) => new(false, reparse, sddl, links);

    private static string Root() => Path.GetDirectoryName(typeof(SecurityTests).Assembly.Location) is { } dir
        ? FindRoot(new DirectoryInfo(dir)) : throw new InvalidOperationException();
    private static string FindRoot(DirectoryInfo? d) { while (d is not null && !System.IO.File.Exists(Path.Combine(d.FullName, "PartitionTW.slnx"))) d = d.Parent; return d!.FullName; }
    private static string Source(string relative) => System.IO.File.ReadAllText(Path.Combine(Root(), relative));

    [Fact] public void StateRetryRecoversFromSharingLockAndAccessErrors()
    {
        var errors = new Queue<int>([32, 33, 5]);
        var delays = new List<int>();
        var attempts = new List<bool>();
        StateRetry.Run(retrying =>
        {
            attempts.Add(retrying);
            return errors.TryDequeue(out var code) ? StateIoError(code) : null;
        }, delays.Add);
        Assert.Equal([false, true, true, true], attempts);
        Assert.Equal([10, 20, 40], delays);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void StateRetryFailsImmediatelyForOtherErrors(int code)
    {
        var error = StateIoError(code);
        var delays = new List<int>();
        var attempts = 0;
        Assert.Same(error, Assert.Throws<IOException>(() => StateRetry.Run(_ =>
        {
            attempts++;
            return error;
        }, delays.Add)));
        Assert.Equal(1, attempts);
        Assert.Empty(delays);
    }

    [Fact] public void StateRetryThrowsFinalErrorWhenBackoffIsExhausted()
    {
        var delays = new List<int>();
        var attempts = 0;
        var error = Assert.Throws<IOException>(() => StateRetry.Run(_ =>
            StateIoError(++attempts == 9 ? 33 : 32), delays.Add));
        Assert.Equal(9, attempts);
        Assert.Equal([10, 20, 40, 80, 120, 200, 300, 500], delays);
        Assert.Equal("狀態檔無法更新，請重新開機後繼續。", error.Message);
        Assert.Equal(33, Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode);
    }

    private static IOException StateIoError(int code) =>
        new("狀態檔無法更新，請重新開機後繼續。", new Win32Exception(code));

    // ---- Temporary data protection: ACL policy ------------------------------------------------

    [Fact] public void ProtectedDirectoryDescriptorPassesStrictPolicy()
    {
        Assert.Null(StateAclPolicy.Check(Dir(Strict), true));
        Assert.Null(StateAclPolicy.Check(Dir("O:S-1-5-32-544G:SYD:PAI(A;OICI;FA;;;S-1-5-18)(A;OICI;FA;;;S-1-5-32-544)"), true));
        Assert.Null(StateAclPolicy.Check(File(MemoryStateFileSystem.InheritedFileSddl), false));
        var parsed = StateAclPolicy.Parse(Strict)!;
        Assert.True(parsed.DaclProtected);
        Assert.Equal("BA", parsed.Owner);
        Assert.All(parsed.Aces, x => Assert.True(StateAclPolicy.IsTrustedSid(x.Sid)));
    }

    [Fact] public void NewStateFilesGetProtectedAdministratorOnlyDescriptor()
    {
        var parsed = StateAclPolicy.Parse(StateAclPolicy.ProtectedFileSddl)!;
        Assert.True(parsed.DaclProtected);
        Assert.Equal("BA", parsed.Owner);
        Assert.Equal(["SY", "BA"], parsed.Aces.Select(x => x.Sid));
        Assert.All(parsed.Aces, x => Assert.True(x.IsAllow && x.Flags == "" && x.Rights == 0x001F01FF));
        Assert.Null(StateAclPolicy.Check(File(StateAclPolicy.ProtectedFileSddl), false));
        // What Windows 10 returned for files that inherited the directory DACL: still accepted, and
        // any non-trusted entry is rejected whether inherited or explicit.
        Assert.Null(StateAclPolicy.Check(File("O:BAG:SYD:(A;;FA;;;SY)(A;;FA;;;BA)"), false));
        Assert.NotNull(StateAclPolicy.Check(File("O:BAG:SYD:(A;;FA;;;SY)(A;;FA;;;BA)(A;ID;FR;;;BU)"), false));
        Assert.Contains("FileSddl = StateAclPolicy.ProtectedFileSddl", Source("src/PartitionTW.Core/WindowsStateFileSystem.cs"));
        Assert.DoesNotContain("\"O:BAG:SY\"", Source("src/PartitionTW.Core/WindowsStateFileSystem.cs"));
    }

    // ---- P/Invoke layouts: must match the Win32 x64 definitions (checked on any OS) ------------

    private static Type NativeStruct(string name) =>
        typeof(WindowsStateFileSystem).GetNestedType(name, System.Reflection.BindingFlags.NonPublic) ?? throw new InvalidOperationException(name);

    [Fact] public void ByHandleFileInformationMatchesWin32Layout()
    {
        var type = NativeStruct("ByHandleFileInformation");
        Assert.Equal(52, System.Runtime.InteropServices.Marshal.SizeOf(type));
        var expected = new (string Field, int Offset)[]
        {
            ("FileAttributes", 0), ("CreationTimeLow", 4), ("CreationTimeHigh", 8), ("LastAccessTimeLow", 12), ("LastAccessTimeHigh", 16),
            ("LastWriteTimeLow", 20), ("LastWriteTimeHigh", 24), ("VolumeSerialNumber", 28), ("FileSizeHigh", 32), ("FileSizeLow", 36),
            ("NumberOfLinks", 40), ("FileIndexHigh", 44), ("FileIndexLow", 48)
        };
        foreach (var (field, offset) in expected)
            Assert.Equal((nint)offset, System.Runtime.InteropServices.Marshal.OffsetOf(type, field));
        Assert.All(type.GetFields(), f => Assert.Equal(typeof(uint), f.FieldType));
    }

    [Fact] public void OtherStateFileSystemStructsMatchWin32Layout()
    {
        var security = NativeStruct("SecurityAttributes");
        Assert.Equal(IntPtr.Size == 8 ? 24 : 12, System.Runtime.InteropServices.Marshal.SizeOf(security));
        Assert.Equal((nint)0, System.Runtime.InteropServices.Marshal.OffsetOf(security, "Length"));
        Assert.Equal((nint)IntPtr.Size, System.Runtime.InteropServices.Marshal.OffsetOf(security, "Descriptor"));
        Assert.Equal((nint)(2 * IntPtr.Size), System.Runtime.InteropServices.Marshal.OffsetOf(security, "InheritHandle"));
        Assert.Equal(1, System.Runtime.InteropServices.Marshal.SizeOf(NativeStruct("FileDispositionInfo"))); // FILE_DISPOSITION_INFO { BOOLEAN }
    }

    [Fact] public void NoPInvokeStructDeclaresFiletimeAsSixtyFourBitField()
    {
        // FILETIME is two DWORDs; a long/ulong field in a sequential Win32 struct adds 8-byte alignment.
        foreach (var file in new[] { "src/PartitionTW.Core/WindowsStateFileSystem.cs", "src/PartitionTW.App/Storage/WindowsMergeDevice.cs", "src/PartitionTW.App/Storage/WindowsStorageProvider.cs" })
        {
            foreach (Match block in Regex.Matches(Source(file), @"\[StructLayout[^\]]*\]\s*private struct \w+\s*\{(?<body>[^}]*)\}"))
                Assert.DoesNotMatch(@"\b(long|ulong|double|DateTime)\b", block.Groups["body"].Value);
        }
    }

    [Theory]
    [InlineData("O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)")]  // Users read
    [InlineData("O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FR;;;AU)")]       // Authenticated Users
    [InlineData("O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;WD)")]       // Everyone
    [InlineData("O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICIIO;GA;;;CO)")]     // CREATOR OWNER, inherit-only
    [InlineData("O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;FA;;;" + UserSid + ")")] // a specific user
    [InlineData("O:" + UserSid + "G:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)")]          // owned by a user: implicit WRITE_DAC
    [InlineData("O:BAG:SYD:AI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)")]                      // inheritance not disabled
    [InlineData("O:BAG:SYD:NO_ACCESS_CONTROL")]                                         // NULL DACL
    [InlineData("O:BAG:SY")]                                                            // no DACL at all
    [InlineData("O:BAG:SYD:P(A;OICI;ZZ;;;SY)")]                                         // unknown rights code
    [InlineData("")]
    [InlineData(LegacyDirectory)]
    public void StrictPolicyRejectsAnythingButAdministratorsAndSystem(string sddl) =>
        Assert.NotNull(StateAclPolicy.Check(Dir(sddl), true));

    [Fact] public void StrictPolicyAllowsExplicitDenyButRejectsReparsePointsHardLinksAndTypeConfusion()
    {
        Assert.Null(StateAclPolicy.Check(Dir("O:BAG:SYD:P(D;OICI;FA;;;BU)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)"), true));
        Assert.Equal("是重新導向的連結，不是一般資料夾或檔案", StateAclPolicy.Check(Dir(Strict, reparse: true), true));
        Assert.Equal("檔案有多個硬式連結", StateAclPolicy.Check(File(MemoryStateFileSystem.InheritedFileSddl, links: 2), false));
        Assert.NotNull(StateAclPolicy.Check(File(MemoryStateFileSystem.InheritedFileSddl), true));
        Assert.NotNull(StateAclPolicy.Check(Dir(Strict), false));
        Assert.NotNull(StateAclPolicy.Check(File("O:BAG:SYD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;FW;;;BU)"), false));
    }

    [Fact] public void LegacyPolicyAcceptsAdministratorFilesReadableByUsersButNotPlantedOrWritableOnes()
    {
        Assert.Null(StateAclPolicy.CheckLegacy(Dir(LegacyDirectory), true));
        Assert.Null(StateAclPolicy.CheckLegacy(File(LegacyFile), false));
        Assert.NotNull(StateAclPolicy.CheckLegacy(File("O:" + UserSid + "G:SYD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)"), false));
        Assert.NotNull(StateAclPolicy.CheckLegacy(File("O:BAG:SYD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;0x1301bf;;;BU)"), false));
        Assert.NotNull(StateAclPolicy.CheckLegacy(Dir("O:BAG:SYD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;CI;DT;;;BU)"), true)); // FILE_DELETE_CHILD
        Assert.NotNull(StateAclPolicy.CheckLegacy(Dir("O:BAG:SYD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;CI;WD;;;BU)"), true));
        Assert.NotNull(StateAclPolicy.CheckLegacy(Dir(LegacyDirectory, reparse: true), true));
    }

    // ---- Temporary data protection: state directory behaviour ---------------------------------

    [Fact] public void StateDirectoryIsCreatedWithProtectedDescriptorAndRoundTrips()
    {
        var fs = new MemoryStateFileSystem();
        var root = TestState.Root();
        var area = new SecureStateDirectory(fs, root);
        Assert.Null(area.Read("pending-merge.json"));
        Assert.Equal(Strict, fs.Inspect(root)!.Sddl);
        area.Write("pending-merge.json", "{}"u8);
        Assert.Equal("{}", Encoding.UTF8.GetString(area.Read("pending-merge.json")!));
        var child = area.Child("move-0");
        child.Write("move-stage.bin", new byte[] { 1, 2, 3 });
        Assert.Equal(Strict, fs.Inspect(Path.Combine(root, "move-0"))!.Sddl);
        child.Delete("move-stage.bin");
        Assert.Null(child.Read("move-stage.bin"));
        area.Append("operations.log", "a"u8); area.Append("operations.log", "b"u8);
        Assert.Equal("ab", Encoding.UTF8.GetString(area.Read("operations.log")!));
    }

    [Theory]
    [InlineData("O:" + UserSid + "G:SYD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;OICIIOID;GA;;;CO)(A;OICIID;0x1200a9;;;BU)", false)] // pre-created by a standard user
    [InlineData(StateAclPolicy.ProtectedDirectorySddl, true)]                                                                         // junction / symlink
    [InlineData("O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;BU)", false)]                                               // Users granted access
    public void UntrustedStateDirectoryIsMovedAsideUnreadAndRecreated(string sddl, bool reparse)
    {
        var fs = new MemoryStateFileSystem();
        var root = TestState.Root();
        fs.Put(root, sddl, directory: true, reparse: reparse);
        fs.Put(Path.Combine(root, "pending-merge.json"), "O:" + UserSid + "D:(A;;FA;;;WD)", "{\"planted\":true}"u8.ToArray());
        var notices = new List<string>();
        var area = new SecureStateDirectory(fs, root, notices.Add);
        Assert.Null(area.Read("pending-merge.json"));
        Assert.DoesNotContain(fs.Operations, x => x.StartsWith("read ", StringComparison.Ordinal) && x.Contains("planted"));
        Assert.Single(notices);
        Assert.Contains(fs.Operations, x => x.StartsWith("rename " + root + " -> " + root + ".untrusted-", StringComparison.Ordinal));
        Assert.Equal(Strict, fs.Inspect(root)!.Sddl);
        Assert.False(fs.Inspect(root)!.IsReparsePoint);
    }

    [Fact] public void UntrustedStateDirectoryThatCannotBeMovedStopsWithPlainMessage()
    {
        var fs = new MemoryStateFileSystem { FailRename = true };
        var root = TestState.Root();
        fs.Put(root, "O:" + UserSid + "D:(A;OICI;FA;;;WD)", directory: true);
        var error = Assert.Throws<StateSecurityException>(() => new SecureStateDirectory(fs, root).Read("pending-merge.json"));
        Assert.Contains("請以系統管理員身分刪除該資料夾", error.Message);
        Assert.DoesNotMatch("[A-Za-z]{4,}|0x", error.Message.Replace("SYSTEM", ""));
    }

    [Fact] public void FilesWithUnsafeAclOrRedirectionAreNeitherReadNorOverwritten()
    {
        var fs = new MemoryStateFileSystem();
        var root = TestState.Root();
        var area = new SecureStateDirectory(fs, root);
        area.EnsureReady();
        var path = Path.Combine(root, "pending-create.json");
        fs.Put(path, "O:" + UserSid + "G:SYD:(A;;FA;;;" + UserSid + ")", "{}"u8.ToArray());
        Assert.Throws<StateSecurityException>(() => area.Read("pending-create.json"));
        Assert.Throws<StateSecurityException>(() => area.Write("pending-create.json", "{}"u8));
        Assert.Throws<StateSecurityException>(() => area.Append("pending-create.json", "x"u8));
        fs.Put(path, MemoryStateFileSystem.InheritedFileSddl, reparse: true);
        Assert.Throws<StateSecurityException>(() => area.Read("pending-create.json"));
        Assert.DoesNotContain(fs.Operations, x => x == "read " + path);
    }

    [Theory]
    [InlineData("..")] [InlineData("..\\pending.json")] [InlineData("../pending.json")] [InlineData("a/b")] [InlineData("a\\b")]
    [InlineData("C:x")] [InlineData("")] [InlineData(" pending.json")] [InlineData("x.json.new")] [InlineData("x.new")] [InlineData("con:stream")]
    [InlineData("NUL")] [InlineData("con.json")] [InlineData("COM1")] [InlineData("lpt9.log")]
    public void StateNamesCannotEscapeTheProtectedDirectory(string name)
    {
        var area = TestState.Area();
        Assert.Throws<ArgumentException>(() => area.Write(name, [1]));
        Assert.Throws<ArgumentException>(() => area.Child(name));
    }

    [Fact] public void StateRootMustBeFullyQualified() =>
        Assert.Throws<ArgumentException>(() => new SecureStateDirectory(new MemoryStateFileSystem(), "PartitionTWState"));

    [Fact] public void PendingStoresPersistOnlyThroughTheProtectedArea()
    {
        var area = TestState.Area();
        var create = new PendingCreateStateStore(area);
        var pending = new PendingCreate(new(Operation.Create, 0, 2, 4 * PartitionRules.GiB, Letter: 'E'), 100 * PartitionRules.GiB, PartitionRules.MiB, 'D', "Shrunk", DiskIdentity: "disk-1");
        create.Save(pending);
        Assert.Equal(pending.Stage, create.Load()!.Stage);
        Assert.Equal('E', create.Load()!.Request.Letter);
        create.Clear();
        Assert.Null(create.Load());
        var recovery = new PendingRecoveryStateStore(area);
        Assert.Null(recovery.Load());
        var merge = new PendingMergeStateStore(area);
        Assert.Null(merge.Load());
    }

    [Fact] public void MoveEngineStagesRawBlocksOnlyInsideTheStateArea()
    {
        var fs = new MemoryStateFileSystem();
        var root = TestState.Root();
        var area = new SecureStateDirectory(fs, root);
        var engine = new MoveEngine(area.Child("move-0"));
        var disk = new MemoryStream(new byte[6 * (int)PartitionRules.MiB]);
        Assert.Throws<OperationCanceledException>(() => engine.CopyRight(disk, "disk-1", PartitionRules.MiB, 2 * PartitionRules.MiB, 2 * PartitionRules.MiB, (int)PartitionRules.MiB,
            (_, _) => throw new OperationCanceledException()));
        Assert.All(fs.Operations.Where(x => x.StartsWith("write ", StringComparison.Ordinal)), x => Assert.StartsWith("write " + Path.Combine(root, "move-0"), x));
        Assert.Contains(fs.Operations, x => x == "write " + Path.Combine(root, "move-0", "move-stage.bin"));
        Assert.Null(fs.Inspect(Path.Combine(root, "move-0", "move-stage.bin")));
        engine.CopyRight(disk, "disk-1", PartitionRules.MiB, 2 * PartitionRules.MiB, 2 * PartitionRules.MiB, (int)PartitionRules.MiB);
        engine.Clear();
        Assert.Null(fs.Inspect(Path.Combine(root, "move-0", "move-journal.json")));
        Assert.Null(fs.Inspect(Path.Combine(root, "move-0", "move-stage.bin")));
    }

    [Fact] public void TamperedStagedBlockStopsResumeBeforeAnyDiskWrite()
    {
        var fs = new MemoryStateFileSystem();
        var root = TestState.Root();
        var area = new SecureStateDirectory(fs, root).Child("move-0");
        var bytes = new byte[5 * (int)PartitionRules.MiB];
        Random.Shared.NextBytes(bytes);
        var disk = new MemoryStream(bytes.ToArray());
        var engine = new MoveEngine(area);
        Assert.Throws<IOException>(() => engine.CopyRight(new FailingWrite(disk), "disk-1", PartitionRules.MiB, 2 * PartitionRules.MiB, 2 * PartitionRules.MiB, (int)PartitionRules.MiB));
        fs.Nodes[Path.Combine(root, "move-0", "move-stage.bin")].Data[0] ^= 0xFF;
        var before = disk.ToArray();
        Assert.Throws<InvalidDataException>(() => engine.CopyRight(disk, "disk-1", PartitionRules.MiB, 2 * PartitionRules.MiB, 2 * PartitionRules.MiB, (int)PartitionRules.MiB));
        Assert.Equal(before, disk.ToArray());
    }

    private sealed class FailingWrite(Stream inner) : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => true;
        public override long Length => inner.Length; public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("power lost");
    }

    // ---- Legacy data from the previous release -------------------------------------------------

    private static (MemoryStateFileSystem Fs, string Legacy, SecureStateDirectory State, byte[] Pending) Legacy(string pendingSddl = LegacyFile)
    {
        var fs = new MemoryStateFileSystem();
        var legacy = TestState.Root();
        var pending = new PendingMerge(new(0, "disk-1", 1, PartitionRules.MiB, PartitionRules.GiB, PartitionRules.GiB, [],
            [new(MergeStepKind.Move, 2, 2 * PartitionRules.GiB, 3 * PartitionRules.GiB, PartitionRules.GiB),
             new(MergeStepKind.Expand, 1, PartitionRules.MiB, PartitionRules.MiB, 2 * PartitionRules.GiB)]), Guid.NewGuid(), [], 0);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(pending, StorageJson.Options);
        fs.Put(legacy, LegacyDirectory, directory: true);
        fs.Put(Path.Combine(legacy, "merge"), LegacyDirectory, directory: true);
        fs.Put(Path.Combine(legacy, "merge", "pending-merge.json"), pendingSddl, bytes);
        fs.Put(Path.Combine(legacy, "merge", "move-0"), LegacyDirectory, directory: true);
        fs.Put(Path.Combine(legacy, "merge", "move-0", "move-journal.json"), LegacyFile, "{\"j\":1}"u8.ToArray());
        fs.Put(Path.Combine(legacy, "merge", "move-0", "move-stage.bin"), LegacyFile, [9, 9]);
        return (fs, legacy, new SecureStateDirectory(fs, TestState.Root()), bytes);
    }

    [Fact] public void LegacyInterruptedMergeIsImportedIntoProtectedAreaAndRemoved()
    {
        var (fs, legacy, state, bytes) = Legacy();
        Assert.Null(LegacyMergeMigration.Run(fs, legacy, state));
        Assert.Equal(bytes, state.Read("pending-merge.json"));
        Assert.Equal(new byte[] { 9, 9 }, state.Child("move-0").Read("move-stage.bin"));
        Assert.Equal("{\"j\":1}"u8.ToArray(), state.Child("move-0").Read("move-journal.json"));
        Assert.Null(fs.Inspect(Path.Combine(legacy, "merge", "pending-merge.json")));
        Assert.Null(fs.Inspect(Path.Combine(legacy, "merge", "move-0", "move-stage.bin")));
        Assert.Null(LegacyMergeMigration.Run(fs, legacy, state));
    }

    [Theory]
    [InlineData("O:" + UserSid + "G:SYD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)")]   // planted by a standard user
    [InlineData("O:BAG:SYD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;FA;;;BU)")]  // writable by Users
    public void UntrustedLegacyMergeIsNotImported(string sddl)
    {
        var (fs, legacy, state, _) = Legacy(sddl);
        Assert.Contains("不會自動續做", LegacyMergeMigration.Run(fs, legacy, state));
        Assert.Null(state.Read("pending-merge.json"));
        Assert.NotNull(fs.Inspect(Path.Combine(legacy, "merge", "pending-merge.json")));
    }

    [Fact] public void RedirectedLegacyFolderIsNotImported()
    {
        var (fs, legacy, state, _) = Legacy();
        fs.Nodes[Path.Combine(legacy, "merge", "move-0")].IsReparsePoint = true;
        Assert.NotNull(LegacyMergeMigration.Run(fs, legacy, state));
        Assert.Null(state.Read("pending-merge.json"));
    }

    // ---- Privileged operations: command whitelist --------------------------------------------

    [Fact] public void BridgeWhitelistAcceptsAllRequestsTheAppSends()
    {
        BridgeRequest[] requests =
        [
            BridgeRequests.Query("read-disks", -1, -1),
            BridgeRequests.Query("read-disk", 0, -1),
            BridgeRequests.Query("read-partitions", 0, -1),
            BridgeRequests.Query("read-safety", 0, 0),
            BridgeRequests.Query("read-volume", 0, 0),
            BridgeRequests.Query("read-limits", 0, 0),
            BridgeRequests.Query("read-letters", -1, -1),
            BridgeRequests.LetterFree('z'),
            BridgeRequests.Resize(0, 3, ulong.MaxValue),
            BridgeRequests.Create(0, 1048576, 4294967296),
            BridgeRequests.Format(0, 4, FileSystemKind.Ntfs),
            BridgeRequests.Format(0, 4, FileSystemKind.ExFat),
            BridgeRequests.Label(0, 4, "資料 Data_01"),
            BridgeRequests.Label(0, 4, ""),
            BridgeRequests.Letter(0, 4, 'e'),
            BridgeRequests.Delete(0, 4),
            BridgeRequests.Scan(0, 4),
            BridgeRequests.Repair('c', systemDrive: true),
            BridgeRequests.Repair('d', systemDrive: false),
            BridgeRequests.WinReInfo(),
            BridgeRequests.WinReImageSize(""),
            BridgeRequests.WinReImageSize(@"\\?\globalroot\Device\HardDisk0\Partition4\Recovery\WindowsRE"),
            BridgeRequests.StandardRecoveryOnly(0, 4),
            BridgeRequests.DisableWinRe(),
            BridgeRequests.StageWinReImage(0, 4),
            BridgeRequests.EnableWinRe(),
            BridgeRequests.DeleteRecovery(0, 4, 1000, 2000, " Disk identity "),
            BridgeRequests.CreateRecovery(0, 1048576, 1073741824),
            BridgeRequests.PrepareRecovery(0, 4),
            BridgeRequests.RegisterRecovery(1023, 1023)
        ];
        Assert.Equal(27, BridgeCommand.Targets.Count);
        Assert.True(BridgeCommand.Actions.SetEquals(requests.Select(request => request.Action)));
        foreach (var request in requests)
            Assert.True(BridgeCommand.Validate(request) is null, request.ToString());
    }

    [Fact] public void BridgeWireLinePreservesSentinelsAndEmptyFieldsUnderNonEnglishCulture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("sv-SE");
            Assert.Equal("1\tread-disks\t-1\t-1\t\t", BridgeRequests.Query("read-disks", -1, -1).ToWireLine("1"));
            Assert.Equal("2\tcreate\t0\t-1\t1048576\t4294967296", BridgeRequests.Create(0, 1048576, 4294967296).ToWireLine("2"));
            Assert.Equal("3\tlabel\t0\t4\t 資料 Data_01 \t", BridgeRequests.Label(0, 4, " 資料 Data_01 ").ToWireLine("3"));
            Assert.Equal("4\tlabel\t0\t4\t\t", BridgeRequests.Label(0, 4, "").ToWireLine("4"));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("Invoke-Expression")]
    [InlineData("worker")]
    [InlineData("READ-DISKS")]
    [InlineData("read-disks\u00ad")]
    public void BridgeWhitelistRejectsUnknownActions(string action) =>
        Assert.Equal(BridgeCommand.UnsupportedAction, BridgeCommand.Validate(action, -1, -1, "", ""));

    [Theory]
    [InlineData("read-disks", 0, -1)]
    [InlineData("read-letters", -1, 0)]
    [InlineData("read-disk", 0, 1)]
    [InlineData("read-disk", -1, -1)]
    [InlineData("read-disk", -2, -1)]
    [InlineData("read-disk", 1024, -1)]
    [InlineData("create", 0, 0)]
    [InlineData("read-volume", 0, -1)]
    [InlineData("read-safety", -1, 0)]
    [InlineData("read-limits", 0, 1024)]
    [InlineData("resize", 0, 0)]
    [InlineData("resize", 0, -1)]
    [InlineData("resize", 0, 1024)]
    public void BridgeWhitelistRejectsMismatchedAndOutOfRangeTargets(string action, int disk, int partition) =>
        Assert.Equal(BridgeCommand.NumbersRejected, BridgeCommand.Validate(action, disk, partition, "", ""));

    [Theory]
    [InlineData("read-disk", 0, -1, "x", "")]
    [InlineData("letter-free", -1, -1, "C:'; unexpected; '", "")]
    [InlineData("letter", 0, 4, "e", "")]
    [InlineData("letter", 0, 4, "EF", "")]
    [InlineData("letter", 0, 4, "E\n", "")]
    [InlineData("schedule", -1, -1, "C & unexpected", "")]
    [InlineData("repair", -1, -1, "1", "")]
    [InlineData("resize", 0, 3, "0", "")]
    [InlineData("resize", 0, 3, "-1", "")]
    [InlineData("resize", 0, 3, "+1", "")]
    [InlineData("resize", 0, 3, "1;unexpected", "")]
    [InlineData("resize", 0, 3, "1\n", "")]
    [InlineData("resize", 0, 3, "18446744073709551616", "")]
    [InlineData("create", 0, -1, "1048576", "")]
    [InlineData("recovery-create", 0, -1, "1048576", "0")]
    [InlineData("format", 0, 4, "FAT32", "")]
    [InlineData("format", 0, 4, "NTFS -Force", "")]
    [InlineData("format", 0, 4, "NTFS\u00ad", "")]
    [InlineData("format", 0, 4, "ntfs", "")]
    [InlineData("label", 0, 4, "a\"; unexpected; \"", "")]
    [InlineData("label", 0, 4, "line\nbreak", "")]
    [InlineData("label", 0, 4, "tab\there", "")]
    [InlineData("label", 0, 4, "data\u0085", "")]
    [InlineData("label", 0, 4, "123456789012345678901234567890123", "")]
    [InlineData("winre-size", -1, -1, @"C:\Users\Public\winre", "")]
    [InlineData("winre-size", -1, -1, @"\\?\GLOBALROOT\device\harddisk0\partition4\Recovery\WindowsRE\..\..\x", "")]
    [InlineData("winre-size", -1, -1, "\\\\?\\GLOBALROOT\\device\\harddisk0\\partition4\\Recovery\\WindowsRE\n", "")]
    [InlineData("recovery-delete", 0, 4, "1000", "id")]
    [InlineData("recovery-delete", 0, 4, "0:2000", "id")]
    [InlineData("recovery-delete", 0, 4, "1000:18446744073709551616", "id")]
    [InlineData("recovery-delete", 0, 4, "1000:2000", "")]
    [InlineData("recovery-delete", 0, 4, "1000:2000", " \u2003")]
    [InlineData("recovery-delete", 0, 4, "1000:2000", "id\r\nrecovery-disable")]
    [InlineData("recovery-delete", 0, 4, "1000:2000", "id\u0085")]
    [InlineData("recovery-disable", -1, -1, "x", "")]
    [InlineData("scan", 0, 4, "", "/f")]
    [InlineData("scan", 0, 4, "", " ")]
    public void BridgeWhitelistRejectsInjectionAndUnexpectedArguments(string action, int disk, int partition, string value, string extra) =>
        Assert.Equal(BridgeCommand.ArgumentsRejected, BridgeCommand.Validate(action, disk, partition, value, extra));

    [Fact] public void ScriptWhitelistsAndDispatchMatchTheApplicationContract()
    {
        var bridge = Source("src/PartitionTW.App/Storage/StorageBridge.ps1");
        var guards = Source("src/PartitionTW.App/Storage/PartitionGuards.ps1");
        var validateSet = Regex.Match(bridge, @"ValidateSet\(([^)]*)\)").Groups[1].Value;
        var scriptActions = Regex.Matches(validateSet, "'([^']+)'").Select(x => x.Groups[1].Value).Where(x => x != "worker").ToHashSet();
        Assert.True(scriptActions.SetEquals(BridgeCommand.Actions));
        var dispatch = Regex.Matches(bridge, @"(?m)^    '([a-z-]+)' \{").Select(x => x.Groups[1].Value).ToArray();
        Assert.Equal(27, dispatch.Length);
        Assert.True(BridgeCommand.Actions.SetEquals(dispatch));

        var targetTable = Regex.Match(guards, @"(?s)\$script:BridgeTargets = \[hashtable\]::new\(@\{([^}]*)\}").Groups[1].Value;
        var guardTargets = Regex.Matches(targetTable, "'([a-z-]+)' = '([A-Za-z]+)'")
            .ToDictionary(x => x.Groups[1].Value, x => Enum.Parse<BridgeTarget>(x.Groups[2].Value));
        Assert.Equal(BridgeCommand.Targets.OrderBy(x => x.Key), guardTargets.OrderBy(x => x.Key));

        Assert.Contains("Assert-BridgeRequest $act $disk $part $val $ext", bridge);
        Assert.Contains("Assert-BridgeRequest $Action $DiskNumber $PartitionNumber $Value $Extra", bridge);
        var provider = Source("src/PartitionTW.App/Storage/WindowsStorageProvider.cs");
        Assert.Contains("BridgeCommand.Validate(request)", provider);
        Assert.Contains("request.ToWireLine(id)", provider);
    }

    [Fact] public void ScriptsResolveToolsFromSystemDirectoryAndNeverUseShellsOrEnvironmentPaths()
    {
        var folder = Path.Combine(Root(), "src", "PartitionTW.App", "Storage");
        foreach (var file in Directory.EnumerateFiles(folder, "*.ps1"))
        {
            var text = Regex.Replace(System.IO.File.ReadAllText(file), @"(?m)^\s*#.*$", "");
            Assert.DoesNotMatch(@"(?i)\$env:(SystemRoot|windir|ProgramData|TEMP|TMP|Path)\b", text);
            Assert.DoesNotMatch(@"(?i)\bcmd(\.exe)?\s", text);
            Assert.DoesNotMatch(@"(?i)&\s*(reagentc|chkdsk|diskpart|fsutil|bcdedit)(\.exe)?\b", text);
            Assert.DoesNotMatch(@"(?i)\b(Invoke-Expression|iex|Start-Process|diskpart)\b", text);
        }
        var guards = Source("src/PartitionTW.App/Storage/PartitionGuards.ps1");
        Assert.Contains("[Environment]::SystemDirectory", guards);
        Assert.Contains("$env:PSModulePath = Join-Path $PSHOME 'Modules'", guards);
        Assert.Contains(". (Join-Path $PSScriptRoot 'PartitionGuards.ps1')", Source("src/PartitionTW.App/Storage/StorageBridge.ps1"));
        Assert.Contains(". (Join-Path $PSScriptRoot 'PartitionGuards.ps1')", Source("src/PartitionTW.App/Storage/DeleteService.ps1"));
    }

    [Fact] public void ApplicationStartsProcessesOnlyThroughHardenedPaths()
    {
        var app = Path.Combine(Root(), "src", "PartitionTW.App");
        foreach (var file in Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories).Where(x => !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
        {
            var text = System.IO.File.ReadAllText(file);
            Assert.DoesNotContain("GetEnvironmentVariable(\"SystemRoot\")", text);
            Assert.DoesNotContain("GetEnvironmentVariable(\"SystemDrive\")", text);
            Assert.DoesNotContain("SpecialFolder.LocalApplicationData), \"PartitionTW\", \"pending", text);
            foreach (Match start in Regex.Matches(text, @"new ProcessStartInfo\(([^)]*)\)"))
                Assert.True(start.Groups[1].Value is "path" || start.Groups[1].Value.StartsWith("\"https://", StringComparison.Ordinal) ||
                    start.Groups[1].Value == "url", $"{Path.GetFileName(file)}: {start.Value}");
        }
        var state = Source("src/PartitionTW.App/Storage/AppState.cs");
        Assert.Contains("SystemTools.PowerShell(system)", state);
        Assert.Contains("UseShellExecute = false", state);
        Assert.Contains("psi.Environment.Clear();", state);
        Assert.Contains("BridgeScripts.Materialize(AppState.Bridge, AppState.EmbeddedScripts())", Source("src/PartitionTW.App/Storage/WindowsStorageProvider.cs"));
        var project = Source("src/PartitionTW.App/PartitionTW.App.csproj");
        Assert.Contains("<EmbeddedResource Include=\"Storage\\*.ps1\"", project);
        Assert.DoesNotContain("<Content Include=\"Storage\\*.ps1\"", project);
    }

    [Fact] public void PowerShellIsResolvedOnlyFromTheSystemDirectory()
    {
        var system = OperatingSystem.IsWindows() ? @"C:\Windows\System32" : "/Windows/System32";
        Assert.Equal(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"), SystemTools.PowerShell(system));
        Assert.Throws<ArgumentException>(() => SystemTools.PowerShell("System32"));
        Assert.Throws<ArgumentException>(() => SystemTools.PowerShell(Path.Combine(Path.GetTempPath(), "evil")));
        Assert.Throws<ArgumentException>(() => SystemTools.PowerShell(Path.Combine(Path.GetTempPath(), "..", "System32")));
    }

    [Fact] public void ChildEnvironmentDropsCodeLoadingVariables()
    {
        var system = OperatingSystem.IsWindows() ? @"C:\Windows\System32" : "/Windows/System32";
        var temp = OperatingSystem.IsWindows() ? @"C:\ProgramData\PartitionTWState\work" : "/ProgramData/PartitionTWState/work";
        var inherited = new Hashtable
        {
            ["PATH"] = @"C:\Users\Public\bin;C:\Windows\System32", ["PSModulePath"] = @"C:\Users\Public\Modules",
            ["COR_ENABLE_PROFILING"] = "1", ["COR_PROFILER_PATH"] = @"C:\Users\Public\p.dll", ["COMPlus_ETWEnabled"] = "0",
            ["CORECLR_PROFILER_PATH"] = "x", ["DOTNET_STARTUP_HOOKS"] = "x", ["SystemRoot"] = @"C:\Users\Public\fake",
            ["PSExecutionPolicyPreference"] = "Unrestricted", ["TEMP"] = @"C:\Users\Public\Temp", ["USERNAME"] = "someone",
            ["COMPUTERNAME"] = "PC\nINJECT"
        };
        var env = SafeProcessEnvironment.Build(system, temp, new Dictionary<string, string>(), inherited);
        Assert.Equal(Path.Combine(system, "WindowsPowerShell", "v1.0", "Modules"), env["PSModulePath"]);
        Assert.Equal(temp, env["TEMP"]); Assert.Equal(temp, env["TMP"]);
        Assert.Equal(Path.GetDirectoryName(system), env["SystemRoot"]);
        Assert.StartsWith(system + ";", env["PATH"]);
        Assert.DoesNotContain("Public", env["PATH"]);
        Assert.Equal("someone", env["USERNAME"]);
        foreach (var name in new[] { "COR_ENABLE_PROFILING", "COR_PROFILER_PATH", "COMPlus_ETWEnabled", "CORECLR_PROFILER_PATH", "DOTNET_STARTUP_HOOKS", "PSExecutionPolicyPreference", "COMPUTERNAME" })
            Assert.False(env.ContainsKey(name), name);
    }

    [Fact] public void BridgeScriptsAreMaterializedVerbatimAndVerified()
    {
        var area = TestState.Area().Subdirectory("bridge");
        var scripts = BridgeScripts.Names.ToDictionary(x => x, x => Encoding.UTF8.GetBytes("\uFEFF# " + x));
        var path = BridgeScripts.Materialize(area, scripts);
        Assert.EndsWith(Path.Combine("bridge", "StorageBridge.ps1"), path);
        foreach (var name in BridgeScripts.Names) Assert.Equal(scripts[name], area.Read(name));
        Assert.Throws<InvalidDataException>(() => BridgeScripts.Materialize(area, scripts.Where(x => x.Key != "DeleteService.ps1").ToDictionary()));
        var fs = new MemoryStateFileSystem { ReadFilter = (_, data) => [.. data, (byte)'!'] };
        Assert.Throws<InvalidDataException>(() => BridgeScripts.Materialize(new SecureStateDirectory(fs, TestState.Root()), scripts));
        var project = Source("src/PartitionTW.App/PartitionTW.App.csproj");
        foreach (var name in BridgeScripts.Names)
            Assert.True(System.IO.File.Exists(Path.Combine(Root(), "src", "PartitionTW.App", "Storage", name)), name);
        Assert.Contains("LogicalName=\"PartitionTW.Bridge.%(Filename)%(Extension)\"", project);
    }

    // ---- Protected partitions: selection side and execution side -----------------------------

    private static PartitionInfo Data(int number, char? letter = 'D') => new(0, number, (ulong)number * PartitionRules.GiB, PartitionRules.GiB, letter, "NTFS", "",
        PartitionRules.GiB / 2, "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 0, false, false, false, false, false, false, false, false, false, false,
        PartitionRules.GiB / 2, 2 * PartitionRules.GiB);

    [Theory]
    [InlineData("efi")] [InlineData("msr")] [InlineData("recovery")] [InlineData("oem")] [InlineData("bitlocker")] [InlineData("dirty")]
    [InlineData("hidden")] [InlineData("readonly")] [InlineData("system")] [InlineData("boot")] [InlineData("pagefile")] [InlineData("ldm")]
    [InlineData("extended")] [InlineData("fat32")] [InlineData("nodefault")] [InlineData("probe")] [InlineData("biosboot")] [InlineData("unknown-gpt")]
    public void ProtectedPartitionsCannotBeFormattedDeletedOrResized(string kind)
    {
        var p = Data(3);
        p = kind switch
        {
            "efi" => p with { GptType = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}" },
            "msr" => p with { GptType = "{e3c9e316-0b5c-4db8-817d-f92df00215ae}" },
            "recovery" => p with { GptType = "{de94bba4-06d1-4d40-a16a-bfd50179d6ac}" },
            "oem" => p with { IsOem = true },
            "bitlocker" => p with { IsEncrypted = true },
            "dirty" => p with { IsDirty = true },
            "hidden" => p with { IsHidden = true },
            "readonly" => p with { IsReadOnly = true },
            "system" => p with { IsSystem = true },
            "boot" => p with { IsBoot = true },
            "pagefile" => p with { IsPageFile = true },
            "ldm" => p with { GptType = "{af9b60a0-1431-4f62-bc68-3311714a69ad}" },
            "extended" => p with { GptType = "", MbrType = 0x0F },
            "fat32" => p with { GptType = "", MbrType = 0x0C },
            "nodefault" => p with { NoDefaultDriveLetter = true },
            "probe" => p with { ProbeError = "讀取失敗" },
            "biosboot" => p with { GptType = "{21686148-6449-6e6f-744e-656564454649}" },
            _ => p with { GptType = "{0fc63daf-8483-4772-8e79-3d69d8477de4}" }
        };
        var style = kind is "extended" or "fat32" ? PartitionStyle.Mbr : PartitionStyle.Gpt;
        var snapshot = new StorageSnapshot([new(0, 100 * PartitionRules.GiB, style, "SATA", false, false, false, false, false, Identity: "disk-1")],
            [Data(1, 'C') with { IsBoot = true }, p]);
        Assert.False(PartitionRules.Check(snapshot, new(Operation.Format, 0, 3, 0), 'C').Allowed);
        Assert.False(PartitionRules.Check(snapshot, new(Operation.Delete, 0, 3, 0), 'C').Allowed);
        if (kind is not ("boot" or "pagefile")) Assert.False(PartitionRules.Check(snapshot, new(Operation.Expand, 0, 3, PartitionRules.MiB), 'C').Allowed);
        Assert.False(PartitionRules.CanSelect(p, Operation.Format, 'C'));
    }

    [Theory]
    [InlineData("dynamic")] [InlineData("spaces")] [InlineData("raid")] [InlineData("offline")] [InlineData("readonly")] [InlineData("other")]
    public void UnsupportedDisksAreRejected(string kind)
    {
        var disk = new DiskInfo(0, 100 * PartitionRules.GiB, PartitionStyle.Gpt, "SATA", false, false, false, false, false, Identity: "disk-1");
        disk = kind switch
        {
            "dynamic" => disk with { IsDynamic = true }, "spaces" => disk with { IsStorageSpaces = true }, "raid" => disk with { IsRaid = true },
            "offline" => disk with { IsOffline = true }, "readonly" => disk with { IsReadOnly = true }, _ => disk with { Style = PartitionStyle.Other }
        };
        var snapshot = new StorageSnapshot([disk], [Data(1, 'C') with { IsBoot = true }, Data(3)]);
        Assert.False(PartitionRules.Check(snapshot, new(Operation.Format, 0, 3, 0), 'C').Allowed);
        Assert.False(MergePlanner.Plan(snapshot, 0, 3, [10 * PartitionRules.GiB], 'C').Allowed);
    }

    [Fact] public void ExecutionSideScriptGuardsRepeatProtectedPartitionChecks()
    {
        var bridge = Source("src/PartitionTW.App/Storage/StorageBridge.ps1");
        var guards = Source("src/PartitionTW.App/Storage/PartitionGuards.ps1");
        var delete = Source("src/PartitionTW.App/Storage/DeleteService.ps1");
        foreach (var action in new[] { "'resize'", "'format'", "'label'", "'letter'" })
        {
            var block = bridge[bridge.IndexOf("    " + action + " {", StringComparison.Ordinal)..];
            block = block[..block.IndexOf("\n    '", 10, StringComparison.Ordinal)];
            Assert.Contains("Assert-DataPartition $p", block);
        }
        Assert.Contains("Test-VolumeEncrypted $letter", bridge);
        Assert.Contains("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", guards);
        Assert.Contains("[int]$Partition.MbrType -eq 7", guards);
        Assert.Contains("BitLocker volume cannot be deleted", delete);
        Assert.Contains("Recovery deletion whitelist mismatch", delete);
        Assert.Contains("Image staging requires the original recovery partition", bridge);
        Assert.Contains("New recovery partition type is unexpected", bridge);
    }
}
