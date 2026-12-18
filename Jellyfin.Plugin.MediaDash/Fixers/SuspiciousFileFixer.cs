using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Scanners;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.Fixers;

/// <summary>
/// Removes files flagged by <see cref="SuspiciousFileScanner"/>. Re-checks the extension at fix
/// time so a file that somehow got renamed between scan and fix isn't deleted.
/// </summary>
public sealed class SuspiciousFileFixer : IFixer
{
    private readonly LibraryGuard _guard;
    private readonly RecycleBin _recycleBin;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly ILogger<SuspiciousFileFixer> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SuspiciousFileFixer"/> class.
    /// </summary>
    /// <param name="guard">The library path guard.</param>
    /// <param name="recycleBin">The recycle bin.</param>
    /// <param name="libraryMonitor">Instance of the <see cref="ILibraryMonitor"/> interface.</param>
    /// <param name="logger">The logger.</param>
    public SuspiciousFileFixer(
        LibraryGuard guard,
        RecycleBin recycleBin,
        ILibraryMonitor libraryMonitor,
        ILogger<SuspiciousFileFixer> logger)
    {
        _guard = guard;
        _recycleBin = recycleBin;
        _libraryMonitor = libraryMonitor;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool CanFix(IssueType type) => type == IssueType.MalwareRisk;

    /// <inheritdoc />
    public Task<FixResult> FixAsync(Issue issue, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        if (!File.Exists(issue.Path))
        {
            return Task.FromResult(FixResult.Fail(FixReason.SourceMissing, "The file no longer exists; re-scan to refresh the list."));
        }

        if (!_guard.IsInsideLibrary(issue.Path))
        {
            return Task.FromResult(FixResult.Refused(FixReason.OutsideLibrary, "The file is outside your library folders; MediaDash will not touch it."));
        }

        // A disc image is only removed while it still holds programs or no video (checked again now,
        // in case the file was replaced with a real disc since the scan).
        var finding = SuspiciousFileScanner.InspectFile(issue.Path);
        if (finding is null)
        {
            return Task.FromResult(FixResult.RefreshedFinding(null));
        }

        var expected = SuspiciousFileScanner.ReadScanIdentity(issue.DetailsJson);
        var observed = SuspiciousFileScanner.ReadScanIdentity(finding.DetailsJson);
        if (observed is null || !string.Equals(observed, SuspiciousFileScanner.ReadIdentity(issue.Path), StringComparison.Ordinal))
        {
            return Task.FromResult(FixResult.Fail(FixReason.SourceChanged, "MediaDash could not verify the current file. Nothing was removed. Check the file and scan again."));
        }

        if (!string.Equals(expected, observed, StringComparison.Ordinal))
        {
            return Task.FromResult(FixResult.RefreshedFinding(finding));
        }

        var size = finding.SizeSavings;

        cancellationToken.ThrowIfCancellationRequested();
        var disposal = config.GetDisposal(IssueType.MalwareRisk);
        var actionText = string.Format(
            CultureInfo.InvariantCulture,
            "removed suspicious file {0} ({1})",
            Path.GetFileName(issue.Path),
            disposal == DisposalMethod.RecycleBin ? "kept in recycle bin" : "permanently deleted");

        if (config.DryRun)
        {
            return Task.FromResult(FixResult.DryRun(actionText, size));
        }

        string? recyclePath = null;
        if (disposal == DisposalMethod.RecycleBin)
        {
            recyclePath = _recycleBin.MoveToBin(issue.Path);
        }
        else
        {
            File.Delete(issue.Path);
        }

        _libraryMonitor.ReportFileSystemChanged(issue.Path);
        _logger.LogInformation("Suspicious file fix: {Action}", actionText);
        return Task.FromResult(new FixResult
        {
            Success = true,
            Outcome = FixOutcome.Applied,
            Message = actionText,
            BytesFreed = size,
            RecyclePath = recyclePath
        });
    }
}
