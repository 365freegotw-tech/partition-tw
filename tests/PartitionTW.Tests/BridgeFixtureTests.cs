using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PartitionTW.Core;

namespace PartitionTW.Tests;

public class BridgeFixtureTests
{
    private const ulong G = PartitionRules.GiB;

    private static string FixturePath(string name = "win11-26h2-bridge-read.json")
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PartitionTW.slnx")))
            directory = directory.Parent;
        return Path.Combine(directory!.FullName, "tests", "fixtures", name);
    }

    [Fact]
    public void Win1126H2FixtureWithUtf8BomDeserializesAllDisksAndPartitions()
    {
        var bytes = File.ReadAllBytes(FixturePath());
        Assert.True(bytes.AsSpan().StartsWith("\uFEFF"u8), "Fixture must retain the original UTF-8 BOM.");

        var rawStringWithBom = Encoding.UTF8.GetString(bytes);
        Assert.Equal('\uFEFF', rawStringWithBom[0]);

        foreach (var snapshot in new[] { StorageSnapshot.FromJson(bytes), StorageSnapshot.FromJson(rawStringWithBom) })
        {
            Assert.Equal(2, snapshot.Disks.Count);
            Assert.Equal(6, snapshot.Partitions.Count);
            Assert.Equal(['C', 'D', 'E', 'F', 'R'], snapshot.UsedLetters);
            Assert.Equal('G', PartitionRules.AvailableLetters(snapshot)[0]);

            var disk1 = Assert.Single(snapshot.Disks, d => d.Number == 1);
            Assert.Equal(268435456000UL, disk1.Size);
            Assert.Equal(PartitionStyle.Gpt, disk1.Style);
            Assert.Equal("File Backed Virtual", disk1.BusType);
            Assert.False(disk1.IsDynamic || disk1.IsStorageSpaces || disk1.IsRaid || disk1.IsOffline || disk1.IsReadOnly);

            var disk0 = Assert.Single(snapshot.Disks, d => d.Number == 0);
            Assert.Equal(85899345920UL, disk0.Size);
            Assert.Equal(PartitionStyle.Gpt, disk0.Style);
            Assert.Equal("SATA", disk0.BusType);
            Assert.False(disk0.IsDynamic || disk0.IsStorageSpaces || disk0.IsRaid || disk0.IsOffline || disk0.IsReadOnly);

            var d1p1 = Assert.Single(snapshot.Partitions, p => p.DiskNumber == 1 && p.Number == 1);
            Assert.Null(d1p1.Letter);
            Assert.Equal("", d1p1.FileSystem);
            Assert.Equal("", d1p1.Label);
            Assert.Equal(0, d1p1.MbrType);
            Assert.Equal("{e3c9e316-0b5c-4db8-817d-f92df00215ae}", d1p1.GptType);

            var d1p2 = Assert.Single(snapshot.Partitions, p => p.DiskNumber == 1 && p.Number == 2);
            Assert.Equal('R', d1p2.Letter);
            Assert.Equal("NTFS", d1p2.FileSystem);
            Assert.Equal("TestR", d1p2.Label);
            Assert.Equal(0, d1p2.MbrType);
            Assert.False(d1p2.IsEncrypted);

            var d0p1 = Assert.Single(snapshot.Partitions, p => p.DiskNumber == 0 && p.Number == 1);
            Assert.Null(d0p1.Letter);
            Assert.Equal("FAT32", d0p1.FileSystem);
            Assert.Equal("SYSTEM", d0p1.Label);
            Assert.Equal("{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", d0p1.GptType);

            var d0p2 = Assert.Single(snapshot.Partitions, p => p.DiskNumber == 0 && p.Number == 2);
            Assert.Null(d0p2.Letter);
            Assert.Equal("", d0p2.FileSystem);
            Assert.Equal("{e3c9e316-0b5c-4db8-817d-f92df00215ae}", d0p2.GptType);

            var d0p3 = Assert.Single(snapshot.Partitions, p => p.DiskNumber == 0 && p.Number == 3);
            Assert.Equal('C', d0p3.Letter);
            Assert.Equal("NTFS", d0p3.FileSystem);
            Assert.Equal("Windows", d0p3.Label);
            Assert.True(d0p3.IsBoot);
            Assert.True(d0p3.IsPageFile);
            Assert.False(d0p3.IsEncrypted);

            var d0p4 = Assert.Single(snapshot.Partitions, p => p.DiskNumber == 0 && p.Number == 4);
            Assert.Null(d0p4.Letter);
            Assert.Equal("NTFS", d0p4.FileSystem);
            Assert.Equal("{de94bba4-06d1-4d40-a16a-bfd50179d6ac}", d0p4.GptType);
            Assert.False(d0p4.IsPrimary);
        }
    }

    [Fact]
    public void Win1126H2FixtureTargetSelectionAndOperationsMatchEveryPartition()
    {
        var snapshot = StorageSnapshot.FromJson(File.ReadAllBytes(FixturePath()));
        var createTargets = PartitionRules.Targets(snapshot, Operation.Create, 'C');
        var expandTargets = PartitionRules.Targets(snapshot, Operation.Expand, 'C');
        var formatTargets = PartitionRules.Targets(snapshot, Operation.Format, 'C');
        var deleteTargets = PartitionRules.Targets(snapshot, Operation.Delete, 'C');

        bool SelectableIn(IReadOnlyList<TargetChoice> list, int disk, int part) =>
            list.Single(t => !t.IsFree && t.DiskNumber == disk && t.PartitionNumber == part).IsSelectable;

        // 1. Disk 1, Partition 1: MSR ({e3c9e316-0b5c-4db8-817d-f92df00215ae}) -> cannot be selected for any operation
        var d1Msr = snapshot.Partitions.Single(p => p.DiskNumber == 1 && p.Number == 1);
        Assert.Equal("{e3c9e316-0b5c-4db8-817d-f92df00215ae}", d1Msr.GptType);
        foreach (var (op, list) in new[] { (Operation.Create, createTargets), (Operation.Expand, expandTargets), (Operation.Format, formatTargets), (Operation.Delete, deleteTargets) })
        {
            Assert.False(PartitionRules.CanSelect(d1Msr, op, 'C'));
            Assert.False(SelectableIn(list, 1, 1));
            Assert.False(PartitionRules.Check(snapshot, new(op, 1, 1, op is Operation.Delete or Operation.Format ? 0 : G, Letter: 'G'), 'C').Allowed);
        }

        // 2. Disk 1, Partition 2: R (TestR, NTFS) -> can be selected for split (Create), merge (Expand), Format, and Delete
        var rDrive = snapshot.Partitions.Single(p => p.DiskNumber == 1 && p.Number == 2);
        Assert.Equal('R', rDrive.Letter);
        Assert.Equal("TestR", rDrive.Label);
        Assert.Equal("NTFS", rDrive.FileSystem);
        foreach (var (op, list) in new[] { (Operation.Create, createTargets), (Operation.Expand, expandTargets), (Operation.Format, formatTargets), (Operation.Delete, deleteTargets) })
        {
            Assert.True(PartitionRules.CanSelect(rDrive, op, 'C'));
            Assert.True(SelectableIn(list, 1, 2));
            Assert.True(PartitionRules.Check(snapshot, new(op, 1, 2, op is Operation.Delete or Operation.Format ? 0 : 10 * G, Letter: 'G'), 'C').Allowed);
        }

        // 3. Disk 0, Partition 1: EFI ({c12a7328-f81f-11d2-ba4b-00a0c93ec93b}) -> cannot be selected for any operation
        var d0Efi = snapshot.Partitions.Single(p => p.DiskNumber == 0 && p.Number == 1);
        Assert.Equal("{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", d0Efi.GptType);
        foreach (var (op, list) in new[] { (Operation.Create, createTargets), (Operation.Expand, expandTargets), (Operation.Format, formatTargets), (Operation.Delete, deleteTargets) })
        {
            Assert.False(PartitionRules.CanSelect(d0Efi, op, 'C'));
            Assert.False(SelectableIn(list, 0, 1));
            Assert.False(PartitionRules.Check(snapshot, new(op, 0, 1, op is Operation.Delete or Operation.Format ? 0 : 10 * PartitionRules.MiB, Letter: 'G'), 'C').Allowed);
        }

        // 4. Disk 0, Partition 2: MSR ({e3c9e316-0b5c-4db8-817d-f92df00215ae}) -> cannot be selected for any operation
        var d0Msr = snapshot.Partitions.Single(p => p.DiskNumber == 0 && p.Number == 2);
        Assert.Equal("{e3c9e316-0b5c-4db8-817d-f92df00215ae}", d0Msr.GptType);
        foreach (var (op, list) in new[] { (Operation.Create, createTargets), (Operation.Expand, expandTargets), (Operation.Format, formatTargets), (Operation.Delete, deleteTargets) })
        {
            Assert.False(PartitionRules.CanSelect(d0Msr, op, 'C'));
            Assert.False(SelectableIn(list, 0, 2));
            Assert.False(PartitionRules.Check(snapshot, new(op, 0, 2, op is Operation.Delete or Operation.Format ? 0 : 10 * PartitionRules.MiB, Letter: 'G'), 'C').Allowed);
        }

        // 5. Disk 0, Partition 3: C (Windows, NTFS) -> can ONLY be selected for split (Create) and merge (Expand), NOT Format or Delete
        var cDrive = snapshot.Partitions.Single(p => p.DiskNumber == 0 && p.Number == 3);
        Assert.Equal('C', cDrive.Letter);
        Assert.Equal("NTFS", cDrive.FileSystem);
        Assert.True(PartitionRules.CanSelect(cDrive, Operation.Create, 'C'));
        Assert.True(SelectableIn(createTargets, 0, 3));
        Assert.True(PartitionRules.Check(snapshot, new(Operation.Create, 0, 3, 10 * G, Letter: 'G'), 'C').Allowed);

        Assert.True(PartitionRules.CanSelect(cDrive, Operation.Expand, 'C'));
        Assert.True(SelectableIn(expandTargets, 0, 3));

        Assert.False(PartitionRules.CanSelect(cDrive, Operation.Format, 'C'));
        Assert.False(SelectableIn(formatTargets, 0, 3));
        Assert.False(PartitionRules.Check(snapshot, new(Operation.Format, 0, 3, 0), 'C').Allowed);

        Assert.False(PartitionRules.CanSelect(cDrive, Operation.Delete, 'C'));
        Assert.False(SelectableIn(deleteTargets, 0, 3));
        Assert.False(PartitionRules.Check(snapshot, new(Operation.Delete, 0, 3, 0), 'C').Allowed);

        // 6. Disk 0, Partition 4: Recovery ({de94bba4-06d1-4d40-a16a-bfd50179d6ac}) -> cannot be selected for any operation
        var d0Recovery = snapshot.Partitions.Single(p => p.DiskNumber == 0 && p.Number == 4);
        Assert.Equal("{de94bba4-06d1-4d40-a16a-bfd50179d6ac}", d0Recovery.GptType);
        foreach (var (op, list) in new[] { (Operation.Create, createTargets), (Operation.Expand, expandTargets), (Operation.Format, formatTargets), (Operation.Delete, deleteTargets) })
        {
            Assert.False(PartitionRules.CanSelect(d0Recovery, op, 'C'));
            Assert.False(SelectableIn(list, 0, 4));
            Assert.False(PartitionRules.Check(snapshot, new(op, 0, 4, op is Operation.Delete or Operation.Format ? 0 : 10 * PartitionRules.MiB, Letter: 'G'), 'C').Allowed);
        }
    }

    [Theory]
    [InlineData("\"Gpt\"", PartitionStyle.Gpt)]
    [InlineData("\"GPT\"", PartitionStyle.Gpt)]
    [InlineData("\"gpt\"", PartitionStyle.Gpt)]
    [InlineData("2", PartitionStyle.Gpt)]
    [InlineData("\"2\"", PartitionStyle.Gpt)]
    [InlineData("\"Mbr\"", PartitionStyle.Mbr)]
    [InlineData("\"MBR\"", PartitionStyle.Mbr)]
    [InlineData("\"mbr\"", PartitionStyle.Mbr)]
    [InlineData("1", PartitionStyle.Mbr)]
    [InlineData("\"1\"", PartitionStyle.Mbr)]
    [InlineData("\"Other\"", PartitionStyle.Other)]
    [InlineData("\"other\"", PartitionStyle.Other)]
    [InlineData("0", PartitionStyle.Other)]
    [InlineData("\"0\"", PartitionStyle.Other)]
    [InlineData("\"RAW\"", PartitionStyle.Other)]
    [InlineData("\"Unknown\"", PartitionStyle.Other)]
    [InlineData("99", PartitionStyle.Other)]
    [InlineData("-1", PartitionStyle.Other)]
    [InlineData("\"\"", PartitionStyle.Other)]
    [InlineData("null", PartitionStyle.Other)]
    public void PartitionStyleDeserializesCaseInsensitiveStringsNumbersAndUnknownToOther(string rawStyle, PartitionStyle expected)
    {
        var json = "\uFEFF" + $$"""{"Disks":[{"Number":0,"Size":1073741824,"Style":{{rawStyle}},"BusType":"SATA","IsDynamic":false,"IsStorageSpaces":false,"IsRaid":false,"IsOffline":false,"IsReadOnly":false}],"Partitions":[]}""";
        var snapshot = StorageSnapshot.FromJson(json);
        Assert.Equal(expected, Assert.Single(snapshot.Disks).Style);
    }

    [Fact]
    public void StorageJsonIncludesJsonStringEnumConverterAndBitLockerOnlyChecksLetterVolumes()
    {
        Assert.Contains(StorageJson.Options.Converters, c => c is JsonStringEnumConverter);
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PartitionTW.slnx")))
            directory = directory.Parent;
        var bridge = File.ReadAllText(Path.Combine(directory!.FullName, "src", "PartitionTW.Worker", "Storage", "StorageBridge.ps1"));
        Assert.Contains("'read-safety'", bridge);
        Assert.Contains("'read-limits'", bridge);
        Assert.True(bridge.IndexOf("'read-safety'", StringComparison.Ordinal) < bridge.IndexOf("'read-limits'", StringComparison.Ordinal));
        Assert.Contains("Get-BitLockerVolume", bridge);
        Assert.Contains("Win32_EncryptableVolume", bridge);
    }

    [Fact]
    public void Cp950OutputIsNotUsedToDecideDirtyState()
    {
        var cp950 = File.ReadAllBytes(FixturePath("fsutil-cp950-clean.bin"));
        Assert.Equal(Convert.FromHexString("bacfbad0b0cf202d20523a20a5bcc5dca7f30d0a"), cp950);
        Assert.Throws<DecoderFallbackException>(() => new UTF8Encoding(false, true).GetString(cp950));
        var root = Directory.GetParent(FixturePath())!.Parent!.Parent!.FullName;
        var bridge = File.ReadAllText(Path.Combine(root, "src", "PartitionTW.Worker", "Storage", "StorageBridge.ps1"));
        var provider = File.ReadAllText(Path.Combine(root, "src", "PartitionTW.Worker", "Storage", "WindowsStorageProvider.cs"));
        Assert.Contains("Get-CimInstance Win32_Volume", bridge);
        Assert.Contains("DirtyBitSet", bridge);
        Assert.DoesNotContain("fsutil", bridge, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DeviceIoControl", provider);

        var snapshot = StorageSnapshot.FromJson(File.ReadAllBytes(FixturePath()));
        var r = snapshot.Partitions.Single(p => p.Letter == 'R');
        foreach (var output in new[] { cp950, Encoding.ASCII.GetBytes("Volume - R: is NOT Dirty\r\n"), [byte.Parse("FF", System.Globalization.NumberStyles.HexNumber)] })
        {
            Assert.NotEmpty(output);
            Assert.True(PartitionRules.Check(snapshot, new(Operation.Create, 1, 2, 10 * G, Letter: 'S'), 'C').Allowed);
            Assert.False(PartitionRules.Check(snapshot with { Partitions = snapshot.Partitions.Select(p => p == r ? p with { IsDirty = true } : p).ToArray() }, new(Operation.Create, 1, 2, 10 * G, Letter: 'S'), 'C').Allowed);
        }
    }

    [Fact]
    public void GetPartitionNumbersProduceAlignedCreateGeometryInsideFreeSpace()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FixturePath("new-before-partitions.json")).TrimStart('\uFEFF'));
        var r = document.RootElement.EnumerateArray().Single(p => p.GetProperty("DiskNumber").GetInt32() == 1 && p.GetProperty("PartitionNumber").GetInt32() == 2);
        var offset = r.GetProperty("Offset").GetUInt64() + r.GetProperty("Size").GetUInt64();
        Assert.Equal(214765142016UL, offset);
        var snapshot = StorageSnapshot.FromJson(File.ReadAllBytes(FixturePath()));
        var request = new OperationRequest(Operation.Create, 1, 0, 10737418240UL, offset, Letter: 'S');
        var check = PartitionRules.Check(snapshot, request, 'C');
        Assert.True(check.Allowed, check.Reason);
        Assert.Equal(offset, check.TargetOffset);
        Assert.Equal(0UL, check.TargetOffset % PartitionRules.MiB);
        Assert.Equal(0UL, request.Bytes % PartitionRules.MiB);
        Assert.Contains(PartitionRules.FreeSpaces(snapshot, 1), free => check.TargetOffset >= free.Offset && check.TargetOffset + request.Bytes <= free.Offset + free.Size);
    }
}
