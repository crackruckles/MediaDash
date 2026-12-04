using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Fixers;
using Jellyfin.Plugin.MediaDash.ScheduledTasks;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class LibraryMountContinuityTests
{
    private const string Nfs = "nfs-share-and-path";
    private static readonly LibraryMountContinuity.Observation NetworkRoot = new(
        LibraryMountContinuity.StorageState.Ready, "id-11", Nfs, "dir-9", Remote: true, Directory: true);
    private static readonly LibraryMountContinuity.Observation NetworkFile = NetworkRoot with { FileId = "file-88", Directory = false };

    [Fact]
    public void GenuineEmptyFolderHasTheSameIdentityWithoutAnySpecificChild()
    {
        var observation = NetworkRoot;
        Assert.True(LibraryMountContinuity.SameObservation(observation, NetworkRoot));
        Assert.Null(LibraryMountContinuity.EvaluateWrite(observation, observation, NetworkRoot.DurableId, null, false));
    }

    [Fact]
    public void EmptyLocalFallbackIsNotThePreviouslyScannedShare()
    {
        var fallback = NetworkRoot with { Remote = false, MountId = "root-id", MountDescriptor = "local-overlay" };
        Assert.NotEqual(NetworkRoot.DurableId, fallback.DurableId);
        Assert.False(LibraryMountContinuity.SameObservation(NetworkRoot, fallback));
        Assert.Contains("changed", LibraryMountContinuity.EvaluateWrite(fallback, fallback, NetworkRoot.DurableId, null, false));
    }

    [Fact]
    public void NewBindMountIsNotEstablishedByDeviceAndInodeAlone()
    {
        var anotherMount = NetworkFile with { MountId = "id-42" };
        Assert.Equal(NetworkFile.FileId, anotherMount.FileId);
        Assert.Contains("different mount", LibraryMountContinuity.EvaluateWrite(NetworkRoot, anotherMount, NetworkRoot.DurableId, null, false));
    }

    [Fact]
    public void UnreachableReadOnlyAndUnverifiedWritesHaveDifferentDecisions()
    {
        var readOnly = NetworkRoot with { State = LibraryMountContinuity.StorageState.ReadOnly };
        var unavailable = new LibraryMountContinuity.Observation(LibraryMountContinuity.StorageState.Unavailable);
        Assert.Contains("read-only", LibraryMountContinuity.EvaluateWrite(readOnly, NetworkFile, NetworkRoot.DurableId, null, false));
        Assert.Contains("could not verify", LibraryMountContinuity.EvaluateWrite(unavailable, NetworkFile, NetworkRoot.DurableId, null, false));
        Assert.Contains("could not verify", LibraryMountContinuity.EvaluateWrite(NetworkRoot, unavailable, NetworkRoot.DurableId, null, false));
        Assert.Contains("Run a scan", LibraryMountContinuity.EvaluateWrite(NetworkRoot, NetworkFile, null, null, false));
    }

    [Fact]
    public void RemountInSameSessionAndKnownMismatchRemainBlocked()
    {
        var remount = NetworkRoot with { MountId = "id-19" };
        Assert.Equal(NetworkRoot.DurableId, remount.DurableId);
        Assert.Contains("changed", LibraryMountContinuity.EvaluateWrite(remount, remount, NetworkRoot.DurableId, NetworkRoot, false));
        Assert.Contains("changed", LibraryMountContinuity.EvaluateWrite(NetworkRoot, NetworkFile, NetworkRoot.DurableId, NetworkRoot, true));
    }

    [Theory]
    [InlineData(1, true, false)]
    [InlineData(4, true, true)]
    [InlineData(6, false, true)]
    public async Task LongRunningReplacementRefusesWhenBackingStorageChanges(
        int refuseAt,
        bool originalRemains,
        bool stagedOutputRemains)
    {
        var dir = Directory.CreateTempSubdirectory("md-storage-commit-");
        try
        {
            var original = Path.Combine(dir.FullName, "movie.mkv");
            var output = Path.Combine(dir.FullName, "result.tmp.mkv");
            await File.WriteAllTextAsync(original, "old content");
            await File.WriteAllTextAsync(output, "verified replacement");
            var info = new FileInfo(original);
            var call = 0;
            var replacement = new VerifiedReplacementService(
                _ => throw new InvalidOperationException("This request does not recycle."),
                new SystemIOReplacementFileOperations(),
                null,
                verifyStorage: (_, _) => Task.FromResult<string?>(++call == refuseAt ? "mount changed" : null));
            var result = await replacement.ReplaceAsync(
                new ReplacementRequest(original, output, original, info.Length, info.LastWriteTimeUtc.Ticks, RecycleOriginal: false),
                _ => Task.FromResult<string?>(null),
                () => new PolicyDecision(true, FixReason.None),
                CancellationToken.None);

            Assert.Equal(stagedOutputRemains ? FixReason.RecoveryRequired : FixReason.AccessDenied, result.Reason);
            Assert.Equal(originalRemains, File.Exists(original));
            if (stagedOutputRemains)
            {
                Assert.NotNull(result.RecoveryPath);
                Assert.Equal("verified replacement", await File.ReadAllTextAsync(result.RecoveryPath));
            }
            else
            {
                Assert.Null(result.RecoveryPath);
                Assert.Equal("verified replacement", await File.ReadAllTextAsync(output));
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task NativeProbeOnLocalDirectoryAndMissingChildDoesNotWrite()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return;
        }

        var dir = Directory.CreateTempSubdirectory("md-storage-probe-");
        try
        {
            var baseline = await LibraryMountContinuity.ProbeAsync(dir.FullName, CancellationToken.None);
            Assert.True(baseline.HasIdentity);
            Assert.True(baseline.Directory);
            var child = Path.Combine(dir.FullName, "does-not-exist");
            var missing = await LibraryMountContinuity.ProbeAsync(child, CancellationToken.None);
            Assert.Equal(LibraryMountContinuity.StorageState.Missing, missing.State);
            Assert.Empty(dir.EnumerateFileSystemInfos());
        }
        finally
        {
            dir.Delete();
        }
    }
}
