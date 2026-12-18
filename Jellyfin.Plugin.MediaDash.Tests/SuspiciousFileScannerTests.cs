using System;
using System.IO;
using Jellyfin.Plugin.MediaDash.Scanners;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class SuspiciousFileScannerTests
{
    [Fact]
    public void RecordedIdentityIsStableForUnchangedFileAndInvalidAfterEdit()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return;
        }

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "original fixture");
            var observed = SuspiciousFileScanner.ReadIdentity(path);
            Assert.NotNull(observed);
            Assert.Equal(observed, SuspiciousFileScanner.ReadIdentity(path));

            File.AppendAllText(path, " changed");
            Assert.NotEqual(observed, SuspiciousFileScanner.ReadIdentity(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{\"scanIdentity\":null}")]
    public void MissingOrMalformedEvidenceDoesNotSupplyIdentity(string json)
    {
        Assert.Null(SuspiciousFileScanner.ReadScanIdentity(json));
    }

    [Theory]
    [InlineData("/movies/rip/setup.exe")]
    [InlineData("C:\\Media\\Show\\install.MSI")]
    [InlineData("/tv/season1/codec-installer.SCR")]
    [InlineData("/movies/x/hack.ps1")]
    [InlineData("/movies/x/loader.jar")]
    [InlineData("/movies/x/dropper.lnk")]
    public void FlagsKnownExecutableExtensions(string path)
    {
        Assert.True(SuspiciousFileScanner.IsSuspicious(path));
    }

    [Theory]
    [InlineData("/movies/rip/movie.mkv")]
    [InlineData("/tv/show.s01e01.mp4")]
    [InlineData("/music/album/track.flac")]
    [InlineData("/movies/movie.srt")]
    [InlineData("/movies/poster.jpg")]
    [InlineData("/movies/no-extension")]
    [InlineData("")]
    public void IgnoresMediaAndSidecarFiles(string path)
    {
        Assert.False(SuspiciousFileScanner.IsSuspicious(path));
    }
}
