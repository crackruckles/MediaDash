using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Scanners;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.ScheduledTasks;

/// <summary>
/// Issue #102: removes open findings that earlier builds reported inside NAS or operating-system
/// housekeeping (Synology <c>@eaDir</c> and the like), so the Issues tab clears after the upgrade
/// without waiting for a full rescan. Runs shortly after Jellyfin starts. Never blocks startup and
/// never throws. Dismissed and fixed rows are left alone.
/// </summary>
internal sealed class SystemFolderFindingsCleanup : IHostedService, IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);

    private readonly IssueStore _issues;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<SystemFolderFindingsCleanup> _logger;
    private CancellationTokenSource? _cts;

    public SystemFolderFindingsCleanup(IssueStore issues, ILibraryManager libraryManager, ILogger<SystemFolderFindingsCleanup> logger)
    {
        _issues = issues;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = RunAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
    }

    public void Dispose() => _cts?.Dispose();

    /// <summary>Removes open findings inside system entries below the given library roots.</summary>
    /// <param name="issues">Issue store.</param>
    /// <param name="libraryRoots">Library root folders.</param>
    /// <returns>Number of findings removed.</returns>
    internal static int Purge(IssueStore issues, IReadOnlyList<string> libraryRoots)
    {
        if (libraryRoots.Count == 0)
        {
            return 0;
        }

        var removed = 0;
        var open = issues.GetIssues(status: IssueStatus.Detected).Concat(issues.GetIssues(status: IssueStatus.Queued))
            .Where(issue => !string.IsNullOrEmpty(issue.Path) && IsInLibrary(issue.Path, libraryRoots)
                && SystemFolderFilter.IsInsideKnownSystemEntry(issue.Path, libraryRoots))
            .ToList();
        foreach (var group in open.GroupBy(issue => issue.Type))
        {
            // Back to Detected through the guarded helper, then drop exactly those paths the same
            // way a scan does when it no longer finds them.
            var queued = group.Where(issue => issue.Status == IssueStatus.Queued).Select(issue => issue.Id).ToList();
            issues.BulkUpdateOpenIssueStatus(queued, IssueStatus.Detected);
            var paths = group.Select(issue => issue.Path).Distinct(StringComparer.Ordinal).ToList();
            issues.ReplaceDetectedIssues(group.Key, Array.Empty<Issue>(), paths);
            removed += group.Count();
        }

        return removed;
    }

    private static bool IsInLibrary(string path, IReadOnlyList<string> roots)
        => roots.Any(root => Fixers.LibraryGuard.IsUnder(path, root));

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(StartupDelay, cancellationToken).ConfigureAwait(false);
            var roots = Fixers.LibraryLocations.Folders(_libraryManager).SelectMany(folder => folder.Locations ?? Array.Empty<string>())
                .Where(location => !string.IsNullOrWhiteSpace(location)).ToList();
            var removed = Purge(_issues, roots);
            if (removed > 0)
            {
                _logger.LogInformation("Removed {Count} finding(s) inside NAS or system folders such as @eaDir; these folders are not part of the library.", removed);
                Api.Diagnostics.Record("SystemFolderFindingsCleanup", $"Cleared {removed} stale finding(s), including any queued actions inside known NAS or system folders. No media files were changed.");
            }
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "System-folder findings cleanup could not run.");
        }
    }
}
