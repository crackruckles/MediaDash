using System;
using System.Buffers.Binary;
using System.IO;
using Jellyfin.Plugin.MediaDash.Probing;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class AsfPacketExtentTests
{
    [Theory]
    [InlineData(590, 2, 10, 1, true)]
    [InlineData(399, 2, 10, 1, true)]
    [InlineData(990, 2, 10, 1, false)]
    [InlineData(1000, 2, 10, 1, false)]
    [InlineData(1120, 2, 10, 1, false)]
    [InlineData(590, 3, 10, 1, false)]
    [InlineData(590, 0, 10, 1, false)]
    [InlineData(590, 2, 11, 1, false)]
    [InlineData(590, 2, 10, 0, false)]
    public void RequiresSubstantialMissingPacketsAndMatchingSeekableMetadata(int present, uint flags, int dataCount, int matchId, bool expected)
    {
        using var file = new MemoryStream(Build(present, flags, dataCount, matchId == 1));
        Assert.Equal(expected, AsfPacketExtent.TryGetMajorShortfall(file, out var missing, out var declared));
        Assert.Equal(expected ? (ulong)(1000 - present) : 0, missing);
        Assert.Equal(expected ? 1000UL : 0, declared);
    }

    [Fact]
    public void MatchingZeroFileIdsFromFfmpegStillRequireExtentEvidence()
    {
        using var file = new MemoryStream(Build(590, fileId: Guid.Empty));
        Assert.True(AsfPacketExtent.TryGetMajorShortfall(file, out var missing, out var declared));
        Assert.Equal(410UL, missing);
        Assert.Equal(1000UL, declared);
    }

    internal static byte[] Build(int present, uint flags = 2, int dataCount = 10, bool matchId = true, Guid? fileId = null)
    {
        const int data = 134;
        var file = new byte[data + 50 + present];
        new Guid("75b22630-668e-11cf-a6d9-00aa0062ce6c").TryWriteBytes(file);
        Put64(file, 16, data);
        Put32(file, 24, 1);
        new Guid("8cabdca1-a947-11cf-8ee4-00c00c205365").TryWriteBytes(file.AsSpan(30));
        Put64(file, 46, 104);
        var id = fileId ?? Guid.Parse("98345ee8-c1a5-4bb4-a3c4-5431dd585ec8");
        id.TryWriteBytes(file.AsSpan(54));
        Put64(file, 70, data + 1050 + 120);
        Put64(file, 86, 10);
        Put32(file, 118, flags);
        Put32(file, 122, 100);
        Put32(file, 126, 100);
        new Guid("75b22636-668e-11cf-a6d9-00aa0062ce6c").TryWriteBytes(file.AsSpan(data));
        Put64(file, data + 16, 1050);
        (matchId ? id : Guid.Empty).TryWriteBytes(file.AsSpan(data + 24));
        Put64(file, data + 40, (ulong)dataCount);
        return file;
    }

    private static void Put64(byte[] bytes, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);

    private static void Put32(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
}
