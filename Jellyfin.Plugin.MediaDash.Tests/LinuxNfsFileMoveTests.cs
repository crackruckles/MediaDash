using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.MediaDash.Fixers;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class LinuxNfsFileMoveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "md-nfs-fallback-" + Guid.NewGuid().ToString("N"));

    public LinuxNfsFileMoveTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "from"));
        Directory.CreateDirectory(Path.Combine(_root, "to"));
    }

    private string Source => Path.Combine(_root, "from", "movie.mkv");
    private string Target => Path.Combine(_root, "to", "movie.mkv");

    private LinuxNfsFileMove.Intent Prepare()
    {
        File.WriteAllText(Source, "original data");
        return Assert.IsType<LinuxNfsFileMove.Intent>(LinuxNfsFileMove.Capture(Source, Target));
    }

    private string[] Holds() => Directory.GetDirectories(Path.Combine(_root, "from"), LinuxNfsFileMove.HoldPrefix + "*");

    [Fact]
    public void ForcedUnsupportedRenameMovesRegularFileWithoutCopyAndSupportsReverseMove()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var before = Prepare();
        LinuxNfsFileMove.Move(Source, Target, before);
        Assert.False(File.Exists(Source));
        Assert.Equal("original data", File.ReadAllText(Target));
        Assert.Empty(Holds());
        var reverse = Assert.IsType<LinuxNfsFileMove.Intent>(LinuxNfsFileMove.Capture(Target, Source));
        Assert.True(before.Source.SameObject(reverse.Source));
        LinuxNfsFileMove.Move(Target, Source, reverse);
        Assert.Equal("original data", File.ReadAllText(Source));
        Assert.False(File.Exists(Target));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "to"), LinuxNfsFileMove.HoldPrefix + "*"));
    }

    [Fact]
    public void DestinationCreatedImmediatelyBeforeLinkCannotBeOverwritten()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var expected = Prepare();
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected, stage =>
        {
            if (stage == "BeforeLink")
            {
                File.WriteAllText(Target, "foreign data");
            }
        }));
        Assert.Equal("original data", File.ReadAllText(Source));
        Assert.Equal("foreign data", File.ReadAllText(Target));
        Assert.Empty(Holds());
    }

    [Fact]
    public void DestinationAlreadyOccupiedRefusesWithoutRecoveryMutation()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var expected = Prepare();
        File.WriteAllText(Target, "foreign data");
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected));
        Assert.Equal("original data", File.ReadAllText(Source));
        Assert.Equal("foreign data", File.ReadAllText(Target));
        Assert.Empty(Holds());
    }

    [Fact]
    public void SourceReplacedImmediatelyBeforeLinkDoesNotPublishTheReplacement()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var expected = Prepare();
        var originalElsewhere = Path.Combine(_root, "original-original.mkv");
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected, stage =>
        {
            if (stage == "BeforeLink")
            {
                File.Move(Source, originalElsewhere);
                File.WriteAllText(Source, "replacement data");
            }
        }));
        Assert.Equal("replacement data", File.ReadAllText(Source));
        Assert.Equal("original data", File.ReadAllText(originalElsewhere));
        if (File.Exists(Target))
        {
            Assert.Equal("original data", File.ReadAllText(Target));
        }
    }

    [Fact]
    public void DestinationSymlinkCreatedAfterPreviewCannotBeOverwritten()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var expected = Prepare();
        var foreign = Path.Combine(_root, "foreign.mkv");
        File.WriteAllText(foreign, "foreign data");
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected, stage =>
        {
            if (stage == "BeforeLink")
            {
                File.CreateSymbolicLink(Target, foreign);
            }
        }));
        Assert.Equal("original data", File.ReadAllText(Source));
        Assert.Equal("foreign data", File.ReadAllText(foreign));
        Assert.NotNull(new FileInfo(Target).LinkTarget);
    }

    [Fact]
    public void ExistingHardLinkWithLostReplyIsNotMistakenForASuccessfulMove()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var expected = Prepare();
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected, stage =>
        {
            if (stage == "BeforeLink")
            {
                var command = new ProcessStartInfo("/usr/bin/ln") { UseShellExecute = false };
                command.ArgumentList.Add("--");
                command.ArgumentList.Add(Source);
                command.ArgumentList.Add(Target);
                using var process = Process.Start(command)!;
                Assert.True(process.WaitForExit(5000));
                Assert.Equal(0, process.ExitCode);
            }
        }));
        Assert.Equal("original data", File.ReadAllText(Source));
        Assert.Equal("original data", File.ReadAllText(Target));
        Assert.True(File.Exists(Path.Combine(Assert.Single(Holds()), ".mediadash-nfs-intent.json")));
        File.Delete(Target);
        // Even with the destination gone, an unresolved intent prevents retrying.
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected));
        Assert.Equal("original data", File.ReadAllText(Source));
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public void DestinationDirectoryCreatedBeforeLinkIsPreserved()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var expected = Prepare();
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected, stage =>
        {
            if (stage == "BeforeLink")
            {
                Directory.CreateDirectory(Target);
                File.WriteAllText(Path.Combine(Target, "foreign.bin"), "foreign data");
            }
        }));
        Assert.Equal("original data", File.ReadAllText(Source));
        Assert.Equal("foreign data", File.ReadAllText(Path.Combine(Target, "foreign.bin")));
    }

    [Theory]
    [InlineData("Linked")]
    [InlineData("Held")]
    [InlineData("BeforePrivateUnlink")]
    public void InterruptedMovePreservesOriginalAndLeavesDurableRecoveryFence(string phase)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var expected = Prepare();
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected, stage =>
        {
            if (stage == phase)
            {
                throw new IOException("simulated interruption");
            }
        }));
        var hold = Assert.Single(Holds());
        Assert.True(File.Exists(Path.Combine(hold, ".mediadash-nfs-intent.json")));
        Assert.Equal("original data", File.ReadAllText(Target));
        var survivor = phase == "Linked" ? Source : Path.Combine(hold, "payload");
        Assert.Equal("original data", File.ReadAllText(survivor));
        Assert.True(LinuxNfsFileMove.IsHoldPath(Path.Combine(hold, "payload")));
    }

    [Fact]
    public void SourceReplacedBetweenPublicationAndCaptureIsNeverUnlinked()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var expected = Prepare();
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected, stage =>
        {
            if (stage != "BeforeHold")
            {
                return;
            }

            File.Delete(Source);
            File.WriteAllText(Source, "replacement data");
        }));
        Assert.Equal("original data", File.ReadAllText(Target));
        var hold = Assert.Single(Holds());
        Assert.Equal("replacement data", File.ReadAllText(Path.Combine(hold, "payload")));
        Assert.True(File.Exists(Path.Combine(hold, ".mediadash-nfs-intent.json")));
    }

    [Fact]
    public void DestinationRemovedAfterSourceCaptureLeavesPrivateOriginalIntact()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var expected = Prepare();
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected, stage =>
        {
            if (stage == "BeforePrivateUnlink")
            {
                File.Delete(Target);
            }
        }));
        var hold = Assert.Single(Holds());
        Assert.Equal("original data", File.ReadAllText(Path.Combine(hold, "payload")));
    }

    [Fact]
    public void DestinationReplacedAfterSourceCaptureKeepsBothTheReplacementAndTheOriginal()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var expected = Prepare();
        Assert.Throws<IOException>(() => LinuxNfsFileMove.Move(Source, Target, expected, stage =>
        {
            if (stage == "BeforePrivateUnlink")
            {
                File.Delete(Target);
                File.WriteAllText(Target, "replacement target");
            }
        }));
        Assert.Equal("replacement target", File.ReadAllText(Target));
        Assert.Equal("original data", File.ReadAllText(Path.Combine(Assert.Single(Holds()), "payload")));
    }

    [Fact]
    public void UnsupportedPathHasToBeVerifiedNfsNotACollision()
    {
        const string nfs = "42 1 0:10 / /mnt/media rw - nfs4 server:/share rw";
        const string ext4 = "43 1 0:11 / /mnt/local rw - ext4 /dev/sda1 rw";
        Assert.True(LinuxNfsFileMove.IsNfs(42, [nfs, ext4]));
        Assert.False(LinuxNfsFileMove.IsNfs(43, [nfs, ext4]));
        Assert.False(LinuxNfsFileMove.IsNfs(42, [nfs, nfs]));
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var expected = Prepare();
        Assert.False(LinuxNfsFileMove.Eligible(17, expected));
        Assert.False(LinuxNfsFileMove.Eligible(18, expected));
        Assert.False(LinuxNfsFileMove.Eligible(22, null));
    }

    [Fact]
    public void RefusesDirectoryAndSymbolicLinkFallback()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        Directory.CreateDirectory(Source);
        Assert.Null(LinuxNfsFileMove.Capture(Source, Target));
        Directory.Delete(Source);
        File.WriteAllText(Target, "foreign data");
        File.CreateSymbolicLink(Source, Target);
        Assert.Null(LinuxNfsFileMove.Capture(Source, Target));
        Assert.Equal("foreign data", File.ReadAllText(Target));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
