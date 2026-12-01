using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Fixers;
using Jellyfin.Plugin.MediaDash.Scanners;
using Jellyfin.Plugin.MediaDash.ScheduledTasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

// Issue #81: a scanner whose network call times out (HttpClient reports that as a
// TaskCanceledException) must count as that scanner failing. It used to be rethrown, so Jellyfin
// showed the whole scan as cancelled and every later scanner was skipped.
[Collection("MediaDashDb")]
public sealed class ScanTaskInternalTimeoutTests
{
    [Fact]
    public async Task ScannerTimeoutFailsThatScannerAndTheScanCarriesOn()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mediadash-scan-timeout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var previousState = Plugin.AttachedRunState;
        try
        {
            var db = new MediaDashDb(Path.Combine(directory, "scan.db"));
            db.SetState("ContentAwareDefaultsChecked", "true");
            var library = DispatchProxy.Create<ILibraryManager, IdleCheckTests.ProxyHandler>();
            ((IdleCheckTests.ProxyHandler)(object)library).Handler = method => method.Name switch
            {
                "GetItemList" => new List<BaseItem>(),
                "GetVirtualFolders" => new List<VirtualFolderInfo>(),
                _ => null
            };
            var manager = DispatchProxy.Create<ITaskManager, LibraryScanCancellationTests.ManagerProxy>();
            var later = Path.Combine(directory, "later.mkv");
            var scanners = new IScanner[]
            {
                new TimingOutScanner(),
                new FixedScanner(new Issue { Type = IssueType.AudioLanguage, Path = later, DetailsJson = "{}", DetectedAtUtc = DateTime.UtcNow })
            };
            var config = new PluginConfigurationProvider(() => new PluginConfiguration { PauseDuringPlayback = false });
            var logger = new WarningLogger();
            var task = new ScanTask(library, scanners, db, null!, manager, new RunState(), config, new ProtectionService(db.Protection, library), logger);

            // Must not throw (a throw is what Jellyfin shows as "Cancelled").
            await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

            Assert.Equal(later, Assert.Single(db.Issues.GetIssues(IssueType.AudioLanguage)).Path);
            Assert.NotNull(db.GetState("LastScanCompletedUtc"));
            // The timeout is reported as its own warning (and Errors-tab entry ScanTask.Timeout.<Scanner>).
            Assert.Contains(logger.Warnings, w => w.Contains("timed out", StringComparison.Ordinal) && w.Contains("Duplicate", StringComparison.Ordinal));
        }
        finally
        {
            Plugin.AttachedRunState = previousState;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RealCancellationStillStopsTheScan()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mediadash-scan-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var previousState = Plugin.AttachedRunState;
        try
        {
            var db = new MediaDashDb(Path.Combine(directory, "scan.db"));
            db.SetState("ContentAwareDefaultsChecked", "true");
            var library = DispatchProxy.Create<ILibraryManager, IdleCheckTests.ProxyHandler>();
            ((IdleCheckTests.ProxyHandler)(object)library).Handler = method => method.Name switch
            {
                "GetItemList" => new List<BaseItem>(),
                "GetVirtualFolders" => new List<VirtualFolderInfo>(),
                _ => null
            };
            var manager = DispatchProxy.Create<ITaskManager, LibraryScanCancellationTests.ManagerProxy>();
            using var cts = new CancellationTokenSource();
            var config = new PluginConfigurationProvider(() => new PluginConfiguration { PauseDuringPlayback = false });
            var task = new ScanTask(library, new IScanner[] { new CancellingScanner(cts) }, db, null!, manager, new RunState(), config, new ProtectionService(db.Protection, library), NullLogger<ScanTask>.Instance);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.ExecuteAsync(new Progress<double>(), cts.Token));
        }
        finally
        {
            Plugin.AttachedRunState = previousState;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class WarningLogger : Microsoft.Extensions.Logging.ILogger<ScanTask>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                lock (Warnings)
                {
                    Warnings.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed class TimingOutScanner : IScanner
    {
        public IssueType Type => IssueType.Duplicate;

        public Task<IReadOnlyList<Issue>> ScanAsync(IReadOnlyList<BaseItem> items, IProgress<double> progress, CancellationToken cancellationToken)
            => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.");
    }

    private sealed class CancellingScanner(CancellationTokenSource cts) : IScanner
    {
        public IssueType Type => IssueType.Duplicate;

        public Task<IReadOnlyList<Issue>> ScanAsync(IReadOnlyList<BaseItem> items, IProgress<double> progress, CancellationToken cancellationToken)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<Issue>>([]);
        }
    }

    private sealed class FixedScanner(Issue issue) : IScanner
    {
        public IssueType Type => IssueType.AudioLanguage;

        public Task<IReadOnlyList<Issue>> ScanAsync(IReadOnlyList<BaseItem> items, IProgress<double> progress, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Issue>>(new[] { issue });
    }
}
