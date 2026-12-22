using Jellyfin.Plugin.MediaDash.Probing;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class FfprobeTruncationMarkerTests
{
    [Theory]
    [InlineData(99, 1, false)]
    [InlineData(98, 2, false)]
    [InlineData(97, 3, true)]
    [InlineData(4, 457, true)]
    public void DecodeErrorRateIsBoundedForEachStream(int decoded, int errors, bool excessive)
    {
        var log = "[in#0/matroska @ 0x1]   Input stream #0:0 (video): 100000 packets read (1000000 bytes); 100000 frames decoded;\n"
            + $"[in#0/matroska @ 0x1]   Input stream #0:1 (audio): 100 packets read (1000 bytes); {decoded} frames decoded; {errors} decode errors (100 samples);\n";
        Assert.Equal(excessive, FfprobeService.HasExcessiveDecodeErrors(log));
        Assert.Equal(excessive, FfprobeService.HasExcessiveDecodeErrors(log.Replace("]   Input", "] [verbose]   Input")));
        Assert.Null(FfprobeService.HasExcessiveDecodeErrors("title: 0 frames decoded; 100 decode errors"));
    }

    [Fact]
    public void TailLossRequiresBothContainerSpecificEvidenceAndMaterialShortfall()
    {
        const string mp3 = "[mp3 @ 0x1] [warning] filesize and duration do not match (growing file?)";
        const string flv = "[flv @ 0x1] [warning] Packet corrupt (stream = 0, dts = 48000).";
        const string codec = "[h264 @ 0x2] [error] Invalid NAL unit size (1298 > 978).";
        Assert.True(FfprobeService.HasCorroboratedTailLoss(mp3, "", 30, 11.95));
        var genericMp3 = mp3.Replace("[mp3 @", "[in#0 @");
        const string mp3Summary = "\n[in#0/mp3 @ 0x3] [verbose]   Input stream #0:0 (audio): 500 packets read; 500 frames decoded;";
        Assert.True(FfprobeService.HasCorroboratedTailLoss(genericMp3 + mp3Summary, "", 30, 11.97));
        Assert.False(FfprobeService.HasCorroboratedTailLoss(genericMp3, "", 30, 11.97));
        Assert.False(FfprobeService.HasCorroboratedTailLoss(genericMp3 + mp3Summary.Replace("0/mp3", "0/flv"), "", 30, 11.97));
        Assert.True(FfprobeService.HasCorroboratedTailLoss(flv, codec, 30, 17.86));
        Assert.False(FfprobeService.HasCorroboratedTailLoss(mp3, "", 30, 29.25));
        Assert.False(FfprobeService.HasCorroboratedTailLoss(flv, "", 30, 17.86));
        Assert.False(FfprobeService.HasCorroboratedTailLoss("", codec, 30, 17.86));
        Assert.False(FfprobeService.HasCorroboratedTailLoss("[info] title : " + mp3, "", 30, 11.95));
        Assert.False(FfprobeService.HasCorroboratedTailLoss(mp3, "", 30, null));
    }

    [Fact]
    public void MinorMatroskaTailRequiresNearCompleteOutputWithNoOtherDamage()
    {
        const string marker = "[in#0/matroska,webm @ 0x1] [error] File ended prematurely";
        const string totals = "[verbose] 100 frames decoded; 0 decode errors;";
        Assert.True(FfprobeService.IsMinorMatroskaTailOnly(totals, marker, 30, 29.25));
        Assert.False(FfprobeService.IsMinorMatroskaTailOnly(totals, marker, 30, 28.75));
        Assert.False(FfprobeService.IsMinorMatroskaTailOnly(totals, marker, 30, null));
        Assert.False(FfprobeService.IsMinorMatroskaTailOnly(totals.Replace("0 decode", "1 decode"), marker, 30, 29.25));
        Assert.False(FfprobeService.IsMinorMatroskaTailOnly(totals, marker + "\n[h264 @ 0x2] [error] decoder failed", 30, 29.25));
    }

    [Fact]
    public void RepeatedAacPacketRejectionsRequireSameStreamAndInvalidData()
    {
        const string error = "[aist#0:1/aac @ 0x1] [dec:aac @ 0x2] [error] Error submitting packet to decoder: Invalid data found when processing input";
        var populated = error + "\n" + error;
        Assert.False(FfprobeService.HasRepeatedCodecDamage(populated, populated));
        Assert.False(FfprobeService.HasRepeatedCodecDamage(populated, populated + "\n" + error.Replace("0:1", "0:2")));
        Assert.False(FfprobeService.HasRepeatedCodecDamage(populated, populated + "\n" + error.Replace("Invalid data found when processing input", "Operation not permitted")));
        Assert.True(FfprobeService.HasRepeatedCodecDamage(populated, populated + "\n" + error));
        Assert.True(FfprobeService.HasRepeatedAacPacketRejections(populated + "\n" + error, 1));
        Assert.False(FfprobeService.HasRepeatedAacPacketRejections(populated + "\n" + error, 2));
        Assert.False(FfprobeService.HasRepeatedAacPacketRejections(populated + "\n" + error.Replace("0:1", "1:1"), 1));
    }

    [Fact]
    public void H264DamageRequiresRepeatedCorroboratedConcealment()
    {
        const string error = "[h264 @ 0x1] [error] error while decoding MB 15 5";
        const string conceal = "[h264 @ 0x1] [info] concealing 174 DC, 174 AC, 174 MV errors in P frame";
        var errors = error + "\n" + error + "\n" + error;
        var concealments = conceal + "\n" + conceal + "\n" + conceal;
        Assert.True(FfprobeService.HasRepeatedCodecDamage(concealments, errors));
        Assert.False(FfprobeService.HasRepeatedCodecDamage(concealments, error));
        Assert.False(FfprobeService.HasRepeatedCodecDamage(concealments.Replace("0x1", "0x2"), errors));
        Assert.False(FfprobeService.HasRepeatedCodecDamage("", errors));
    }

    [Fact]
    public void DecodeDiagnosticsIgnoreMetadataAndRetainActualErrors()
    {
        const string error = "[aist#0:0/mp3 @ 0x1] [dec:mp3float @ 0x2] [error] Header missing";
        var log = "[info] title : File ended prematurely Permission denied [error] false alarm\n" + error + "\n[info] Input file: Permission denied.mp3";
        Assert.Equal(error, FfprobeService.DecodeDiagnostics(log));
    }


    private const string AacPacketPermission = "[aist#0:1/aac @ 0000027837cf1a40] [dec:aac @ 000002783a12be00] [error] Error submitting packet to decoder: Operation not permitted";
    private const string AacSyntaxError = "[aac @ 0000027837dac480] [error] invalid band type";

    [Fact]
    public void AacPacketPermissionWithCodecErrorIsNotAStorageFailure()
    {
        Assert.False(FfprobeService.HasDecodeInfrastructureError(AacSyntaxError + "\n" + AacPacketPermission));
    }

    [Fact]
    public void MixedFfmpeg8AacPacketErrorsRequireCorroborationOnTheSameStream()
    {
        var invalid = AacPacketPermission.Replace("Operation not permitted", "Invalid data found when processing input");
        var repeated = string.Join("\n", invalid, invalid, invalid);
        Assert.False(FfprobeService.HasDecodeInfrastructureError(repeated + "\n" + AacPacketPermission));
        Assert.True(FfprobeService.HasDecodeInfrastructureError(repeated + "\n" + AacPacketPermission.Replace("0:1", "0:2")));
        Assert.True(FfprobeService.HasDecodeInfrastructureError(repeated + "\n" + AacPacketPermission + "\n[error] Error opening input: Operation not permitted"));
        Assert.True(FfprobeService.HasDecodeInfrastructureError(invalid + "\n" + AacPacketPermission));
    }

    [Theory]
    [InlineData("[in#0/mov,mp4 @ 0x12] [error] Error opening input: Operation not permitted")]
    [InlineData("[in#0/mov,mp4 @ 0x12] [error] Input/output error")]
    [InlineData("[dec:aac @ 0x12] [error] Decoding requested, but no decoder found")]
    public void AacPacketMessageNeverHidesSeparateInfrastructureFailure(string failure)
    {
        Assert.True(FfprobeService.HasDecodeInfrastructureError(AacSyntaxError + "\n" + AacPacketPermission + "\n" + failure));
    }

    [Fact]
    public void PacketPermissionWithoutCorroboratingCodecErrorStaysIndeterminate()
    {
        Assert.True(FfprobeService.HasDecodeInfrastructureError(AacPacketPermission));
    }

    [Fact]
    public void NonAacPacketPermissionDoesNotUseTheAacException()
    {
        Assert.True(FfprobeService.HasDecodeInfrastructureError(
            AacSyntaxError + "\n" + AacPacketPermission.Replace("/aac", "/h264").Replace("dec:aac", "dec:h264")));
    }

    // Verbatim ffmpeg stderr on a truncated MKV. Reproduced against a real fixture:
    //   ffmpeg -xerror -v error -i truncated.mkv -t 30 -f null -
    // exits 0 but emits this line, hiding the truncation from the shallow decode check.
    private const string TruncatedMkvStderr = "[in#0/matroska,webm @ 000001ebdb7230c0] File ended prematurely";

    [Fact]
    public void FileEndedPrematurely_IsTruncation()
    {
        Assert.True(FfprobeService.HasTruncationMarker(TruncatedMkvStderr));
    }

    [Fact]
    public void TruncatingPacket_IsNotTruncation()
    {
        // Reversed 2026-08-31: field reports (Reddit thread — 4 independent users) confirmed
        // "Truncating packet" fires on benign container quirks (MKV cluster boundaries, MPEG-TS
        // packet alignment, MP4 mdat overlap) on files that play fine in Jellyfin. Not a reliable
        // truncation signal on its own. Real truncation still trips exit code, "File ended
        // prematurely", and the bitrate-vs-size heuristic in PlayabilityScanner.
        Assert.False(FfprobeService.HasTruncationMarker("[matroska @ 0x1234] Truncating packet of size 4096"));
    }

    [Theory]
    [InlineData("[mov,mp4,m4a,3gp,3g2,mj2 @ 0000027e05772440] [error] stream 1, offset 0xecd60: partial file", true)]
    [InlineData("[in#0/mov,mp4,m4a,3gp,3g2,mj2 @ 000001357fcf5c80] [error] stream 1, offset 0xecd63: partial file", true)]
    [InlineData("[in#0/mov,mp4 @ 0x1] [warning] corrupt input packet in stream 0", false)]
    [InlineData("[info] title : stream 1, offset 0xecd60: partial file", false)]
    public void Mp4PartialFileRequiresAnExplicitDemuxerError(string stderr, bool expected)
    {
        Assert.Equal(expected, FfprobeService.HasTruncationMarker(stderr + "\r\n"));
    }

    [Fact]
    public void EmptyStderr_IsNotTruncation()
    {
        Assert.False(FfprobeService.HasTruncationMarker(string.Empty));
        Assert.False(FfprobeService.HasTruncationMarker(null));
    }

    [Fact]
    public void BenignHevcParserChatter_IsNotTruncation()
    {
        // Real world: HEVC SEI parser routinely logs warnings that don't mean the file is broken.
        // Must not false-positive on these.
        var stderr = "[hevc @ 0x7f] Invalid NAL unit size (12345 > 456)\n[hevc @ 0x7f] SEI parsing failed";
        Assert.False(FfprobeService.HasTruncationMarker(stderr));
    }

    // --- ParseLastTimeSeconds ---

    [Fact]
    public void ParseLastTime_TypicalStatsLine()
    {
        // Real -stats output from the truncated fixture run:
        //   frame= 190 fps=0.0 q=-0.0 Lsize=N/A time=00:00:07.84 bitrate=N/A speed=205x
        var stderr = "frame=  190 fps=0.0 q=-0.0 Lsize=N/A time=00:00:07.84 bitrate=N/A speed= 205x elapsed=0:00:00.03";
        Assert.Equal(7.84, FfprobeService.ParseLastTimeSeconds(stderr) ?? -1, 2);
    }

    [Fact]
    public void ParseLastTime_MultipleLines_TakesTheLast()
    {
        // -stats emits many progress lines during a long decode; the LAST one is where ffmpeg stopped.
        var stderr = "frame=100 time=00:00:04.16\nframe=200 time=00:00:08.33\nframe=250 time=00:00:10.42";
        Assert.Equal(10.42, FfprobeService.ParseLastTimeSeconds(stderr) ?? -1, 2);
    }

    [Fact]
    public void ParseLastTime_HoursAndFractionalSeconds()
    {
        Assert.Equal(3723.5, FfprobeService.ParseLastTimeSeconds("time=01:02:03.5") ?? -1, 2);
    }

    [Fact]
    public void ParseLastTime_NoTimeInStderr_ReturnsNull()
    {
        Assert.Null(FfprobeService.ParseLastTimeSeconds("[hevc] some warning"));
        Assert.Null(FfprobeService.ParseLastTimeSeconds(string.Empty));
        Assert.Null(FfprobeService.ParseLastTimeSeconds(null));
    }

    [Fact]
    public void ParseLastTimeIgnoresVerboseMetadataAndPaths()
    {
        var log = "[info] size=N/A time=00:00:03.00 bitrate=N/A\r\n"
            + "[in#0/mp3 @ 0x1] [verbose] Input file #0 (time=00:09:00.mp3):\n"
            + "[info] title : time=00:08:00";
        Assert.Equal(3, FfprobeService.ParseLastTimeSeconds(log));
    }
}
