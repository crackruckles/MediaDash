using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Plugin.MediaDash.Fixers;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class MountedRecycleFallbackTests
{
    [Fact]
    public void ReadOnlyMountRootFallsBackToLibraryOnSameMount()
    {
        var mount = Path.GetFullPath("mount");
        var library = Path.Combine(mount, "library");
        var calls = new List<string>();
        var root = MountedRecycleRoots.GetOrCreateOnSourceFilesystem(Path.Combine(library, "film.mkv"), mount,
            [library], _ => mount, parent =>
            {
                calls.Add(parent);
                return parent == mount ? throw new IOException("Read-only file system") : Path.Combine(parent, ".bin");
            });
        Assert.Equal(Path.Combine(library, ".bin"), root);
        Assert.Equal([mount, library], calls);
    }

    [Fact]
    public void RootFilesystemSourceUsesLibraryInsteadOfRejectingRecovery()
    {
        var mount = Path.GetPathRoot(Path.GetFullPath("."))!;
        var library = Path.Combine(mount, "library");
        Assert.Equal(Path.Combine(library, ".bin"), MountedRecycleRoots.GetOrCreateOnSourceFilesystem(
            Path.Combine(library, "film.mkv"), mount, [library], _ => mount, parent => Path.Combine(parent, ".bin")));
    }

    [Fact]
    public void FallbackNeverUsesLibraryOnDifferentFilesystem()
    {
        var mount = Path.GetFullPath("mount");
        var library = Path.Combine(mount, "nested");
        Assert.Null(MountedRecycleRoots.GetOrCreateOnSourceFilesystem(Path.Combine(library, "film.mkv"), mount,
            [library], _ => "other-mount", _ => throw new UnauthorizedAccessException()));
    }
}
