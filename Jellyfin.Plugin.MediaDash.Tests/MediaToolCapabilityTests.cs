using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Fixers;
using Jellyfin.Plugin.MediaDash.Probing;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class MediaToolCapabilityTests
{
    [Fact]
    public async Task RejectedRecoveryDoesNotFallThroughToSoftwareEncoding()
    {
        var result = await TranscodeFixer.RunEncodingPolicyAsync(
            true,
            () => Task.FromResult<string?>(FfmpegExecutor.RecoveryRefused),
            () => throw new InvalidOperationException("Must not replace failed recovery with another encode."),
            () => true);
        Assert.Equal(FfmpegExecutor.RecoveryRefused, result.Error);
        Assert.False(result.UsedFallback);
    }

    [Fact]
    public async Task HardwareFailureDoesNotRunSoftwareByDefault()
    {
        Assert.False(new PluginConfiguration().AllowSoftwareEncodingFallback);
        var calls = new List<string>();
        var result = await TranscodeFixer.RunEncodingPolicyAsync(
            hardwareRequested: true,
            hardware: () => { calls.Add("hardware"); return Task.FromResult<string?>("device not ready"); },
            software: () => { calls.Add("software"); return Task.FromResult<string?>(null); },
            allowFallback: () => false);
        Assert.Equal(new[] { "hardware" }, calls);
        Assert.Contains("software fallback", result.Error);
        Assert.False(result.UsedFallback);
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 1)]
    public async Task MissingHardwareOnlyRunsSoftwareWhenAllowed(bool hardwareRequested, bool allowFallback, int softwareRuns)
    {
        var calls = 0;
        var result = await TranscodeFixer.RunEncodingPolicyAsync(
            hardwareRequested,
            hardware: null,
            software: () => { calls++; return Task.FromResult<string?>(null); },
            allowFallback: () => allowFallback);
        Assert.Equal(softwareRuns, calls);
        Assert.Equal(softwareRuns == 0, result.Error is not null);
        Assert.Equal(hardwareRequested && allowFallback, result.UsedFallback);
    }

    [Fact]
    public async Task ExplicitFallbackRunsOnlyAfterHardwareFailure()
    {
        var calls = new List<string>();
        var result = await TranscodeFixer.RunEncodingPolicyAsync(
            hardwareRequested: true,
            hardware: () => { calls.Add("hardware"); return Task.FromResult<string?>("failed"); },
            software: () => { calls.Add("software"); return Task.FromResult<string?>(null); },
            allowFallback: () => true);
        Assert.Equal(new[] { "hardware", "software" }, calls);
        Assert.Null(result.Error);
        Assert.True(result.UsedFallback);
    }

    [Fact]
    public void VersionParserDoesNotEchoBuildConfigurationOrPaths()
    {
        Assert.Equal("7.1.2-Jellyfin", MediaToolCapabilities.ParseVersion("ffmpeg version 7.1.2-Jellyfin Copyright\nconfiguration: /private/path", "ffmpeg"));
        Assert.Null(MediaToolCapabilities.ParseVersion("ffmpeg version /private/path", "ffmpeg"));
        Assert.Null(MediaToolCapabilities.ParseVersion("ffprobe version 8.0", "ffmpeg"));
    }

    [Fact]
    public void EncoderParserOnlyReturnsKnownHardwareEncoderIdentifiers()
    {
        const string Output = "Encoders:\n V..... = Video\n V....D libx265 software\n V....D hevc_vaapi hardware\n V..... h264_qsv hardware\n V....D invalid_vaapi unexpected\n A..... aac audio";
        Assert.Equal(new[] { "h264_qsv", "hevc_vaapi" }, MediaToolCapabilities.ParseHardwareEncoders(Output));
    }
}
