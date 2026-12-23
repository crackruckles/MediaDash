using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Analytics;
using Jellyfin.Plugin.MediaDash.Api;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Fixers;
using Jellyfin.Plugin.MediaDash.ScheduledTasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

[Collection("MediaDashDb")]
public sealed class FixApprovalTests : IDisposable
{
    private readonly Plugin? _previous = Plugin.Instance;
    private readonly RunState? _previousState = Plugin.AttachedRunState;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "md-approval-" + Guid.NewGuid().ToString("N"));
    private readonly MediaDashDb _db;
    private readonly PluginConfiguration _config = new();
    private readonly MediaDashController _controller;
    private readonly RunState _state = new();
    private readonly FixRunSummary? _previousSummary = Plugin.LastFixRun;

    public FixApprovalTests()
    {
        Directory.CreateDirectory(_root);
        _db = new MediaDashDb(Path.Combine(_root, "test.db"));
        var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        typeof(Plugin).BaseType!.GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, _config);
        typeof(Plugin).GetProperty("Instance")!.SetValue(null, plugin);
        _controller = Controller();
    }

    private MediaDashController Controller(ITaskManager? manager = null, IFixer[]? fixers = null) => new(_db, _db.Issues, _db.History, manager!, null!, null!, null!, null!,
        [], [], null!, null!, _state, null!, null!, null!, fixers);

    [Fact]
    public void ApprovalWithoutARegisteredFixerExplainsTheRestriction()
    {
        var issue = Seed(IssueType.AudioLanguage);
        var controller = Controller(fixers: []);
        var blocked = Assert.IsType<ConflictObjectResult>(controller.ApproveIssue(issue.Id));
        Assert.Contains("No fixer", Assert.IsType<string>(blocked.Value));
        Assert.Equal(0, controller.ApproveAll().Value);
        Assert.IsType<ConflictObjectResult>(controller.ApproveAll(IssueType.AudioLanguage).Result);
        Assert.Equal(IssueStatus.Detected, _db.Issues.GetIssue(issue.Id)!.Status);
    }

    [Fact]
    public void ProtectedIssueCannotBeApprovedInSingleOrBulkPaths()
    {
        var library = DispatchProxy.Create<ILibraryManager, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)library).Call = (method, _) => method.Name == "GetVirtualFolders"
            ? new List<VirtualFolderInfo> { new() { Locations = [_root] } } : null;
        var protection = new ProtectionService(_db.Protection, library);
        _db.Protection.Add(new ProtectionRule { Kind = "folder", Target = _root, FixersMask = "*", CreatedAtUtc = DateTime.UtcNow });
        var controller = new MediaDashController(_db, _db.Issues, _db.History, null!, null!, null!, library, null!,
            [], [], null!, new LibraryGuard(library), _state, null!, null!, protection);
        var issue = Seed(IssueType.AudioLanguage);
        Assert.Contains("protected", Assert.IsType<string>(Assert.IsType<ConflictObjectResult>(controller.ApproveIssue(issue.Id)).Value));
        Assert.Equal(0, controller.ApproveAll().Value);
        Assert.IsType<ConflictObjectResult>(controller.BulkUpdateIssues(new BulkIssueRequest { Action = "Approve", Ids = [issue.Id] }).Result);
        Assert.Equal(IssueStatus.Detected, _db.Issues.GetIssue(issue.Id)!.Status);
    }

    [Fact]
    public void ApprovalRefusesDisabledLibraryInSingleAndBulkPaths()
    {
        var library = DispatchProxy.Create<ILibraryManager, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)library).Call = (method, _) => method.Name == "GetVirtualFolders"
            ? new List<VirtualFolderInfo> { new() { ItemId = "enabled", Locations = [Path.Combine(_root, "other")] } } : null;
        var guard = new LibraryGuard(library);
        var controller = new MediaDashController(_db, _db.Issues, _db.History, null!, null!, null!, library, null!,
            [], [], null!, guard, _state, null!, null!, new ProtectionService(_db.Protection, library));
        var issue = Seed(IssueType.AudioLanguage);
        Assert.Contains("library", Assert.IsType<string>(Assert.IsType<ConflictObjectResult>(controller.ApproveIssue(issue.Id)).Value));
        Assert.Equal(0, controller.ApproveAll().Value);
        Assert.IsType<ConflictObjectResult>(controller.BulkUpdateIssues(new BulkIssueRequest { Action = "Approve", Ids = [issue.Id] }).Result);
        var listed = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<IssueDto>>(Assert.IsType<OkObjectResult>(controller.GetIssues().Result).Value));
        Assert.Contains("library", listed.FixBlockedReason!);
        Assert.Equal(IssueStatus.Detected, _db.Issues.GetIssue(issue.Id)!.Status);
    }

    [Theory]
    [InlineData(IssueType.Quality)]
    [InlineData(IssueType.Playability)]
    public void ReportOnlyFindingsStayVisibleAndCannotBeApproved(IssueType type)
    {
        var issue = Seed(type, "{\"fixerAvailable\":false}");
        var blocked = Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(issue.Id));
        Assert.Contains("report-only", Assert.IsType<string>(blocked.Value));
        Assert.Equal(0, _controller.ApproveAll().Value);
        Assert.IsType<ConflictObjectResult>(_controller.BulkUpdateIssues(new BulkIssueRequest { Action = "Approve", Ids = [issue.Id] }).Result);
        var listed = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<IssueDto>>(Assert.IsType<OkObjectResult>(_controller.GetIssues().Result).Value));
        Assert.Contains("report-only", listed.FixBlockedReason!);
        Assert.Equal(IssueStatus.Detected, _db.GetIssueStatus(issue.Id));
    }

    [Theory]
    [InlineData(IssueType.Ungrouped)]
    [InlineData(IssueType.Misplaced)]
    public void LegacyMoveFindingsRequireScanInsteadOfSettings(IssueType type)
    {
        var issue = Seed(type, "{\"action\":\"MoveFolder\"}");
        var listed = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<IssueDto>>(Assert.IsType<OkObjectResult>(_controller.GetIssues().Result).Value));
        Assert.True(listed.FixRequiresRescan);
        Assert.Contains("Re-scan", listed.FixBlockedReason!);
        Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(issue.Id));
        Assert.Equal(IssueStatus.Detected, _db.GetIssueStatus(issue.Id));
    }

    [Fact]
    public void ChangedMoveSettingsExplainWhyARescanIsNeededWithoutAllowingApproval()
    {
        _config.UngroupedFixMode = FixMode.ManualApprove;
        var source = Path.Combine(_root, "Movie.mkv");
        var destination = Path.Combine(_root, "Movie (2020)", "Movie.mkv");
        File.WriteAllText(source, "original");
        var issue = MediaMoveTestApproval.Create(_db, _config, [], IssueType.Ungrouped, source, destination);
        Assert.NotNull(MediaMovePlan.ReadIssue(issue));
        _db.Issues.TryTransitionIssueStatus(issue.Id, [IssueStatus.Queued], IssueStatus.Detected);
        _config.MusicTargetPath = Path.Combine(_root, "Music");

        var listed = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<IssueDto>>(Assert.IsType<OkObjectResult>(_controller.GetIssues().Result).Value));
        Assert.True(listed.FixRequiresRescan);
        Assert.Contains("Move settings changed", listed.FixBlockedReason!);
        Assert.Contains("Scan now to rebuild the preview", listed.FixBlockedReason!);
        Assert.Contains("Scanning does not move files", listed.FixBlockedReason!);
        Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(issue.Id));
        Assert.Equal(IssueStatus.Detected, _db.GetIssueStatus(issue.Id));
        Assert.Equal("original", File.ReadAllText(source));
        Assert.False(File.Exists(destination));
    }

    [Theory]
    [InlineData("single", false)]
    [InlineData("bulk", false)]
    [InlineData("all", false)]
    [InlineData("single", true)]
    public void OrphanFolderApprovalChecksCurrentTree(string via, bool missing)
    {
        const IssueType Type = IssueType.OrphanedDebris;
        var changed = Directory.CreateDirectory(Path.Combine(_root, "Changed")).FullName;
        var safe = Directory.CreateDirectory(Path.Combine(_root, "Safe")).FullName;
        Directory.CreateDirectory(Path.Combine(changed, "@eaDir"));
        Directory.CreateDirectory(Path.Combine(safe, "@eaDir"));
        File.WriteAllText(Path.Combine(safe, "@eaDir", "SYNOPHOTO_THUMB_XL.jpg"), "cache");
        _db.Issues.ReplaceDetectedIssues(Type, new[] { changed, safe }.Select(path => new Issue
        {
            Type = Type, Path = path, DetailsJson = "{\"kind\":\"EmptyFolder\"}", DetectedAtUtc = DateTime.UtcNow,
        }).ToList());
        if (missing)
        {
            Directory.Delete(changed, recursive: true);
        }
        else
        {
            var payload = Directory.CreateDirectory(Path.Combine(changed, "@eaDir", "#recycle"));
            File.WriteAllText(Path.Combine(payload.FullName, "retained.txt"), "keep me");
        }

        var issues = _db.Issues.GetIssues(Type);
        var stale = issues.Single(i => i.Path == changed);
        var safeRow = issues.Single(i => i.Path == safe);
        switch (via)
        {
            case "single":
                var reason = Assert.IsType<string>(Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(stale.Id)).Value);
                Assert.Contains(missing ? "could not be fully inspected" : "protected entries", reason);
                Assert.IsType<NoContentResult>(_controller.ApproveIssue(safeRow.Id));
                break;
            case "bulk":
                Assert.Equal(1, _controller.BulkUpdateIssues(new BulkIssueRequest { Action = "Approve", Ids = [stale.Id, safeRow.Id] }).Value);
                break;
            default:
                Assert.Equal(1, _controller.ApproveAll(Type).Value);
                break;
        }

        Assert.Equal(IssueStatus.Detected, _db.GetIssueStatus(stale.Id));
        Assert.Equal(IssueStatus.Queued, _db.GetIssueStatus(safeRow.Id));
        if (!missing)
        {
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(changed, "@eaDir", "#recycle", "retained.txt")));
        }
    }

    [Fact]
    public void OrphanFolderApprovalBoundsInspectionInsideRegenerableCache()
    {
        var path = Directory.CreateDirectory(Path.Combine(_root, "LargeCache")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(path, "@eaDir"));
        for (var i = 0; i < 4100; i++)
        {
            File.WriteAllText(Path.Combine(cache.FullName, i + ".jpg"), string.Empty);
        }

        _db.Issues.ReplaceDetectedIssues(IssueType.OrphanedDebris,
            [new Issue { Type = IssueType.OrphanedDebris, Path = path, DetailsJson = "{\"kind\":\"EmptyFolder\"}", DetectedAtUtc = DateTime.UtcNow }]);
        var issue = Assert.Single(_db.Issues.GetIssues(IssueType.OrphanedDebris));
        Assert.Contains("could not be fully inspected", Assert.IsType<string>(Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(issue.Id)).Value));
        Assert.Equal(IssueStatus.Detected, _db.GetIssueStatus(issue.Id));
    }


    private Issue Seed(IssueType type, string details = "{}")
    {
        _db.Issues.ReplaceDetectedIssues(type, [new Issue { Type = type, Path = Path.Combine(_root, type + ".mkv"), DetailsJson = details, DetectedAtUtc = DateTime.UtcNow }]);
        return Assert.Single(_db.Issues.GetIssues(type));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("not json", false)]
    [InlineData("null", false)]
    [InlineData("[]", false)]
    [InlineData("{}", false)]
    [InlineData("{\"fixerAvailable\":true}", false)]
    [InlineData("{\"fixerAvailable\":false}", true)]
    public void ReportOnlyMetadataIsExplicitAndToleratesMalformedRows(string details, bool reportOnly)
        => Assert.Equal(reportOnly, new Issue { DetailsJson = details }.IsReportOnly);

    [Theory]
    [InlineData(FixMode.Off, false, "Off")]
    [InlineData(FixMode.ManualApprove, true, "Fix order")]
    public void SingleApprovalRefusesBlockedModeWithoutQueuing(FixMode mode, bool disabled, string hint)
    {
        _config.AudioFixMode = mode;
        _config.FixerDisabled = disabled ? ["AudioLanguage"] : [];
        var issue = Seed(IssueType.AudioLanguage);
        var result = Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(issue.Id));
        Assert.Contains(hint, Assert.IsType<string>(result.Value));
        Assert.Equal(IssueStatus.Detected, _db.Issues.GetIssue(issue.Id)!.Status);
    }

    [Fact]
    public void SwitchingToAskMeFirstAllowsApprovalWithoutRescanning()
    {
        _config.AudioFixMode = FixMode.Off;
        var issue = Seed(IssueType.AudioLanguage);
        Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(issue.Id));
        _config.AudioFixMode = FixMode.ManualApprove;
        Assert.IsType<NoContentResult>(_controller.ApproveIssue(issue.Id));
        Assert.Equal(IssueStatus.Queued, _db.Issues.GetIssue(issue.Id)!.Status);
        Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(issue.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BulkApprovalQueuesOnlyEnabledTypes(bool legacy)
    {
        _config.AudioFixMode = FixMode.ManualApprove;
        _config.TranscodeFixMode = FixMode.Off;
        var allowed = Seed(IssueType.AudioLanguage);
        var blocked = Seed(IssueType.Quality);
        var result = legacy ? _controller.ApproveAll() : _controller.BulkUpdateIssues(new BulkIssueRequest { Ids = [allowed.Id, blocked.Id], Action = "Approve" });
        Assert.Equal(1, result.Value);
        Assert.Equal(IssueStatus.Queued, _db.Issues.GetIssue(allowed.Id)!.Status);
        Assert.Equal(IssueStatus.Detected, _db.Issues.GetIssue(blocked.Id)!.Status);
    }

    [Fact]
    public void StaleRemovalRequiresIndividualApproval()
    {
        _config.StaleFixMode = FixMode.ManualApprove;
        var stale = Seed(IssueType.Stale);
        Assert.Equal(0, _controller.ApproveAll().Value);
        Assert.IsType<ConflictObjectResult>(_controller.ApproveAll(IssueType.Stale).Result);
        Assert.IsType<ConflictObjectResult>(_controller.BulkUpdateIssues(new BulkIssueRequest { Action = "Approve", Ids = [stale.Id] }).Result);
        Assert.Equal(IssueStatus.Detected, _db.Issues.GetIssue(stale.Id)!.Status);
        Assert.IsType<NoContentResult>(_controller.ApproveIssue(stale.Id));
        Assert.Equal(IssueStatus.Queued, _db.Issues.GetIssue(stale.Id)!.Status);
    }

    [Fact]
    public void StaleShowApprovalTargetsOnlyReviewedEpisodesAndLeavesBlockedRowsAlone()
    {
        _config.StaleFixMode = FixMode.ManualApprove;
        var firstSeries = Guid.NewGuid();
        var secondSeries = Guid.NewGuid();
        Episode EpisodeFor(Guid seriesId, string name) => new() { Id = Guid.NewGuid(), SeriesId = seriesId, SeriesName = "Same Name", Path = Path.Combine(_root, name + ".mkv") };
        var selected = EpisodeFor(firstSeries, "selected");
        var unselected = EpisodeFor(firstSeries, "unselected");
        var blocked = EpisodeFor(firstSeries, "blocked");
        var different = EpisodeFor(secondSeries, "different");
        BaseItem[] items = [selected, unselected, blocked, different];
        _db.Issues.ReplaceDetectedIssues(IssueType.Stale, items.Select(item => new Issue
        {
            ItemId = item.Id, Path = item.Path, Type = IssueType.Stale,
            DetailsJson = item == blocked ? "{\"warnings\":[{\"blocking\":true}]}" : "{}",
        }).ToArray());
        var rows = _db.Issues.GetIssues(IssueType.Stale).ToDictionary(i => i.ItemId);
        var library = DispatchProxy.Create<ILibraryManager, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)library).Call = (method, _) => method.Name == "GetItemList" ? items : null;
        var controller = new MediaDashController(_db, _db.Issues, _db.History, null!, null!, null!, library, null!,
            [], [], null!, null!, _state, null!, null!, null!);

        var listed = Assert.IsAssignableFrom<IReadOnlyList<IssueDto>>(Assert.IsType<OkObjectResult>(controller.GetIssues(openOnly: true).Result).Value);
        Assert.Equal(firstSeries, listed.Single(i => i.ItemId == selected.Id).StaleSeriesId);
        Assert.Equal(secondSeries, listed.Single(i => i.ItemId == different.Id).StaleSeriesId);
        long Id(BaseItem item) => rows[item.Id].Id;
        IssueStatus Status(BaseItem item) => _db.Issues.GetIssue(Id(item))!.Status;

        var conflict = controller.BulkUpdateIssues(new BulkIssueRequest { Action = "Approve", StaleSeriesId = firstSeries, Ids = [Id(selected), Id(different)] });
        Assert.IsType<ConflictObjectResult>(conflict.Result);
        Assert.Equal(IssueStatus.Detected, Status(selected));
        Assert.Equal(1, controller.BulkUpdateIssues(new BulkIssueRequest { Action = "Approve", StaleSeriesId = firstSeries, Ids = [Id(selected), Id(blocked)] }).Value);
        Assert.Equal(IssueStatus.Queued, Status(selected));
        Assert.Equal(IssueStatus.Detected, Status(unselected));
        Assert.Equal(IssueStatus.Detected, Status(blocked));
        Assert.Equal(IssueStatus.Detected, Status(different));
        Assert.Equal(2, controller.BulkUpdateIssues(new BulkIssueRequest { Action = "Dismiss", StaleSeriesId = firstSeries, Ids = [Id(selected), Id(blocked)] }).Value);
        Assert.Equal(IssueStatus.Dismissed, Status(selected));
        Assert.Equal(IssueStatus.Dismissed, Status(blocked));
        Assert.Equal(IssueStatus.Detected, Status(unselected));
    }

    [Fact]
    public void ClearForgetFindingsWithoutIgnoringOrCancellingTheQueue()
    {
        var detected = Seed(IssueType.Quality);
        var queued = Seed(IssueType.AudioLanguage);
        var ignored = Seed(IssueType.Playability);
        _db.Issues.BulkUpdateOpenIssueStatus([queued.Id], IssueStatus.Queued);
        _db.Issues.BulkUpdateOpenIssueStatus([ignored.Id], IssueStatus.Dismissed);
        var request = new BulkIssueRequest { Action = "Clear", Ids = [detected.Id, queued.Id, ignored.Id] };
        Assert.Equal(1, _controller.BulkUpdateIssues(request).Value);
        Assert.Null(_db.Issues.GetIssue(detected.Id));
        Assert.Equal(IssueStatus.Queued, _db.Issues.GetIssue(queued.Id)!.Status);
        Assert.Equal(IssueStatus.Dismissed, _db.Issues.GetIssue(ignored.Id)!.Status);
        Assert.Equal(IssueStatus.Detected, Seed(IssueType.Quality).Status);
    }

    [Theory]
    [InlineData("Scan")]
    [InlineData("Fix")]
    public void ClearCanCancelExplicitQueuedFindingsOnlyWhenIdle(string role)
    {
        var queued = Seed(IssueType.Stale);
        var newlyQueued = Seed(IssueType.Quality);
        var ignored = Seed(IssueType.Playability);
        _db.Issues.BulkUpdateOpenIssueStatus([queued.Id, newlyQueued.Id], IssueStatus.Queued);
        _db.Issues.BulkUpdateOpenIssueStatus([ignored.Id], IssueStatus.Dismissed);
        var request = new BulkIssueRequest { Action = "Clear", Ids = [newlyQueued.Id], QueuedIds = [queued.Id, ignored.Id] };
        var active = Enum.Parse<RunRole>(role);
        Assert.True(_state.TryBegin(active));
        Assert.IsType<ConflictObjectResult>(_controller.BulkUpdateIssues(request).Result);
        Assert.Equal(IssueStatus.Queued, _db.Issues.GetIssue(queued.Id)!.Status);

        var idleController = new MediaDashController(_db, _db.Issues, _db.History, null!, null!, null!, null!, null!,
            [], [], null!, null!, new RunState(), null!, null!, null!);
        Assert.Equal(1, idleController.BulkUpdateIssues(request).Value);
        Assert.Null(_db.Issues.GetIssue(queued.Id));
        Assert.Equal(IssueStatus.Queued, _db.Issues.GetIssue(newlyQueued.Id)!.Status);
        Assert.Equal(IssueStatus.Dismissed, _db.Issues.GetIssue(ignored.Id)!.Status);
    }

    [Fact]
    public void BlockedLegacyTypeApprovalExplainsWhy()
    {
        _config.TranscodeFixMode = FixMode.Off;
        Seed(IssueType.Quality);
        Assert.IsType<ConflictObjectResult>(_controller.ApproveAll(IssueType.Quality).Result);
    }

    [Fact]
    public void IssuesExplainExistingBlockedQueueAndRefreshAfterSettingsChange()
    {
        _config.AudioFixMode = FixMode.Off;
        var issue = Seed(IssueType.AudioLanguage);
        _db.Issues.QueueDetectedIssues(issue.Type);
        IssueDto Listed() => Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<IssueDto>>(Assert.IsType<OkObjectResult>(_controller.GetIssues(openOnly: true).Result).Value));
        Assert.Contains("Off", Listed().FixBlockedReason!);
        _config.AudioFixMode = FixMode.ManualApprove;
        Assert.Null(Listed().FixBlockedReason);
        Assert.Equal(IssueStatus.Queued, _db.Issues.GetIssue(issue.Id)!.Status);
    }

    [Fact]
    public void BlockedApprovalDoesNotPatchMixedLibraryConsent()
    {
        _config.FormatCompatibilityFixMode = FixMode.Off;
        var issue = Seed(IssueType.FormatCompatibility);
        _db.Issues.UpdateDetails(issue.Id, "{\"mixedLibrary\":true}");
        Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(issue.Id));
        Assert.Equal("{\"mixedLibrary\":true}", _db.Issues.GetIssue(issue.Id)!.DetailsJson);
    }

    [Fact]
    public void BulkApprovalPreservesReviewConsentAndDoesNotCountAlreadyQueuedRows()
    {
        _config.AudioFixMode = FixMode.ManualApprove;
        _config.TranscodeFixMode = FixMode.ManualApprove;
        var queued = Seed(IssueType.AudioLanguage);
        var review = Seed(IssueType.Quality);
        _db.Issues.QueueDetectedIssues(queued.Type);
        _db.Issues.UpdateDetails(review.Id, "{\"warnings\":[{\"code\":\"test\",\"message\":\"Review required\",\"blocking\":true}]}");
        Assert.Equal(0, _controller.BulkUpdateIssues(new BulkIssueRequest { Action = "Approve", Ids = [queued.Id, review.Id] }).Value);
        Assert.Equal(IssueStatus.Queued, _db.Issues.GetIssue(queued.Id)!.Status);
        Assert.Equal(IssueStatus.Detected, _db.Issues.GetIssue(review.Id)!.Status);
        Assert.IsType<NoContentResult>(_controller.ApproveIssue(review.Id));
    }

    [Fact]
    public void BlockedBulkApprovalExplainsReasonAndDismissStillWorks()
    {
        _config.TranscodeFixMode = FixMode.Off;
        var issue = Seed(IssueType.Quality);
        var request = new BulkIssueRequest { Action = "Approve", Ids = [issue.Id] };
        Assert.IsType<ConflictObjectResult>(_controller.BulkUpdateIssues(request).Result);
        request.Action = "Dismiss";
        Assert.Equal(1, _controller.BulkUpdateIssues(request).Value);
        Assert.Equal(IssueStatus.Dismissed, _db.Issues.GetIssue(issue.Id)!.Status);
    }

    [Theory]
    [InlineData(false, TaskState.Idle, false, 503)]
    [InlineData(true, TaskState.Running, false, 409)]
    [InlineData(true, TaskState.Cancelling, false, 409)]
    [InlineData(true, TaskState.Idle, true, 503)]
    [InlineData(true, TaskState.Idle, false, 204)]
    public void StartFixReportsDispatchFailureAndDoesNotLeakManualBypass(bool registered, TaskState taskState, bool throws, int status)
    {
        var worker = DispatchProxy.Create<IScheduledTaskWorker, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)worker).Call = (method, _) => method.Name switch
        {
            "get_ScheduledTask" => RuntimeHelpers.GetUninitializedObject(typeof(FixTask)),
            "get_State" => taskState,
            _ => null
        };
        var executed = 0;
        var manager = DispatchProxy.Create<ITaskManager, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)manager).Call = (method, _) =>
        {
            if (method.Name == "get_ScheduledTasks") return registered ? new[] { worker } : Array.Empty<IScheduledTaskWorker>();
            if (method.Name == "Execute")
            {
                executed++;
                if (throws) throw new InvalidOperationException("dispatch failed");
                return Task.CompletedTask;
            }
            return null;
        };
        var result = Controller(manager).StartFix();
        Assert.Equal(status, result is NoContentResult ? 204 : Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal(registered && taskState == TaskState.Idle ? 1 : 0, executed);
        Assert.Equal(status == 204, _state.ConsumeBypassIdleCheck(RunRole.Fix));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AsynchronousDispatchFailuresAreObservedWithoutWaitingForTheRun(bool alreadyFailed)
    {
        var execution = new TaskCompletionSource();
        if (alreadyFailed) execution.SetException(new InvalidOperationException("async dispatch failed"));
        var worker = DispatchProxy.Create<IScheduledTaskWorker, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)worker).Call = (method, _) => method.Name switch
        {
            "get_ScheduledTask" => RuntimeHelpers.GetUninitializedObject(typeof(FixTask)),
            "get_State" => TaskState.Idle,
            _ => null
        };
        var manager = DispatchProxy.Create<ITaskManager, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)manager).Call = (method, _) => method.Name switch
        {
            "get_ScheduledTasks" => new[] { worker },
            "Execute" => execution.Task,
            _ => null
        };
        var result = Controller(manager).StartFix();
        if (alreadyFailed) Assert.Equal(503, Assert.IsType<ObjectResult>(result).StatusCode);
        else
        {
            Assert.IsType<NoContentResult>(result);
            execution.SetException(new InvalidOperationException("async dispatch failed"));
        }
        Assert.False(_state.ConsumeBypassIdleCheck(RunRole.Fix));
        Assert.Contains("Could not start", _state.ReadSnapshot(RunRole.Fix).PauseReason!);
        Assert.Contains(Diagnostics.Recent(), d => d.Source == "FixTask.Start" && d.Message.Contains("async dispatch failed"));
    }

    [Fact]
    public async Task ApprovalRunsThroughPlannerExecutorAndHistoryAfterModeChange()
    {
        _config.DryRun = true;
        _config.PauseDuringPlayback = false;
        _config.AnalyticsEnabled = false;
        _config.AudioFixMode = FixMode.Off;
        var issue = Seed(IssueType.AudioLanguage);
        File.WriteAllText(issue.Path, "owned fixture stays unchanged");
        Assert.IsType<ConflictObjectResult>(_controller.ApproveIssue(issue.Id));
        _config.AudioFixMode = FixMode.ManualApprove;
        Assert.IsType<NoContentResult>(_controller.ApproveIssue(issue.Id));

        var library = DispatchProxy.Create<ILibraryManager, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)library).Call = (method, _) => method.Name == "GetVirtualFolders"
            ? new List<VirtualFolderInfo> { new() { Locations = [_root] } } : null;
        var provider = new PluginConfigurationProvider(() => _config);
        var fixer = new RecordingFixer();
        var executor = new FixExecutor(_db.Issues, [fixer], provider, TimeProvider.System,
            new ProtectionService(_db.Protection, library), NullLogger<FixExecutor>.Instance);
        var task = new FixTask(_db.Issues, null!, null!, null!,
            new AnalyticsReporter(_db.History, _db.Issues, null!, NullLogger<AnalyticsReporter>.Instance),
            new LibraryGuard(library), _state, provider, executor,
            new FixResultRecorder(_db, NullLogger<FixResultRecorder>.Instance), NullLogger<FixTask>.Instance, _db);
        _state.ArmBypassIdleCheck(RunRole.Fix);
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(1, fixer.Calls);
        Assert.Equal(1, Plugin.LastFixRun!.Attempted);
        Assert.Equal(0, Plugin.LastFixRun.Failed);
        Assert.Single(_db.History.GetHistory());
        Assert.Equal(IssueStatus.Queued, _db.Issues.GetIssue(issue.Id)!.Status);
        Assert.Equal("owned fixture stays unchanged", File.ReadAllText(issue.Path));

        _config.AudioFixMode = FixMode.Off;
        _state.ArmBypassIdleCheck(RunRole.Fix);
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(1, fixer.Calls);
        Assert.Contains("set to Off", Plugin.LastFixRun!.NoWorkReason!);
    }

    private sealed class RecordingFixer : IFixer
    {
        public int Calls { get; private set; }
        public bool CanFix(IssueType type) => type == IssueType.AudioLanguage;
        public Task<FixResult> FixAsync(Issue issue, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(FixResult.DryRun("fixture reached fixer", 0));
        }
    }

    public void Dispose()
    {
        typeof(Plugin).GetProperty("Instance")!.SetValue(null, _previous);
        Plugin.AttachedRunState = _previousState;
        Plugin.LastFixRunBacking = _previousSummary;
        Diagnostics.RemoveMatching("FixTask.Start", "Could not start the fix task");
        Diagnostics.RemoveMatching("FixTask.NoRunnable", "No fixes ran");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
