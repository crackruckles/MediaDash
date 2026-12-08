using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Fixers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class FfmpegFailureRecoveryTests
{
    private const string HeaderError = "Could not write header (incorrect codec parameters ?): Invalid data found when processing input";
    private static readonly byte[] Record = Convert.FromHexString(
        "00016000000080000000000078f000fcfdf8f800004703"
        + "a000010003400180" + "a100010003420180" + "a200010003440180");

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(140)]
    public void LocatesStructurallyInsteadOfAssumingOffset(int padding)
    {
        var (bytes, offset) = Fixture(padding);
        using var copy = new MemoryStream(bytes.ToArray());
        var handler = new MatroskaHevcVersionRepair();
        Assert.Equal(offset, handler.FindEdit(copy));
        Assert.True(handler.TryRepair(copy, offset));
        Assert.Null(handler.FindEdit(copy));
        var patched = copy.ToArray();
        Assert.Equal(1, patched[offset]);
        patched[offset] = 0;
        Assert.Equal(bytes, patched);
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("other-version")]
    [InlineData("truncated")]
    [InlineData("wrong-nal")]
    [InlineData("wrong-codec")]
    [InlineData("crc")]
    [InlineData("multiple")]
    public void RefusesUnprovenChanges(string kind)
    {
        var (bytes, offset) = Fixture(0, crc: kind == "crc", duplicate: kind == "multiple", otherCodec: kind == "wrong-codec");
        switch (kind)
        {
            case "healthy": bytes[offset] = 1; break;
            case "other-version": bytes[offset] = 2; break;
            case "truncated": bytes = bytes[..^1]; break;
            case "wrong-nal": bytes[offset + Record.Length - 3] = 0x40; break;
        }

        using var copy = new MemoryStream(bytes.ToArray());
        var handler = new MatroskaHevcVersionRepair();
        Assert.Null(handler.FindEdit(copy));
        Assert.False(handler.TryRepair(copy, offset));
        Assert.Equal(bytes, copy.ToArray());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task RetriesOnceWithOwnedCopyAndNeverWritesSource(bool success, bool validOutput)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(dir.FullName, "source.mkv");
            var staged = Path.Combine(dir.FullName, "staged.tmp");
            var (bytes, offset) = Fixture(32);
            File.WriteAllBytes(source, bytes);
            string? copy = null;
            var attempts = 0;
            var validations = 0;
            var runner = new FfmpegFailureRecovery(NullLogger.Instance, [new MatroskaHevcVersionRepair()]);
            var args = new[] { "-i", source, "-map", "0:v", "-c", "copy", staged };
            var recovered = await runner.TryRetryAsync(source, staged, args, HeaderError, retryArgs =>
            {
                attempts++;
                copy = retryArgs[1];
                Assert.NotEqual(source, copy);
                Assert.Equal(args.Skip(2), retryArgs.Skip(2));
                var expected = bytes.ToArray();
                expected[offset] = 1;
                Assert.Equal(expected, File.ReadAllBytes(copy));
                return Task.FromResult<string?>(success ? null : HeaderError);
            }, path =>
            {
                validations++;
                Assert.Equal(staged, path);
                return Task.FromResult<string?>(validOutput ? null : "Unreadable staged output");
            }, CancellationToken.None);
            Assert.Equal(success && validOutput, recovered);
            Assert.Equal(success ? 1 : 0, validations);
            Assert.Equal(1, attempts);
            Assert.False(File.Exists(copy));
            Assert.Equal(bytes, File.ReadAllBytes(source));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UnrelatedFailureDoesNotOpenSourceOrRetry()
    {
        var missing = Path.GetFullPath("this-file-does-not-exist.mkv");
        var runner = new FfmpegFailureRecovery(NullLogger.Instance, [new MatroskaHevcVersionRepair()]);
        var output = Path.GetFullPath("output.tmp");
        Assert.Null(await runner.TryRetryAsync(missing, output, ["-i", missing, output], "No space left on device", _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), CancellationToken.None));
    }

    private static (byte[] Bytes, int Offset) Fixture(int padding, bool crc = false, bool duplicate = false, bool otherCodec = false)
    {
        var track = Element([0xae], [
            .. Element([0x83], [1]),
            .. Element([0x86], otherCodec ? "V_MPEG4/ISO/AVC"u8.ToArray() : "V_MPEGH/ISO/HEVC"u8.ToArray()),
            .. Element([0x63, 0xa2], Record)
        ]);
        var tracks = Element([0x16, 0x54, 0xae, 0x6b], duplicate ? [.. track, .. track] : track);
        var content = new List<byte>();
        if (crc)
        {
            content.AddRange(Element([0xbf], [0, 0, 0, 0]));
        }

        content.AddRange(Element([0xec], new byte[padding]));
        content.AddRange(tracks);
        byte[] bytes = [.. Element([0x1a, 0x45, 0xdf, 0xa3], Element([0x42, 0x82], "matroska"u8.ToArray())), .. Element([0x18, 0x53, 0x80, 0x67], [.. content])];
        return (bytes, bytes.AsSpan().IndexOf(Record));
    }

    private static byte[] Element(byte[] id, byte[] payload) =>
        [.. id, (byte)(0x40 | (payload.Length >> 8)), (byte)(payload.Length & 0xff), .. payload];
}
