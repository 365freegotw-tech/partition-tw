using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PartitionTW.Tests;

// Static red lines for the elevated worker: no network, no shell, administrator manifest, translations present.
public class WorkerStaticTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PartitionTW.slnx"))) dir = dir.Parent;
        return dir!.FullName;
    }
    private static string WorkerDir => Path.Combine(Root(), "src", "PartitionTW.Worker");
    private static IEnumerable<string> WorkerSources() => Directory.EnumerateFiles(WorkerDir, "*.*", SearchOption.AllDirectories)
        .Where(x => !x.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));

    public static IEnumerable<object[]> Forbidden() =>
        new[] { "https://", "http://", "UseShellExecute", "System.Net.Http", "System.Net.Sockets", "WebClient", "HttpClient", "Process.Start",
            "NamedPipeServerStream", "explorer.exe", "mailto:" }.Select(x => new object[] { x });

    [Theory, MemberData(nameof(Forbidden))]
    public void WorkerSourceHasNoNetworkOrShell(string token)
    {
        foreach (var file in WorkerSources())
            Assert.False(File.ReadAllText(file).Contains(token, StringComparison.OrdinalIgnoreCase), $"{Path.GetFileName(file)} contains {token}");
    }

    [Fact]
    public void HiddenVolumeLockChecksGeometryBeforeLockAndDismount()
    {
        var source = File.ReadAllText(Path.Combine(WorkerDir, "Storage", "WindowsMergeDevice.cs"));
        var method = source.Split("public IDisposable LockAndDismountPartition(")[1].Split("private bool Matches(")[0];
        Assert.Contains("VolumeDiskExtents = 0x00560000", source);
        Assert.Contains("LockVolume = 0x00090018, DismountVolume = 0x00090020", source);
        Assert.Contains(@"\\?\GLOBALROOT\Device\Harddisk{disk}\Partition{partitionNumber}", source);
        Assert.Contains("disk < 0 || partitionNumber < 1", method);
        var query = method.IndexOf("Matches(path,", StringComparison.Ordinal);
        var recheck = method.IndexOf("SingleExtent(handle,", StringComparison.Ordinal);
        var locked = method.IndexOf("Control(handle, LockVolume", StringComparison.Ordinal);
        var dismounted = method.IndexOf("Control(handle, DismountVolume", StringComparison.Ordinal);
        Assert.True(query >= 0 && query < recheck && recheck < locked && locked < dismounted);
        Assert.Contains("count != 1", source);
        Assert.Contains("extentDisk != (uint)disk || offset != expectedOffset || size != expectedSize", method);
    }

    [Fact]
    public void StagedWinReFlushUsesFlushFileBuffersOnTheOnlineSystemVolumeWithoutLocking()
    {
        var source = File.ReadAllText(Path.Combine(WorkerDir, "Storage", "StagedWinReFlush.cs"));
        var method = source.Split("public static string Flush(")[1].Split("private static void Fail(")[0];
        Assert.Contains("GenericWrite = 0x40000000, ShareRead = 1, ShareWrite = 2, ShareDelete = 4, OpenExisting = 3", source);
        Assert.Contains("private static extern bool FlushFileBuffers(SafeFileHandle handle);", source);
        Assert.Contains("Path.Combine(systemDirectory, \"Recovery\", \"winre.wim\")", method);
        Assert.Contains("$@\"\\\\.\\{drive}:\"", method);
        // Online volume: never locked or dismounted, never opened with an exclusive share mode.
        Assert.DoesNotContain("0x00090018", source);
        Assert.DoesNotContain("0x00090020", source);
        Assert.DoesNotContain("DeviceIoControl", source);
        Assert.Contains("CreateFile(path, GenericWrite, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero)", method);
        // File flush first, then the mandatory volume flush; a failed volume open or flush throws.
        var fileFlush = method.IndexOf("FlushFileBuffers(handle)", StringComparison.Ordinal);
        var volumeOpen = method.IndexOf("CreateFile(path,", StringComparison.Ordinal);
        var volumeFlush = method.IndexOf("FlushFileBuffers(volume)", StringComparison.Ordinal);
        Assert.True(fileFlush >= 0 && fileFlush < volumeOpen && volumeOpen < volumeFlush);
        Assert.Contains("if (volume.IsInvalid) Fail(", method);
        Assert.Contains("if (!FlushFileBuffers(volume)) Fail(", method);
        Assert.Contains("if (!FlushFileBuffers(handle)) Fail(", method);
        // Only "write access refused" (read-only attribute, ACL, share mode) skips the file flush; anything else throws.
        Assert.Contains("error is not (AccessDenied or SharingViolation)", method);
        Assert.Contains("public string FlushStagedWinRe() => StagedWinReFlush.Flush(Environment.SystemDirectory);",
            File.ReadAllText(Path.Combine(WorkerDir, "Storage", "WindowsStorageProvider.cs")));
    }

    [Fact]
    public void RecoveryRegisterFlushesTheCopyBeforeSetReImage()
    {
        var bridge = File.ReadAllText(Path.Combine(WorkerDir, "Storage", "StorageBridge.ps1"));
        var register = bridge.Split("'recovery-register' {")[1].Split("'scan' {")[0];
        var copy = register.IndexOf("Copy-Item -LiteralPath $staged -Destination $copy", StringComparison.Ordinal);
        var open = register.IndexOf("[IO.FileStream]::new($copy, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite", StringComparison.Ordinal);
        var flush = register.IndexOf("$stream.Flush($true)", StringComparison.Ordinal);
        var setReImage = register.IndexOf("/setreimage", StringComparison.Ordinal);
        Assert.True(copy >= 0 && copy < open && open < flush && flush < setReImage);
    }

    [Fact]
    public void ManifestRequiresAdministratorWithoutUiAccess()
    {
        var doc = XDocument.Load(Path.Combine(WorkerDir, "app.manifest"));
        var level = Assert.Single(doc.Descendants(), x => x.Name.LocalName == "requestedExecutionLevel");
        Assert.Equal("requireAdministrator", (string?)level.Attribute("level"));
        Assert.Equal("false", (string?)level.Attribute("uiAccess"));
        Assert.Contains(doc.Descendants().Where(x => x.Name.LocalName == "assemblyIdentity"),
            x => (string?)x.Attribute("name") == "Microsoft.Windows.Common-Controls" && (string?)x.Attribute("version") == "6.0.0.0");
        Assert.DoesNotContain(doc.Descendants(), x => x.Name.LocalName is "dpiAware" or "dpiAwareness");
    }

    [Fact]
    public void ProjectUsesManifestAndTreatsWarningsAsErrors()
    {
        var project = File.ReadAllText(Path.Combine(WorkerDir, "PartitionTW.Worker.csproj"));
        Assert.Contains("<ApplicationManifest>app.manifest</ApplicationManifest>", project);
        Assert.Contains("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", project);
        Assert.Contains("PartitionTW.Worker", File.ReadAllText(Path.Combine(Root(), "PartitionTW.slnx")));
    }

    [Fact]
    public void EveryWorkerAndPlannerTextHasAnEnglishTranslation()
    {
        var resources = File.ReadAllText(Path.Combine(Root(), "src", "PartitionTW.App", "L.cs"));
        var keys = Regex.Matches(resources, "^\\s*\\[\"((?:[^\"\\\\]|\\\\.)*)\"\\]\\s*=", RegexOptions.Multiline).Select(m => Regex.Unescape(m.Groups[1].Value)).ToHashSet();
        var used = new List<string>();
        foreach (var file in WorkerSources().Where(x => x.EndsWith(".cs", StringComparison.Ordinal)))
            used.AddRange(Regex.Matches(File.ReadAllText(file), "L\\.[TF]\\(\"((?:[^\"\\\\]|\\\\.)*)\"").Select(m => Regex.Unescape(m.Groups[1].Value)));
        var planner = File.ReadAllText(Path.Combine(Root(), "src", "PartitionTW.Core", "WorkerPlanner.cs"));
        used.AddRange(Regex.Matches(planner, "new(?:TextLine)?\\(\"((?:[^\"\\\\]|\\\\.)*)\"").Select(m => Regex.Unescape(m.Groups[1].Value)));
        Assert.NotEmpty(used);
        var missing = used.Where(x => !keys.Contains(x)).Distinct().ToArray();
        Assert.True(missing.Length == 0, "Missing translations: " + string.Join(" | ", missing));
    }

    [Fact]
    public void UserTextHasNoRawExceptionNames()
    {
        foreach (var file in WorkerSources().Where(x => x.EndsWith(".cs", StringComparison.Ordinal)))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), "L\\.[TF]\\(\"([^\"]*)\""))
                Assert.DoesNotMatch("Exception|HRESULT|0x[0-9A-Fa-f]{8}", m.Groups[1].Value);
    }

    [Fact]
    public void StatePlanningLivesInCoreNotInTheApplication()
    {
        // The application must never contain the legacy per-user state migration again.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src", "PartitionTW.App"), "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("LegacyMergeMigration", text);
            Assert.DoesNotContain("LegacyUserStateExists", text);
        }
    }
}
