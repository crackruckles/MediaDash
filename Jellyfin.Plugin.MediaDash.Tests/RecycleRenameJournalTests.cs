using System;
using System.IO;
using Jellyfin.Plugin.MediaDash.Fixers;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class RecycleRenameJournalTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "md-recycle-review-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnconfirmedRenameRetainsOriginalOrPayloadAndAllRecoveryRecords(bool serverMovedFile)
    {
        var bin = Path.Combine(_work, "mediadash", "recycle");
        var journal = Path.Combine(_work, "mediadash", RecycleRenameJournal.JournalDirectoryName);
        var batch = Directory.CreateDirectory(Path.Combine(bin, "20000101-000000-000-00000000")).FullName;
        var source = Path.Combine(_work, "film.mkv");
        var stored = Path.Combine(batch, "film.mkv");
        byte[] original = [13, 17, 23, 31];
        File.WriteAllBytes(source, original);
        var origin = Path.Combine(batch, RecycleBin.OriginManifestFileName);
        var owner = Path.Combine(batch, RecycleBin.OwnershipMarkerFileName);
        File.WriteAllText(origin, source + Environment.NewLine);
        File.WriteAllText(owner, "1");
        var renameCalls = 0;

        void Rename(string from, string to, bool isDirectory)
        {
            renameCalls++;
            Assert.False(isDirectory);
            Assert.True(RecycleRenameJournal.HasPending(batch));
            Assert.True(RecycleRenameJournal.HasBatchClaim(journal, batch));
            Assert.True(RecycleRenameJournal.HasClaim(journal, source));
            if (serverMovedFile)
            {
                MediaMoveSafety.RenameNoCopy(from, to, isDirectory);
            }

            throw new IOException("Simulated share disconnected before the reply was received.");
        }

        var error = Assert.Throws<RecycleRenameNeedsReviewException>(() =>
            RecycleRenameJournal.Rename(journal, source, batch, source, stored, false, Rename));
        Assert.DoesNotContain("unchanged", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, File.ReadAllBytes(serverMovedFile ? stored : source));
        Assert.Equal(source, Assert.Single(File.ReadAllLines(origin)));
        Assert.True(File.Exists(owner));
        Assert.True(RecycleRenameJournal.HasPending(batch));
        Assert.True(RecycleRenameJournal.HasClaim(journal, source));
        Assert.Throws<RecycleRenameNeedsReviewException>(() =>
            RecycleRenameJournal.Rename(journal, source, batch, source, stored, false, Rename));
        Assert.Equal(1, renameCalls);

        // Even if the remote side no longer exposes the pending marker, an independent
        // journal on the application data volume protects the entire batch.
        File.Delete(Path.Combine(batch, RecycleRenameJournal.PendingFileName));
        Assert.False(RecycleBin.IsOwnedBatchDirectory(batch, bin));
        Assert.Empty(RecycleBin.BuildEmptyPlan([bin], bin, bin, [stored]));
        var targetRoot = Directory.CreateDirectory(Path.Combine(_work, "other")).FullName;
        var consolidation = RecycleBin.ConsolidateBetween(bin, targetRoot, bin);
        Assert.Equal(0, consolidation.BatchesMoved);
        Assert.Equal(1, consolidation.BatchesSkipped);
        Assert.Equal(original, File.ReadAllBytes(serverMovedFile ? stored : source));
    }

    [Fact]
    public void AcknowledgedRenameRemovesFencesButKeepsRecycleProvenance()
    {
        var bin = Path.Combine(_work, "mediadash", "recycle");
        var journal = Path.Combine(_work, "mediadash", RecycleRenameJournal.JournalDirectoryName);
        var batch = Directory.CreateDirectory(Path.Combine(bin, "20000101-000000-000-00000000")).FullName;
        var source = Path.Combine(_work, "film.mkv");
        var target = Path.Combine(batch, "film.mkv");
        File.WriteAllText(source, "original");
        File.WriteAllText(Path.Combine(batch, RecycleBin.OriginManifestFileName), source);

        RecycleRenameJournal.Rename(journal, source, batch, source, target, false,
            (from, to, _) => File.Move(from, to));

        Assert.Equal("original", File.ReadAllText(target));
        Assert.True(File.Exists(Path.Combine(batch, RecycleBin.OriginManifestFileName)));
        Assert.False(RecycleRenameJournal.HasPending(batch));
        Assert.False(RecycleRenameJournal.HasClaim(journal, source));
        Assert.False(RecycleRenameJournal.HasBatchClaim(journal, batch));
        Assert.True(RecycleBin.IsOwnedBatchDirectory(batch, bin));
    }

    [Fact]
    public void ConsolidationLostAcknowledgementProtectsBothLocationsAndMovedPayload()
    {
        var root = Directory.CreateDirectory(Path.Combine(_work, "old")).FullName;
        var newRoot = Directory.CreateDirectory(Path.Combine(_work, "new")).FullName;
        var journal = Path.Combine(_work, "journal");
        const string leaf = "20000101-000000-000-00000000";
        var batch = Directory.CreateDirectory(Path.Combine(root, leaf)).FullName;
        var target = Path.Combine(newRoot, leaf);
        File.WriteAllText(Path.Combine(batch, "film.mkv"), "original");
        File.WriteAllText(Path.Combine(batch, RecycleBin.OwnershipMarkerFileName), "1");

        Assert.Throws<RecycleRenameNeedsReviewException>(() => RecycleRenameJournal.RenameBatch(
            journal, batch, target, (from, to, directory) =>
            {
                MediaMoveSafety.RenameNoCopy(from, to, directory);
                throw new IOException("Simulated acknowledgement loss after batch rename.");
            }));

        Assert.True(RecycleRenameJournal.HasBatchClaim(journal, batch));
        Assert.True(RecycleRenameJournal.HasBatchClaim(journal, target));
        Assert.True(RecycleRenameJournal.HasPending(target));
        Assert.Equal("original", File.ReadAllText(Path.Combine(target, "film.mkv")));
    }

    [Fact]
    public void ForceRestoreBackupStaysHeldUntilAnAcknowledgedRollback()
    {
        var bin = Path.Combine(_work, "mediadash", "recycle");
        var journal = Path.Combine(_work, "mediadash", RecycleRenameJournal.JournalDirectoryName);
        var batch = Directory.CreateDirectory(Path.Combine(bin, "20000101-000000-000-00000000")).FullName;
        var destination = Path.Combine(_work, "film.mkv");
        var occupant = Path.Combine(batch, "film.mkv");
        File.WriteAllText(destination, "previous content");

        RecycleRenameJournal.Rename(journal, destination, batch, destination, occupant, false,
            MediaMoveSafety.RenameNoCopy, holdAfterSuccess: true);

        Assert.False(RecycleRenameJournal.HasClaim(journal, destination));
        Assert.True(RecycleRenameJournal.HasBatchClaim(journal, batch));
        Assert.True(RecycleRenameJournal.HasPending(batch));
        Assert.Empty(RecycleBin.BuildEmptyPlan([bin], bin, bin, [occupant]));
        Assert.Equal("previous content", File.ReadAllText(occupant));

        RecycleRenameJournal.Rename(journal, destination, batch, occupant, destination, false,
            MediaMoveSafety.RenameNoCopy, reuseHeldBatch: true);

        Assert.False(RecycleRenameJournal.HasBatchClaim(journal, batch));
        Assert.False(RecycleRenameJournal.HasPending(batch));
        Assert.Equal("previous content", File.ReadAllText(destination));
    }

    public void Dispose()
    {
        if (Directory.Exists(_work))
        {
            Directory.Delete(_work, recursive: true);
        }
    }
}
