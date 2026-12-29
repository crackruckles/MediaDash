using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Probing;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.Scanners;

/// <summary>
/// Base for scanners that evaluate each library file individually from its ffprobe data.
/// </summary>
public abstract class ProbingScannerBase : IScanner
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ProbingScannerBase"/> class.
    /// </summary>
    /// <param name="ffprobe">The probe service.</param>
    /// <param name="logger">The logger.</param>
    protected ProbingScannerBase(FfprobeService ffprobe, ILogger logger)
    {
        Ffprobe = ffprobe;
        Logger = logger;
    }

    /// <inheritdoc />
    public abstract IssueType Type { get; }

    /// <summary>
    /// Gets the probe service.
    /// </summary>
    protected FfprobeService Ffprobe { get; }

    /// <summary>
    /// Gets the logger.
    /// </summary>
    protected ILogger Logger { get; }

    /// <summary>
    /// Gets the current plugin configuration.
    /// </summary>
    protected static PluginConfiguration Config => Plugin.Instance!.Configuration;

    /// <summary>
    /// Gets a value indicating whether this scanner's per-file evaluation is safe to run on
    /// several files at once. When true and Low system impact mode is off, files are evaluated
    /// two at a time.
    /// </summary>
    protected virtual bool SupportsParallelFiles => false;

    /// <inheritdoc />
    public async Task<IReadOnlyList<Issue>> ScanAsync(IReadOnlyList<BaseItem> items, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var issues = new List<Issue>();
        if (!IsConfigured())
        {
            Logger.LogInformation("Scanner {Type} skipped: not configured yet", Type);
            return issues;
        }

        // Uses the concrete scanner's type name (DuplicateScanner, PlayabilityScanner, …) so the
        // Overview activity line shows *what* is running, not just a file path.
        var label = GetType().Name;
        if (SupportsParallelFiles && MediaProcess.AllowsConcurrency && Environment.ProcessorCount >= 4)
        {
            try
            {
                return await ScanFilesInParallelAsync(items, label, progress, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Plugin.CurrentActivity = null;
                Plugin.CurrentActivityLabel = null;
            }
        }

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = items[i];
                foreach (var path in MediaFileHelper.GetFilePaths(item))
                {
                    // Skip files an earlier scanner in this run already flagged for deletion
                    // (Duplicate losers, MalwareRisk executables, orphaned debris). No point spending
                    // ffprobe + thorough-decode time on a file the fix queue is about to delete.
                    if (Plugin.IsDoomed(path))
                    {
                        continue;
                    }

                    // Disc images (.iso/.img/.nrg), Jellyfin stub files (.strm/.disc), DVD descriptors
                    // (.ifo), split-archive markers (.001) and ambiguous raw payloads (.bin) can't be
                    // opened as ordinary streams by ffmpeg — Jellyfin plays them via specialised
                    // demuxers or companion paths. Probing them directly produces a diagnostic on
                    // every scan and never yields an issue, so silently skip.
                    if (MediaFormats.NonProbable.Contains(System.IO.Path.GetExtension(path)))
                    {
                        continue;
                    }

                    if (await EvaluateFileAsync(item, path, label, cancellationToken).ConfigureAwait(false) is { } issue)
                    {
                        issues.Add(issue);
                    }
                }

                progress.Report((i + 1) * 100.0 / items.Count);
            }
        }
        finally
        {
            Plugin.CurrentActivity = null;
            Plugin.CurrentActivityLabel = null;
        }

        return issues;
    }

    // Same per-file work as the sequential loop, two files at a time. Results keep item order;
    // progress counts the leading run of finished items so it only moves forward.
    private async Task<IReadOnlyList<Issue>> ScanFilesInParallelAsync(IReadOnlyList<BaseItem> items, string label, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var work = new List<(int Item, string Path)>();
        var remaining = new int[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            foreach (var path in MediaFileHelper.GetFilePaths(items[i]))
            {
                if (!Plugin.IsDoomed(path) && !MediaFormats.NonProbable.Contains(System.IO.Path.GetExtension(path)))
                {
                    work.Add((i, path));
                    remaining[i]++;
                }
            }
        }

        var results = new Issue?[work.Count];
        var progressLock = new object();
        var nextItem = 0;
        void ReportFinishedPrefix()
        {
            while (nextItem < items.Count && remaining[nextItem] == 0)
            {
                nextItem++;
            }

            progress.Report(nextItem * 100.0 / Math.Max(1, items.Count));
        }

        lock (progressLock)
        {
            ReportFinishedPrefix();
        }

        await Parallel.ForEachAsync(
            Enumerable.Range(0, work.Count),
            new ParallelOptions { MaxDegreeOfParallelism = MediaProcess.MaxConcurrent, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                var (itemIndex, path) = work[index];
                if (!Plugin.IsDoomed(path))
                {
                    results[index] = await EvaluateFileAsync(items[itemIndex], path, label, token).ConfigureAwait(false);
                }

                lock (progressLock)
                {
                    remaining[itemIndex]--;
                    ReportFinishedPrefix();
                }
            }).ConfigureAwait(false);

        progress.Report(100);
        return results.Where(issue => issue is not null).Select(issue => issue!).ToList();
    }

    private async Task<Issue?> EvaluateFileAsync(BaseItem item, string path, string label, CancellationToken cancellationToken)
    {
        Plugin.CurrentActivityLabel = label;
        Plugin.CurrentActivity = path;
        try
        {
            using var operation = ScheduledTasks.RunDiagnostics.Track("probe and evaluate media", examinesFile: true);
            var probe = NeedsMediaProbe(item, path) ? await Ffprobe.ProbeAsync(path, cancellationToken).ConfigureAwait(false) : null;
            var issue = await EvaluateAsync(item, path, probe, cancellationToken).ConfigureAwait(false);
            if (issue is not null)
            {
                issue.Type = Type;
                issue.ItemId = item.Id;
                issue.Path = path;
                issue.Status = IssueStatus.Detected;
                issue.DetectedAtUtc = DateTime.UtcNow;
            }

            return issue;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TimeoutException ex) when (Type == IssueType.Playability)
        {
            Logger.LogWarning(ex, "Playability check timed out on {Path}; file not verified", path);
            Api.Diagnostics.Record(
                Api.DiagnosticEntry.PlayabilityUnverifiedSource,
                "MediaDash reached the time limit before it could verify playback for '" + path
                + "'. This does not mean the file is damaged. It was left unchanged, and the scan continued. The next Playability scan can try again.");
            return null;
        }
        catch (Exception ex)
        {
            // Never let a single bad file abort the whole scan. Surface to the Errors tab so
            // the admin can act, and move on to the next file.
            Logger.LogWarning(ex, "Scanner {Type} failed on {Path}; skipping", Type, path);
            Api.Diagnostics.Record("Scanner." + Type, "The " + Type + " check could not examine '" + path + "', so that file was skipped; the rest of the scan continued. It will be tried again on the next scan. Details: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Checks whether the scanner has the configuration it needs to run at all.
    /// </summary>
    /// <returns>True when the scanner should run.</returns>
    protected virtual bool IsConfigured() => true;

    /// <summary>Whether this file needs ffprobe rather than a dedicated image/document validator.</summary>
    /// <param name="item">Library item.</param>
    /// <param name="path">File path.</param>
    /// <returns>True for ordinary audio/video probing.</returns>
    protected virtual bool NeedsMediaProbe(BaseItem item, string path) => true;

    /// <summary>
    /// Evaluates a single file. Return null when the file is fine.
    /// </summary>
    /// <param name="item">The library item the file belongs to.</param>
    /// <param name="path">The file path being evaluated.</param>
    /// <param name="probe">The ffprobe result; null when the file is missing or ffprobe could not run.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>An issue with the scanner-specific fields set, or null.</returns>
    protected abstract Task<Issue?> EvaluateAsync(BaseItem item, string path, FfprobeData? probe, CancellationToken cancellationToken);
}
