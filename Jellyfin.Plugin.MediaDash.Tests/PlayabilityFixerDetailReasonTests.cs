using Jellyfin.Plugin.MediaDash.Fixers;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class PlayabilityFixerDetailReasonTests
{
    [Theory]
    [InlineData(null, ".mp3")]
    [InlineData("unknown-legacy-reason", ".mp3")]
    [InlineData("no-video", ".3gp")]
    public void LegacyAudioFindingsRequireDecodeInsteadOfVideoPresence(string? reason, string extension)
    {
        var probe = new Jellyfin.Plugin.MediaDash.Probing.FfprobeData
        {
            Format = new() { Duration = "120" }, Streams = [new() { CodecType = "audio", CodecName = "mp3" }]
        };
        var method = typeof(PlayabilityFixer).GetMethod("ReasonStillHolds", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.Null(method.Invoke(null, [reason, probe, new Jellyfin.Plugin.MediaDash.Data.Issue { Path = "owned" + extension }]));
    }

    [Fact]
    public void PlayabilityTechnicalDetailKeepsFirstAndLastErrorsWithoutAFullLogDump()
    {
        const string first = "first cause";
        const string last = "last failure";
        var large = first + new string('x', 200000) + last;
        var readable = Jellyfin.Plugin.MediaDash.Scanners.PlayabilityScanner.LimitTechnicalDetail(large);
        Assert.NotNull(readable);
        Assert.True(readable.Length <= 4096);
        Assert.StartsWith(first, readable);
        Assert.EndsWith(last, readable);
        Assert.Contains("omitted", readable);
        Assert.Equal(first, Jellyfin.Plugin.MediaDash.Scanners.PlayabilityScanner.LimitTechnicalDetail(first));
        Assert.Null(Jellyfin.Plugin.MediaDash.Scanners.PlayabilityScanner.LimitTechnicalDetail(null));
    }

    [Fact]
    public void ReadsDetailFromScannerJson()
    {
        var json = "{\"reason\":\"no-video\",\"detail\":\"The file contains no video stream.\"}";
        Assert.Equal("The file contains no video stream", PlayabilityFixer.TryGetDetail(json));
    }

    [Fact]
    public void MissingDetailKeyReturnsNull()
    {
        Assert.Null(PlayabilityFixer.TryGetDetail("{\"reason\":\"unreadable\"}"));
    }

    [Fact]
    public void EmptyOrMalformedJsonReturnsNull()
    {
        Assert.Null(PlayabilityFixer.TryGetDetail(""));
        Assert.Null(PlayabilityFixer.TryGetDetail("{}"));
        Assert.Null(PlayabilityFixer.TryGetDetail("not json"));
        Assert.Null(PlayabilityFixer.TryGetDetail("{\"detail\":\"   \"}"));
    }

    [Fact]
    public void NonStringDetailReturnsNull()
    {
        Assert.Null(PlayabilityFixer.TryGetDetail("{\"detail\":123}"));
        Assert.Null(PlayabilityFixer.TryGetDetail("{\"detail\":null}"));
    }

    [Fact]
    public void ReadsInterleaveReasonFromScannerJson()
    {
        var json = "{\"reason\":\"audio-not-interleaved\",\"detail\":\"x\"}";
        Assert.Equal(Jellyfin.Plugin.MediaDash.Probing.InterleaveAnalyzer.IssueReason, PlayabilityFixer.TryGetReasonForTest(json));
    }
}
