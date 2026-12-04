using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Fixers;
using Jellyfin.Plugin.MediaDash.Scanners;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

/// <summary>Issue #102: NAS and operating-system housekeeping is never library debris.</summary>
[Collection("MediaDashDb")]
public sealed class SystemFolderFilterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "md-sysfolder-" + Guid.NewGuid().ToString("N"));

    public SystemFolderFilterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("@eaDir", true, true)]
    [InlineData("@EADIR", true, true)]
    [InlineData("#recycle", true, false)]
    [InlineData("#snapshot", true, false)]
    [InlineData(".@__thumb", true, true)]
    [InlineData("@Recycle", true, false)]
    [InlineData("$RECYCLE.BIN", true, false)]
    [InlineData("System Volume Information", true, false)]
    [InlineData("lost+found", true, false)]
    [InlineData("Thumbs.db", true, true)]
    [InlineData(".DS_Store", true, true)]
    [InlineData("._Movie.mkv", true, true)]
    [InlineData(".Trash-1000", true, false)]
    [InlineData(".stfolder", true, false)]
    [InlineData(".actors", true, false)]
    [InlineData("Movie (2020)", false, false)]
    [InlineData("Season 01", false, false)]
    [InlineData("Movie.trickplay", false, false)]
    [InlineData("metadata", false, false)]
    public void ClassifiesNames(string name, bool system, bool disposable)
    {
        Assert.Equal(system, SystemFolderFilter.IsSystemName(name));
        Assert.Equal(disposable, SystemFolderFilter.IsDisposableName(name));
    }

    [Fact]
    public void JudgesSegmentsBelowTheLibraryRootOnly()
    {
        var hiddenRoot = Path.Combine(_root, ".media");
        var movie = Path.Combine(hiddenRoot, "Movie (2020)", "Movie.mkv");
        Assert.False(SystemFolderFilter.IsInsideSystemEntry(movie, hiddenRoot));
        Assert.True(SystemFolderFilter.IsInsideSystemEntry(Path.Combine(hiddenRoot, "Movie (2020)", "@eaDir", "Movie.mkv", "SYNOINDEX_MEDIA_INFO"), hiddenRoot));
        Assert.False(SystemFolderFilter.IsInsideSystemEntry(hiddenRoot, hiddenRoot));
        Assert.True(SystemFolderFilter.IsInsideSystemEntry(Path.Combine(hiddenRoot, "@eaDir"), new[] { _root, hiddenRoot }));
        Assert.False(SystemFolderFilter.IsInsideSystemEntry(movie, new[] { _root, hiddenRoot }));
    }

    [Fact]
    public void SynologyLayoutProducesNoOrphanFindings()
    {
        Write("@eaDir/SYNOINDEX_DIR_INFO");
        Write("Movie (2020)/Movie (2020).mkv");
        Write("Movie (2020)/@eaDir/Movie (2020).mkv/SYNOINDEX_MEDIA_INFO");
        Write("Movie (2020)/@eaDir/Movie (2020).mkv/SYNOVIDEO_VIDEO_SCREENSHOT.jpg");
        Write("Show (2019)/Season 01/Show S01E01.mkv");
        Write("Show (2019)/Season 01/@eaDir/Show S01E01.mkv/SYNOINDEX_MEDIA_INFO");
        Write("Show (2019)/@eaDir/poster.jpg/SYNOPHOTO_THUMB_XL.jpg");
        Write("Show (2019)/Season 01/@eaDir/Show S01E01.en.srt/SYNOINDEX_MEDIA_INFO");
        Write("Show (2019)/Season 01/@eaDir/Orphan.en.srt");
        Write("Movie (2020)/@eaDir/Movie (2020).trickplay/320 - 10x10/0.jpg");
        Write("#recycle/Old Movie (1999)/Old Movie.nfo");

        var issues = new List<Issue>();
        var roots = new[] { _root };
        OrphanCleanupScanner.DetectEmptyFolders(roots, issues, CancellationToken.None, videoLibraryRoots: new HashSet<string> { _root });
        OrphanCleanupScanner.DetectOrphanSubtitles(roots, issues, CancellationToken.None);
        OrphanCleanupScanner.DetectOrphanTrickplay(roots, issues, CancellationToken.None);

        Assert.Empty(issues);
    }

    [Theory]
    [InlineData("#recycle")]
    [InlineData("@Recently-Snapshot")]
    [InlineData(".zfs")]
    [InlineData(".snapshot")]
    [InlineData("lost+found")]
    [InlineData(".Trash-1000")]
    [InlineData(".unknown-user-folder")]
    [InlineData("._NotAnAppleDoubleDirectory")]
    [InlineData("@eaDir/#recycle")]
    public void AProtectedSubtreeIsPrunedButKeepsItsAncestor(string protectedChild)
    {
        Write("Parent/Nested/" + protectedChild + "/Movie.mkv");
        Write("Parent/Nested/" + protectedChild + "/NeverFlag.en.srt");
        Write("Parent/Nested/" + protectedChild + "/NeverFlag.trickplay/images.jpg");
        Write("Ordinary/Movie.mkv");
        var parent = Path.Combine(_root, "Parent");

        Assert.True(SystemFolderFilter.ContainsProtectedEntries(parent));
        Assert.True(OrphanCleanupScanner.SubtreeHasMediaOrCompanions(parent, videoLibrary: true));
        Assert.True(OrphanCleanupScanner.HasPlayableMedia(parent));
        var paths = SystemFolderFilter.EnumerateEntries(_root, false, cancellationToken: CancellationToken.None)
            .OfType<FileInfo>().Select(info => info.FullName).ToArray();
        Assert.Equal(Path.Combine(_root, "Ordinary", "Movie.mkv"), Assert.Single(paths));

        var findings = new List<Issue>();
        OrphanCleanupScanner.DetectEmptyFolders([_root], findings, CancellationToken.None);
        OrphanCleanupScanner.DetectOrphanSubtitles([_root], findings, CancellationToken.None);
        OrphanCleanupScanner.DetectOrphanTrickplay([_root], findings, CancellationToken.None);
        Assert.Empty(findings);
    }

    [Fact]
    public void LookalikeRecycleNameAndRealCompanionsRemainOrdinaryContent()
    {
        Write("Ordinary/recycle (#recycle)/Movie.mkv");
        Write("Ordinary/recycle (#recycle)/Movie.en.srt");
        Write("Ordinary/recycle (#recycle)/Movie.nfo");
        Write("Ordinary/recycle (#recycle)/poster.jpg");
        var parent = Path.Combine(_root, "Ordinary");
        Assert.False(SystemFolderFilter.ContainsProtectedEntries(parent));
        Assert.True(OrphanCleanupScanner.HasPlayableMedia(parent));
        Assert.Equal(4, SystemFolderFilter.EnumerateEntries(parent, false, cancellationToken: CancellationToken.None)
            .OfType<FileInfo>().Count());
    }

    [Fact]
    public void ReleaseFolderLeftWithOnlySynologyThumbnailsIsFlaggedOnce()
    {
        // Before #102 the SYNOPHOTO thumbnail counted as a picture, so this leftover was never reported.
        Write("Show.S01E01.1080p-GRP/@eaDir/Show.S01E01.1080p-GRP.mkv/SYNOPHOTO_THUMB_XL.jpg");
        Write("Show.S01E01.1080p-GRP/@eaDir/Show.S01E01.1080p-GRP.mkv/SYNOINDEX_MEDIA_INFO");
        Write("Show.S01E01.1080p-GRP/poster.jpg");

        var issues = new List<Issue>();
        OrphanCleanupScanner.DetectEmptyFolders(new[] { _root }, issues, CancellationToken.None, videoLibraryRoots: new HashSet<string> { _root });

        var issue = Assert.Single(issues);
        Assert.Equal(Path.Combine(_root, "Show.S01E01.1080p-GRP"), issue.Path);
        Assert.False(OrphanCleanupScanner.HasPlayableMedia(issue.Path));
    }

    [Fact]
    public void OtherHostHousekeepingIsNeverFlaggedAndAppleDoubleIsNotVideo()
    {
        Write("Movie (2020)/Movie (2020).mkv");
        Write("Movie (2020)/.@__thumb/default.jpg");
        Write("$RECYCLE.BIN/S-1-5-21/$R0001.nfo");
        Write(".stfolder/marker");
        Write(".Trash-1000/files/Old.nfo");
        Write("Gone/._Gone.mkv");
        Write("Gone/.DS_Store");

        var issues = new List<Issue>();
        OrphanCleanupScanner.DetectEmptyFolders(new[] { _root }, issues, CancellationToken.None);

        var issue = Assert.Single(issues);
        Assert.Equal(Path.Combine(_root, "Gone"), issue.Path);
        Assert.False(OrphanCleanupScanner.SubtreeHasMediaOrCompanions(issue.Path));
        Assert.False(OrphanCleanupScanner.HasPlayableMedia(issue.Path));
    }

    [Fact]
    public void FoldersExcludedByDotIgnoreAreSkipped()
    {
        Write("Excluded/.ignore");
        Write("Excluded/junk.nfo");
        Write("Excluded/Sub/orphan.en.srt");

        var issues = new List<Issue>();
        OrphanCleanupScanner.DetectEmptyFolders(new[] { _root }, issues, CancellationToken.None);
        OrphanCleanupScanner.DetectOrphanSubtitles(new[] { _root }, issues, CancellationToken.None);

        Assert.Empty(issues);
    }

    [Theory]
    [InlineData("@eaDir")]
    [InlineData("Movie (2020)/@eaDir")]
    [InlineData("Movie (2020)/@eaDir/Orphan.en.srt")]
    public async Task FindingsApprovedBeforeTheFilterNeverRun(string relative)
    {
        var target = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        var isFile = Path.HasExtension(target) && !target.EndsWith("@eaDir", StringComparison.Ordinal);
        if (isFile)
        {
            Write(relative);
        }
        else
        {
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "SYNOINDEX_DIR_INFO"), "index");
        }

        var library = DispatchProxy.Create<ILibraryManager, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)library).Call = (method, _) =>
            method.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo> { new() { ItemId = "owned", Locations = [_root] } } : null;
        var fixer = new OrphanCleanupFixer(new LibraryGuard(library), null!, NullLogger<OrphanCleanupFixer>.Instance);
        var kind = isFile ? OrphanCleanupScanner.KindOrphanSubtitle : OrphanCleanupScanner.KindEmptyFolder;
        var issue = new Issue { Type = IssueType.OrphanedDebris, Path = target, DetailsJson = JsonSerializer.Serialize(new { kind }) };

        var result = await fixer.FixAsync(issue, null, CancellationToken.None);

        Assert.Equal(FixReason.NothingToRemove, result.Reason);
        Assert.True(isFile ? File.Exists(target) : Directory.Exists(target));
    }

    [Fact]
    public void UpgradeCleanupRemovesOpenSystemFolderFindingsOnly()
    {
        var dbFolder = Path.Combine(_root, "..", "md-sysfolder-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dbFolder);
        try
        {
            var db = new MediaDashDb(Path.Combine(dbFolder, "fixture.db"));
            Issue Orphan(string relative) => new()
            {
                Type = IssueType.OrphanedDebris,
                Path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar)),
                DetailsJson = JsonSerializer.Serialize(new { kind = OrphanCleanupScanner.KindEmptyFolder }),
                DetectedAtUtc = DateTime.UtcNow
            };
            db.Issues.ReplaceDetectedIssues(IssueType.OrphanedDebris, new[] { Orphan("@eaDir"), Orphan("Movie (2020)/@eaDir"), Orphan("Junk"), Orphan("Show/#recycle"), Orphan(".hack Sign (2002)/old.en.srt") });
            var queued = db.Issues.GetIssues(IssueType.OrphanedDebris).Single(i => i.Path.EndsWith("Movie (2020)" + Path.DirectorySeparatorChar + "@eaDir", StringComparison.Ordinal));
            db.Issues.BulkUpdateOpenIssueStatus(new[] { queued.Id }, IssueStatus.Queued);

            var removed = ScheduledTasks.SystemFolderFindingsCleanup.Purge(db.Issues, new[] { _root });

            Assert.Equal(3, removed);
            var left = db.Issues.GetIssues();
            Assert.Equal(2, left.Count);
            Assert.Contains(left, issue => issue.Path.EndsWith("Junk", StringComparison.Ordinal));
            Assert.Contains(left, issue => issue.Path.Contains(".hack Sign (2002)", StringComparison.Ordinal));
            Assert.Equal(0, ScheduledTasks.SystemFolderFindingsCleanup.Purge(db.Issues, Array.Empty<string>()));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dbFolder, recursive: true);
        }
    }

    private void Write(string relative)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }
}
