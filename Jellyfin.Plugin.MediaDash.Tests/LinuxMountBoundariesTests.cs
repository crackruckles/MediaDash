using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Plugin.MediaDash.Scanners;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class LinuxMountBoundariesTests
{
    private const string Root = "1 0 0:35 / / rw - overlay overlay rw";

    [Fact]
    public void OrdinaryNestedMountBlocksEvenWhenItSharesTheDevice()
    {
        var mounts = Read(
            "2 1 0:35 /media /library rw - overlay overlay rw",
            "3 2 0:35 /recordings /library/season-two rw - overlay overlay rw",
            "4 3 0:35 /file /library/season-two/trailer.mkv rw - overlay overlay rw");

        Assert.NotNull(mounts);
        Assert.True(LinuxMountBoundaries.BlocksRecursiveAction("/library", mounts));
        Assert.True(LinuxMountBoundaries.BlocksRecursiveAction("/library/season-two", mounts));
        Assert.Contains("/library/season-two/trailer.mkv", mounts);
    }

    [Fact]
    public void SamePathAndTextuallySimilarSiblingsAreNotStrictDescendants()
    {
        var mounts = Read(
            "2 1 0:35 / /library rw - overlay overlay rw",
            "3 1 0:36 / /library-other/season rw - nfs test:/source rw",
            "4 1 0:37 / /Library/season rw - nfs test:/source rw");

        Assert.NotNull(mounts);
        Assert.False(LinuxMountBoundaries.BlocksRecursiveAction("/library", mounts));
        Assert.True(LinuxMountBoundaries.BlocksRecursiveAction("/library", mounts, includeDirectoryMount: true));
        Assert.True(LinuxMountBoundaries.BlocksRecursiveAction("/", mounts));
    }

    [Fact]
    public void MountpointEscapesAreDecodedOnceWithoutChangingPathBoundaries()
    {
        var mounts = Read(@"2 1 0:36 / /library\040TV/season\011two\012part\134040 rw shared:8 - nfs test:/source rw");

        Assert.NotNull(mounts);
        Assert.Contains("/library TV/season\ttwo\npart\\040", mounts);
        Assert.True(LinuxMountBoundaries.BlocksRecursiveAction("/library TV", mounts));
        Assert.False(LinuxMountBoundaries.BlocksRecursiveAction("/library", mounts));
    }

    [Fact]
    public void ManagedDirectoryCannotBeItsOwnMountOrSitBelowAnUnownedMount()
    {
        var mounts = Read(
            "2 1 0:36 / /bin-root rw - nfs test:/source rw",
            "3 2 0:36 / /bin-root/mounted-batch rw - nfs test:/source rw");
        Assert.NotNull(mounts);
        Assert.False(LinuxMountBoundaries.BlocksOwnedDirectoryAction("/bin-root/ordinary-batch", "/bin-root", mounts));
        Assert.True(LinuxMountBoundaries.BlocksOwnedDirectoryAction("/bin-root/mounted-batch", "/bin-root", mounts));
        Assert.True(LinuxMountBoundaries.BlocksOwnedDirectoryAction("/bin-root/mounted-batch/movie", "/bin-root", mounts));
        Assert.True(LinuxMountBoundaries.BlocksOwnedDirectoryAction("/bin-root2/movie", "/bin-root", mounts));
    }

    [Theory]
    [InlineData("/library/../elsewhere")]
    [InlineData("/library//extra")]
    [InlineData(@"\library")]
    [InlineData(@"\xyz")]
    public void MalformedMountRecordsDoNotProveSafety(string mountpoint)
    {
        var mounts = Read($"2 1 0:36 / {mountpoint} rw - nfs test:/source rw");
        Assert.Null(mounts);
        Assert.True(LinuxMountBoundaries.BlocksRecursiveAction("/library", mounts));
    }

    [Fact]
    public void AccessFailureOrTruncatedSnapshotDoesNotProveSafety()
    {
        Assert.Null(LinuxMountBoundaries.Read(() => throw new UnauthorizedAccessException()));
        Assert.Null(LinuxMountBoundaries.Read(PartialRead));
        Assert.Null(LinuxMountBoundaries.Read(() => []));
        Assert.True(LinuxMountBoundaries.BlocksRecursiveAction("/library", null));
    }

    private static HashSet<string>? Read(params string[] mounts) => LinuxMountBoundaries.Read(() => [Root, .. mounts]);

    private static IEnumerable<string> PartialRead()
    {
        yield return Root;
        throw new IOException("mount info reading failed");
    }
}
