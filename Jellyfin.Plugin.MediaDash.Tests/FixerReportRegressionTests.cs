using System;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.MediaDash.Fixers;
using Jellyfin.Plugin.MediaDash.Probing;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class FixerReportRegressionTests
{
    [Fact]
    public void AssSubtitleFile_NonUtf8_RefusesLossyRewrite()
    {
        var bytes = Encoding.ASCII.GetBytes("[Events]\nDialogue: ").Concat(new byte[] { 0xC4, 0xE3, 0xBA, 0xC3 }).ToArray();
        Assert.Throws<NotSupportedException>(() => AssSubtitleFile.ParseBytes(bytes));
    }

    [Fact]
    public void RealtimeThrottle_StreamCopy_DoesNotThrottle()
    {
        string[] args = { "-i", "input.mkv", "-map", "0", "-c", "copy", "output.mkv" };
        Assert.DoesNotContain("-re", FfmpegExecutor.InjectRealtimeThrottle(args));
    }

    [Fact]
    public void RealtimeThrottle_MixedCopyAndEncode_Throttles()
    {
        string[] args = { "-i", "input.mkv", "-c", "copy", "-c:a", "aac", "output.mkv" };
        Assert.Contains("-re", FfmpegExecutor.InjectRealtimeThrottle(args));
    }

    [Theory]
    [InlineData(0, true, "png", 0)]
    [InlineData(1, true, "png", 1)]
    [InlineData(2, true, "png", -1)]
    [InlineData(1, false, "png", -1)]
    [InlineData(1, true, "h264", -1)]
    public void CoverStrip_RequiresOneRecognizedAttachedImage(int count, bool attached, string codec, int status)
    {
        var audio = new FfprobeStreamInfo { CodecType = "audio" };
        var image = new FfprobeStreamInfo
        {
            CodecType = "video",
            CodecName = codec,
            Disposition = new System.Collections.Generic.Dictionary<string, int>() { ["attached_pic"] = attached ? 1 : 0 }
        };
        var probe = new FfprobeData { Streams = new[] { audio }.Concat(Enumerable.Repeat(image, count)).ToArray() };
        Assert.Equal(status, EmbeddedCoverArtFixer.GetSingleCoverStream(probe, out _));
        Assert.Equal(-1, EmbeddedCoverArtFixer.GetSingleCoverStream(null, out _));
    }

    [Theory]
    [InlineData("120", "10", false)]
    [InlineData(null, "120", false)]
    [InlineData("120", null, false)]
    [InlineData("120", "119", true)]
    public void CoverStrip_RequiresMatchingKnownDuration(string? source, string? output, bool accepted)
    {
        var before = new Jellyfin.Plugin.MediaDash.Probing.FfprobeData { Format = new() { Duration = source } };
        var after = new Jellyfin.Plugin.MediaDash.Probing.FfprobeData { Format = new() { Duration = output } };
        Assert.Equal(accepted, EmbeddedCoverArtFixer.StripDurationMatches(before, after));
    }

    [Theory]
    [InlineData("wmv", "asf")]
    [InlineData("mka", "matroska")]
    [InlineData("divx", "avi")]
    [InlineData("ogm", "ogg")]
    [InlineData("m2t", "mpegts")]
    [InlineData("aif", "aiff")]
    [InlineData("aifc", "aiff")]
    public void Muxer_AliasesResolve(string extension, string muxer)
    {
        Assert.Equal(muxer, TranscodeFixer.ContainerToFfmpegFormat(extension));
    }
}
