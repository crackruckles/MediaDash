using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Fixers;
using MediaBrowser.Common.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging.Abstractions;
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

    [Theory]
    [InlineData(".mediadash-recycle", true, true)]
    [InlineData("#recycle", true, false)]
    [InlineData("missing-bin", false, false)]
    public async Task RecycleAccessPostTestsOnlyTheEffectiveFolder(string leaf, bool exists, bool writable)
    {
        var binRoot = Path.Combine(_root, leaf);
        var fixture = Path.Combine(binRoot, "keep.mkv");
        if (exists)
        {
            Directory.CreateDirectory(binRoot);
            await File.WriteAllTextAsync(fixture, "recycled media");
        }

        var db = new MediaDashDb(Path.Combine(_root, "access.db"));
        var paths = DispatchProxy.Create<IApplicationPaths, IdleCheckTests.ProxyHandler>();
        ((IdleCheckTests.ProxyHandler)(object)paths).Handler = method => method.Name == "get_DataPath" ? _root : null;
        var bin = new RecycleBin(paths, NullLogger<RecycleBin>.Instance, db.History, null, () => binRoot);
        var controller = new MediaDashController(db, db.Issues, db.History, null!, bin, null!, null!, null!,
            [], [], null!, null!, null!, null!, null!, null!);

        var action = typeof(MediaDashController).GetMethods().Single(method =>
            method.GetCustomAttributes().OfType<HttpMethodAttribute>().Any(route =>
                route.Template == "RecycleBinAccessCheck" && route.HttpMethods.Contains("POST")));
        Assert.Equal(nameof(MediaDashController.VerifyRecycleBinAccess), action.Name);
        var response = Assert.IsType<OkObjectResult>((await controller.VerifyRecycleBinAccess()).Result);
        var result = Assert.IsType<LibraryAccessResult>(response.Value);
        Assert.Equal(binRoot, result.Path);
        Assert.Equal(exists, result.CanRead);
        Assert.Equal(writable, result.CanWrite);
        if (exists)
        {
            Assert.Equal("recycled media", await File.ReadAllTextAsync(fixture));
            Assert.Equal(new[] { fixture }, Directory.GetFileSystemEntries(binRoot));
        }
        else
        {
            Assert.False(Directory.Exists(binRoot));
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }
}
