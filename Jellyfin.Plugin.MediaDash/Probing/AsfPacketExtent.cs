using System;
using System.Buffers.Binary;
using System.IO;

namespace Jellyfin.Plugin.MediaDash.Probing;

/// <summary>Corroborates substantial missing fixed-size packets in a seekable, non-broadcast ASF file.</summary>
internal static class AsfPacketExtent
{
    private static readonly Guid HeaderId = new("75b22630-668e-11cf-a6d9-00aa0062ce6c");
    private static readonly Guid FilePropertiesId = new("8cabdca1-a947-11cf-8ee4-00c00c205365");
    private static readonly Guid DataId = new("75b22636-668e-11cf-a6d9-00aa0062ce6c");

    internal static bool TryGetMajorShortfall(string path, out ulong missing, out ulong expected)
    {
        missing = expected = 0;
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return TryGetMajorShortfall(file, out missing, out expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool TryGetMajorShortfall(Stream file, out ulong missing, out ulong expected)
    {
        missing = expected = 0;
        Span<byte> header = stackalloc byte[30];
        if (file.Length < 30 || file.ReadAtLeast(header, 30, false) != 30 || new Guid(header[..16]) != HeaderId)
        {
            return false;
        }

        var headerEnd = U64(header[16..]);
        var count = U32(header[24..]);
        var length = (ulong)file.Length;
        if (headerEnd is < 30 or > 262144 || headerEnd > length || length - headerEnd < 50 || count is < 1 or > 128)
        {
            return false;
        }

        ulong offset = 30, packetCount = 0, fileSize = 0;
        uint packetSize = 0;
        Guid? fileId = null;
        Span<byte> item = stackalloc byte[24];
        Span<byte> properties = stackalloc byte[80];
        for (var i = 0; i < count; i++)
        {
            if (offset > headerEnd || headerEnd - offset < 24)
            {
                return false;
            }

            file.Position = (long)offset;
            if (file.ReadAtLeast(item, 24, false) != 24)
            {
                return false;
            }

            var size = U64(item[16..]);
            if (size < 24 || size > headerEnd - offset)
            {
                return false;
            }

            if (new Guid(item[..16]) == FilePropertiesId)
            {
                if (fileId.HasValue || size != 104 || file.ReadAtLeast(properties, 80, false) != 80)
                {
                    return false;
                }

                fileId = new Guid(properties[..16]);
                fileSize = U64(properties[16..]);
                packetCount = U64(properties[32..]);
                packetSize = U32(properties[68..]);
                // File Properties: seekable, not broadcast, fixed-size packets.
                // Some FFmpeg muxed ASF files use the all-zero File ID in both objects.
                if (U32(properties[64..]) != 2 || packetCount < 4
                    || packetSize == 0 || packetSize != U32(properties[72..]))
                {
                    return false;
                }
            }

            offset += size;
        }

        file.Position = (long)headerEnd;
        Span<byte> data = stackalloc byte[50];
        if (offset != headerEnd || !fileId.HasValue || file.ReadAtLeast(data, 50, false) != 50
            || new Guid(data[..16]) != DataId || new Guid(data.Slice(24, 16)) != fileId
            || U64(data[40..]) != packetCount || packetCount > (ulong.MaxValue - 50) / packetSize)
        {
            return false;
        }

        var mediaBytes = packetCount * packetSize;
        var dataSize = U64(data[16..]);
        // Require agreement between both independent extent declarations. Optional index bytes
        // after the Data Object do not count; spare or slightly truncated tails stay unflagged.
        var available = length - headerEnd - 50;
        if (dataSize != mediaBytes + 50 || fileSize < headerEnd || fileSize - headerEnd < dataSize
            || available >= mediaBytes || mediaBytes - available < mediaBytes / 5
            || mediaBytes - available < (ulong)packetSize * 2)
        {
            return false;
        }

        missing = mediaBytes - available;
        expected = mediaBytes;
        return true;
    }

    private static ulong U64(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt64LittleEndian(value);

    private static uint U32(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt32LittleEndian(value);
}
