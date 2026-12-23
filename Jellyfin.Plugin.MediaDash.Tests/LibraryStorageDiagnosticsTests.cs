using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Api;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class LibraryStorageDiagnosticsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("md-storage-read-").FullName;

    [Fact]
    public async Task ReadCheckNeverCreatesFilesOrClaimsWritePermission()
    {
        var result = await LibraryStorageDiagnostics.ReadAsync("Test", _root, default);
        Assert.True(result.CanRead);
        Assert.False(result.CanWrite);
        Assert.Equal("Unverified", result.WriteState);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task OptionalWriteCheckRequiresAnExplicitScratchDirectoryAndIgnoreMarker()
    {
        var absent = await LibraryStorageDiagnostics.VerifyScratchAsync(_root, default);
        Assert.False(absent.CanWrite);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        var folder = Directory.CreateDirectory(Path.Combine(_root, LibraryStorageDiagnostics.ScratchName)).FullName;
        var unmarked = await LibraryStorageDiagnostics.VerifyScratchAsync(_root, default);
        Assert.False(unmarked.CanWrite);
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public async Task SetupWriteCheckNeedsNoScratchAndLeavesExistingMediaUntouched()
    {
        var media = Path.Combine(_root, "owned-video.mkv");
        await File.WriteAllTextAsync(media, "fixture");
        var result = await LibraryStorageDiagnostics.VerifySelectedRootAsync("Test", _root, true, default);
        Assert.True(result.CanRead);
        Assert.True(result.CanWrite, result.Error);
        Assert.Equal("VerifiedTemporaryFile", result.WriteState);
        Assert.Equal("fixture", await File.ReadAllTextAsync(media));
        Assert.Equal(new[] { media }, Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task SetupWriteCheckDoesNotWriteWhenProbeIsDisabled()
    {
        var result = await LibraryStorageDiagnostics.VerifySelectedRootAsync("Test", _root, false, default);
        Assert.True(result.CanRead);
        Assert.False(result.CanWrite);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
