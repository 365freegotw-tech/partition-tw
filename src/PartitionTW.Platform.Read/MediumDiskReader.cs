using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PartitionTW.Core;

namespace PartitionTW.Platform.Read;

// Inventory and display metadata only. Eligibility and write limits come exclusively from the Worker.
public static class MediumDiskReader
{
    private const string Storage = @"root\Microsoft\Windows\Storage";
    private const uint GetGeometry = 0x000700A0, GetLayout = 0x00070050;
    public const string ReadUnavailable = "unavailable";

    public static StorageSnapshot Read(CancellationToken token, int? diskNumber = null)
    {
        var legacy = Query(@"root\CIMV2", "SELECT Index, Model, Size FROM Win32_DiskDrive", token);
        var modern = Query(Storage, "SELECT Number, FriendlyName, Size, PartitionStyle, IsOffline, IsReadOnly FROM MSFT_Disk", token);
        var partitions = Query(Storage, "SELECT DiskNumber, PartitionNumber, Offset, Size, DriveLetter, GptType, MbrType, IsBoot, IsSystem, IsHidden, IsReadOnly, IsOffline, NoDefaultDriveLetter FROM MSFT_Partition", token);
        var drives = DriveInfo.GetDrives().Where(x => x.Name.Length > 0 && char.IsAsciiLetter(x.Name[0])).ToDictionary(x => x.Name[0]);
        var disks = new List<DiskInfo>();
        var parts = new List<PartitionInfo>();
        List<Dictionary<string, object?>>? fallback = null;
        foreach (var number in legacy.Select(x => Number(x, "Index")).Concat(modern.Select(x => Number(x, "Number"))).Distinct().Where(number => diskNumber is null || number == diskNumber).Order())
        {
            token.ThrowIfCancellationRequested();
            var basic = legacy.FirstOrDefault(x => Number(x, "Index") == number);
            var rich = modern.FirstOrDefault(x => Number(x, "Number") == number);
            var size = U64(rich, "Size");
            if (size == 0) size = U64(basic, "Size");
            var model = Text(rich, "FriendlyName");
            if (string.IsNullOrWhiteSpace(model)) model = Text(basic, "Model");
            var style = Number(rich, "PartitionStyle") switch { 1 => PartitionStyle.Mbr, 2 => PartitionStyle.Gpt, _ => PartitionStyle.Other };
            var rows = partitions.Where(x => Number(x, "DiskNumber") == number).ToArray();
            var disk = new DiskInfo(number, size, style, "", false, false, false, Flag(rich, "IsOffline"), Flag(rich, "IsReadOnly"), Model: model);
            using var handle = CreateFileW($@"\\.\PhysicalDrive{number}", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                var geometry = new byte[256];
                if (ReadControl(handle, GetGeometry, geometry, out var count) && count >= 32)
                    disk = disk with { Size = BitConverter.ToUInt64(geometry, 24) };
                var layout = new byte[48 + 144 * 4096];
                if (ReadControl(handle, GetLayout, layout, out count))
                {
                    try
                    {
                        var parsed = ReadOnlyDiskLayout.Parse(layout.AsSpan(0, count), number, disk.Size);
                        disks.Add(disk with { Style = parsed.Style, GptDiskId = parsed.Id });
                        parts.AddRange(parsed.Parts.Select(p => Decorate(p, rows.FirstOrDefault(x => U64(x, "Offset") == p.Offset && U64(x, "Size") == p.Size), drives)));
                        continue;
                    }
                    catch (InvalidDataException) { }
                }
            }
            if (rows.Length == 0)
            {
                fallback ??= Query(@"root\CIMV2", "SELECT DiskIndex, Index, StartingOffset, Size, PrimaryPartition FROM Win32_DiskPartition", token);
                var older = fallback.Where(x => Number(x, "DiskIndex") == number && U64(x, "Size") > 0).ToArray();
                if (older.Length > 0)
                {
                    disks.Add(disk);
                    parts.AddRange(older.Select(x => new PartitionInfo(number, Number(x, "Index") + 1, U64(x, "StartingOffset"), U64(x, "Size"),
                        null, "", "", 0, "", 0, false, false, false, false, false, false, false, false, false, false, 0, 0,
                        IsPrimary: Flag(x, "PrimaryPartition"))));
                    continue;
                }
            }
            disks.Add(disk with { ProbeError = rows.Length == 0 ? ReadUnavailable : null });
            parts.AddRange(rows.Select(x => Decorate(new(number, Number(x, "PartitionNumber"), U64(x, "Offset"), U64(x, "Size"),
                null, "", "", 0, Text(x, "GptType"), Number(x, "MbrType"), false, false, false, false, false, false, false, false, false, false, 0, 0), x, drives)));
        }
        return new(disks, parts, drives.Keys.ToArray(), false);
    }

    private static PartitionInfo Decorate(PartitionInfo p, Dictionary<string, object?>? row, Dictionary<char, DriveInfo> drives)
    {
        var value = Text(row, "DriveLetter");
        var letter = value.Length == 1 && char.IsAsciiLetter(value[0]) ? char.ToUpperInvariant(value[0]) : (char?)null;
        p = p with
        {
            Letter = letter, IsSystem = Flag(row, "IsSystem"), IsBoot = Flag(row, "IsBoot"),
            IsHidden = p.IsHidden || Flag(row, "IsHidden"), IsReadOnly = p.IsReadOnly || Flag(row, "IsReadOnly"),
            IsOffline = Flag(row, "IsOffline"), NoDefaultDriveLetter = p.NoDefaultDriveLetter || Flag(row, "NoDefaultDriveLetter")
        };
        if (letter is char c && drives.TryGetValue(c, out var drive))
        {
            try { p = p with { FileSystem = drive.DriveFormat, Label = drive.VolumeLabel, FreeBytes = (ulong)drive.TotalFreeSpace }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return p;
    }

    private static List<Dictionary<string, object?>> Query(string scope, string wql, CancellationToken token)
    {
        var results = new List<Dictionary<string, object?>>();
        try
        {
            using var search = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(wql), new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(4), ReturnImmediately = true });
            using var rows = search.Get();
            foreach (ManagementBaseObject row in rows)
            {
                using (row)
                {
                    token.ThrowIfCancellationRequested();
                    results.Add(row.Properties.Cast<PropertyData>().ToDictionary(p => p.Name, p => (object?)p.Value));
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException) { }
        return results;
    }

    private static object? Value(Dictionary<string, object?>? row, string key) => row?.GetValueOrDefault(key);
    private static string Text(Dictionary<string, object?>? row, string key) => Value(row, key)?.ToString() ?? "";
    private static int Number(Dictionary<string, object?>? row, string key) => Convert.ToInt32(Value(row, key));
    private static ulong U64(Dictionary<string, object?>? row, string key) => Convert.ToUInt64(Value(row, key));
    private static bool Flag(Dictionary<string, object?>? row, string key) => Value(row, key) is true;

    private static bool ReadControl(SafeFileHandle handle, uint control, byte[] buffer, out int returned) =>
        DeviceIoControl(handle, control, IntPtr.Zero, 0, buffer, buffer.Length, out returned, IntPtr.Zero);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize, [Out] byte[] buffer, int size, out int returned, IntPtr overlapped);
}
