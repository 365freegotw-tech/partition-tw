using System.Xml.Linq;
using PartitionTW.Core;
using PartitionTW.Platform.Read;

namespace PartitionTW.Tests;

public class AppStaticBoundaryTests
{
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PartitionTW.slnx")))
            directory = directory.Parent;
        return directory!.FullName;
    }

    private static string SourceRoot(string project) => Path.Combine(Root(), "src", project);

    [Fact]
    public void AppManifestUsesCallerTokenWithoutUiAccess()
    {
        var xml = XDocument.Load(Path.Combine(SourceRoot("PartitionTW.App"), "app.manifest"));
        var level = Assert.Single(xml.Descendants(), node => node.Name.LocalName == "requestedExecutionLevel");
        Assert.Equal("asInvoker", (string?)level.Attribute("level"));
        Assert.Equal("false", (string?)level.Attribute("uiAccess"));
    }

    [Theory]
    [InlineData("PartitionTWState")]
    [InlineData("SecureStateDirectory")]
    [InlineData("PartitionTW.Worker.Storage")]
    [InlineData("WindowsMergeDevice")]
    [InlineData("WindowsStorageProvider")]
    [InlineData("OperationRunner")]
    [InlineData("MergeRunner")]
    [InlineData("RecoveryRebuildRunner")]
    [InlineData("DeviceIoControl")]
    [InlineData("CreateFileW")]
    [InlineData("SET_DRIVE_LAYOUT")]
    [InlineData("0x0007C054")]
    [InlineData("LOCK_VOLUME")]
    [InlineData("DISMOUNT_VOLUME")]
    [InlineData("--resume")]
    public void AppSourceHasNoElevatedStorageOrLegacyCli(string token)
    {
        var files = Directory.EnumerateFiles(SourceRoot("PartitionTW.App"), "*", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(name => name is "bin" or "obj"))
            .Where(path => Path.GetExtension(path) is ".cs" or ".csproj" or ".xaml");
        foreach (var path in files)
            Assert.DoesNotContain(token, File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppDoesNotReferenceTheWorkerOrEmbedScripts()
    {
        var directory = SourceRoot("PartitionTW.App");
        var references = XDocument.Load(Path.Combine(directory, "PartitionTW.App.csproj")).Descendants("ProjectReference")
            .Select(x => ((string)x.Attribute("Include")!).Replace('\\', '/').Split('/').Last());
        Assert.All(references, name => Assert.Contains(name, new[] { "PartitionTW.Core.csproj", "PartitionTW.Platform.Read.csproj" }));
        var source = File.ReadAllText(Path.Combine(directory, "PartitionTW.App.csproj"));
        Assert.DoesNotContain("EmbeddedResource", source);
        Assert.DoesNotContain("*.ps1", source);
    }

    [Fact]
    public void MediumReaderOpensOnlyZeroAccessDiskHandlesAndUsesReadControls()
    {
        var source = File.ReadAllText(Path.Combine(SourceRoot("PartitionTW.Platform.Read"), "MediumDiskReader.cs"));
        Assert.Contains("CreateFileW($@\"\\\\.\\PhysicalDrive{number}\", 0,", source);
        Assert.Contains("ReadControl(handle, GetGeometry,", source);
        Assert.Contains("ReadControl(handle, GetLayout,", source);
        Assert.Contains("GetGeometry = 0x000700A0, GetLayout = 0x00070050", source);
        Assert.DoesNotContain("WriteFile", source);
        Assert.DoesNotContain("PartitionTWState", source);
    }

    [Fact]
    public void MsixHasOneB0ApplicationEntryAndTwoRestrictedCapabilities()
    {
        var doc = XDocument.Load(Path.Combine(Root(), "build", "msix", "AppxManifest.xml"));
        var app = Assert.Single(doc.Descendants(), node => node.Name.LocalName == "Application");
        Assert.Equal("PartitionTW.App.exe", (string?)app.Attribute("Executable"));
        Assert.Equal("Windows.FullTrustApplication", (string?)app.Attribute("EntryPoint"));
        Assert.Equal(new[] { "allowElevation", "runFullTrust" }, doc.Descendants().Where(node => node.Name.LocalName == "Capability")
            .Select(node => (string?)node.Attribute("Name")).Order());
        Assert.DoesNotContain(doc.Descendants(), node => node.Name.LocalName is "Extensions" or "ExecutionAlias");
    }

    [Fact]
    public void GptNameEndsAtTheFirstNullEvenWhenTrailingBytesAreNonzero()
    {
        var bytes = GptLayout();
        System.Text.Encoding.Unicode.GetBytes("Basic data partition\0trailing").CopyTo(bytes, 48 + 72);
        var layout = ReadOnlyDiskLayout.Parse(bytes, 0, 16384);
        Assert.Equal(PartitionStyle.Gpt, layout.Style);
        Assert.Equal("Basic data partition", Assert.Single(layout.Parts).Label);
    }

    [Fact]
    public void LayoutParserRejectsTruncatedEntries()
    {
        var bytes = new byte[48];
        BitConverter.GetBytes(1).CopyTo(bytes, 4);
        Assert.Throws<InvalidDataException>(() => ReadOnlyDiskLayout.Parse(bytes, 0, 16384));
    }

    [Fact]
    public void GptPartitionAnchorMustMatchEvenWhenGeometryIsUnchanged()
    {
        var id = Guid.NewGuid();
        var partition = Assert.Single(ReadOnlyDiskLayout.Parse(GptLayout(), 0, 16384).Parts);
        var disk = new DiskInfo(0, 16384, PartitionStyle.Gpt, "", false, false, false, false, false);
        var request = new WorkerRequest(1, "execute", "en", Guid.NewGuid().ToString("N"), new(0), new(1, 4096, 8192, id));
        Assert.Null(WorkerPlanner.CheckAnchors(request, new([disk], [partition with { PartitionGuid = id }]), null));
        Assert.Equal(WorkerPlanner.LayoutChanged, WorkerPlanner.CheckAnchors(request, new([disk], [partition]), null));
    }

    private static byte[] GptLayout()
    {
        var bytes = new byte[48 + 144];
        BitConverter.GetBytes(1).CopyTo(bytes, 0);
        BitConverter.GetBytes(1).CopyTo(bytes, 4);
        BitConverter.GetBytes(4096L).CopyTo(bytes, 48 + 8);
        BitConverter.GetBytes(8192L).CopyTo(bytes, 48 + 16);
        BitConverter.GetBytes(1).CopyTo(bytes, 48 + 24);
        return bytes;
    }
}
