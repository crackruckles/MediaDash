using System;
using System.Collections.Generic;
using Jellyfin.Plugin.MediaDash.Fixers;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class RestoreBinPathCaseTests
{
    [Fact]
    public void ManifestRestoreSelectsTheExactRequestedSpelling()
    {
        // The requested item has no known origin and must be refused before touching any
        // storage services. Picking the case-only sibling instead would reach the guard.
        var restore = new RestoreService(null!, null!, null!, null!, null!, null!, null!,
            restore: (_, _) => throw new InvalidOperationException("No storage operation expected."));
        (string FileName, string BinPath, long SizeBytes, DateTime RecycledAtUtc, string? OriginalPath)[] entries =
        [
            ("Song.mp3", "/bin/Song.mp3", 1, DateTime.UnixEpoch, "/library/Song.mp3"),
            ("song.mp3", "/bin/song.mp3", 1, DateTime.UnixEpoch, null),
        ];

        var outcome = restore.RestoreManifestEntryFromListing("/bin/song.mp3", entries);
        Assert.False(outcome.Success);
        Assert.False(outcome.IsNotFound);
        Assert.Contains("no origin manifest", outcome.TechnicalDetail);
    }

    [Fact]
    public void NonCanonicalCaseIsMatchedOnlyOnWindows()
    {
        var restore = new RestoreService(null!, null!, null!, null!, null!, null!, null!,
            restore: (_, _) => throw new InvalidOperationException("No storage operation expected."));
        (string FileName, string BinPath, long SizeBytes, DateTime RecycledAtUtc, string? OriginalPath)[] entries =
        [
            ("Song.mp3", "/bin/Song.mp3", 1, DateTime.UnixEpoch, null),
        ];

        var outcome = restore.RestoreManifestEntryFromListing("/bin/SONG.mp3", entries);
        Assert.False(outcome.Success);
        Assert.Equal(!OperatingSystem.IsWindows(), outcome.IsNotFound);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("no origin manifest", outcome.TechnicalDetail);
        }
    }

    [Fact]
    public void BatchOnlyCoalescesCaseAliasesOnWindows()
    {
        var paths = new HashSet<string>(RestoreService.BinPathComparer) { "/bin/Song.mp3" };
        Assert.False(paths.Add("/bin/Song.mp3"));
        Assert.Equal(!OperatingSystem.IsWindows(), paths.Add("/bin/song.mp3"));
    }
}
