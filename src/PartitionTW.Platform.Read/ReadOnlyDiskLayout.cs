using System.Text;
using PartitionTW.Core;

namespace PartitionTW.Platform.Read;

internal static class ReadOnlyDiskLayout
{
    public static (PartitionStyle Style, Guid? Id, PartitionInfo[] Parts) Parse(ReadOnlySpan<byte> data, int disk, ulong diskSize)
    {
        const int header = 48, entrySize = 144;
        if (data.Length < header) throw new InvalidDataException();
        var count = BitConverter.ToUInt32(data[4..]);
        if (count > (data.Length - header) / entrySize) throw new InvalidDataException();
        var style = BitConverter.ToInt32(data) switch { 0 => PartitionStyle.Mbr, 1 => PartitionStyle.Gpt, _ => PartitionStyle.Other };
        Guid? id = style == PartitionStyle.Gpt ? new Guid(data.Slice(8, 16)) : null;
        var parts = new List<PartitionInfo>();
        for (var i = 0; i < count; i++)
        {
            var entry = data.Slice(header + i * entrySize, entrySize);
            var offset = BitConverter.ToUInt64(entry[8..]);
            var size = BitConverter.ToUInt64(entry[16..]);
            if (size == 0) continue;
            if (offset > diskSize || size > diskSize - offset) throw new InvalidDataException();
            var number = BitConverter.ToInt32(entry[24..]);
            var gpt = style == PartitionStyle.Gpt;
            var type = gpt ? new Guid(entry.Slice(32, 16)).ToString() : "";
            var attributes = gpt ? BitConverter.ToUInt64(entry[64..]) : 0;
            var label = gpt ? GptName(entry.Slice(72, 72)) : "";
            parts.Add(new(disk, number, offset, size, null, "", label, 0, type, gpt ? 0 : entry[32],
                IsSystem: false, IsBoot: false, IsHidden: (attributes & (1UL << 62)) != 0,
                IsReadOnly: (attributes & (1UL << 60)) != 0, IsOffline: false,
                NoDefaultDriveLetter: (attributes & (1UL << 63)) != 0, IsActive: !gpt && entry[33] != 0,
                IsOem: false, IsDirty: false, IsEncrypted: false, SupportedMin: 0, SupportedMax: 0,
                IsPrimary: true, PartitionGuid: gpt ? new Guid(entry.Slice(48, 16)) : null, GptAttributes: attributes));
        }
        return (style, id, parts.ToArray());
    }

    private static string GptName(ReadOnlySpan<byte> field)
    {
        var name = Encoding.Unicode.GetString(field);
        var end = name.IndexOf('\0');
        return end < 0 ? name : name[..end];
    }
}
