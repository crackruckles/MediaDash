using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MediaDash.Api;

/// <summary>
/// Dashboard status payload.
/// </summary>
public sealed class StatusResponse
{
    /// <summary>
    /// Gets or sets a value indicating whether a scan is currently running.
    /// </summary>
    public bool IsScanning { get; set; }

    /// <summary>
    /// Gets or sets the running scan's progress percentage, when scanning.
    /// </summary>
    public double? ScanProgress { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a fix run is currently executing.
    /// </summary>
    public bool IsFixing { get; set; }

    /// <summary>
    /// Gets or sets the running fix run's progress percentage, when fixing.
    /// </summary>
    public double? FixProgress { get; set; }

    /// <summary>
    /// Gets or sets the total number of open issues.
    /// </summary>
    public int OpenIssueTotal { get; set; }

    /// <summary>
    /// Gets or sets the count of failed history rows visible on the History tab (excludes dry-runs
    /// and rows before the Clear-history watermark). Powers the History tab's badge.
    /// </summary>
    public int FailedHistoryTotal { get; set; }

    /// <summary>
    /// Gets or sets the free bytes across the drives that hold the libraries.
    /// </summary>
    public long FreeDiskBytes { get; set; }

    /// <summary>
    /// Gets or sets the total bytes across the drives that hold the libraries.
    /// </summary>
    public long TotalDiskBytes { get; set; }

    /// <summary>
    /// Gets or sets when issues were last detected (UTC). Derived from the newest open-issue
    /// detection timestamp — can be null on a clean library, and lags scan completion when the
    /// scan found no issues or every finding was dismissed.
    /// </summary>
    public DateTime? LastScanUtc { get; set; }

    /// <summary>
    /// Gets or sets when the most recent scan completed successfully (UTC). Persisted at the
    /// tail of ScanTask.ExecuteScanBodyAsync and read via the plugin_state key
    /// "LastScanCompletedUtc". Separate from <see cref="LastScanUtc"/> so a successful scan
    /// against a clean library still reports a recent scan (UI-15).
    /// </summary>
    public DateTime? LastScanCompletedUtc { get; set; }

    /// <summary>
    /// Gets or sets the total bytes reclaimable across all open issues.
    /// </summary>
    public long TotalPotentialSavings { get; set; }

    /// <summary>
    /// Gets or sets the lifetime bytes actually freed by successful non-dry-run fixes since
    /// the plugin was first installed. Feeds the "Reclaimed since install" tile on Overview.
    /// </summary>
    public long LifetimeBytesReclaimed { get; set; }

    /// <summary>
    /// Gets or sets the per-type breakdown of lifetime reclaim (Count = successful fixes,
    /// PotentialSavings reused as "bytes actually freed"). Powers the donut on the right half
    /// of the Overview reclaim card.
    /// </summary>
    public IReadOnlyList<TypeCount> LifetimeCounts { get; set; } = [];

    /// <summary>
    /// Gets or sets the per-type issue counts.
    /// </summary>
    public IReadOnlyList<TypeCount> Counts { get; set; } = [];

    /// <summary>
    /// Gets or sets the number of issues the next fix run would actually touch —
    /// currently-queued items plus detected items whose type is set to Automatic.
    /// Zero means "Run fixes now" would be a no-op.
    /// </summary>
    public int PendingFixCount { get; set; }

    /// <summary>
    /// Gets or sets the number of scanners that have completed in the currently-running scan,
    /// or null when no scan is running. Together with <see cref="ScanScannersTotal"/> drives the
    /// dashboard's "N / M scanners done" caption (same shape as the fix run's items ratio).
    /// </summary>
    public int? ScanScannersDone { get; set; }

    /// <summary>
    /// Gets or sets the total number of scanners that will run in the currently-running scan,
    /// or null when no scan is running. Captured after Off-type filtering, so it reflects what
    /// this specific run will actually do.
    /// </summary>
    public int? ScanScannersTotal { get; set; }

    /// <summary>
    /// Gets or sets per-drive free/total bytes for each drive that hosts a library folder.
    /// </summary>
    public IReadOnlyList<DriveUsage> Drives { get; set; } = [];

    /// <summary>
    /// Gets or sets the file currently being scanned or fixed, or null when idle.
    /// Purely informational (surfaced under the progress bar); the frontend must not treat it as authoritative.
    /// </summary>
    public string? CurrentActivity { get; set; }

    /// <summary>
    /// Gets or sets the display label of the scanner or fixer that owns <see cref="CurrentActivity"/>
    /// (e.g. "DuplicateScanner", "TrackFixer"). Rendered next to the path so users see *what* is running.
    /// </summary>
    public string? CurrentActivityLabel { get; set; }

    /// <summary>
    /// Gets or sets a live resource snapshot for the Jellyfin process (CPU / RAM / GPU).
    /// </summary>
    public SystemStats? System { get; set; }

    /// <summary>Gets or sets the effective recycle bin path (either configured or default).</summary>
    public string? RecycleBinPath { get; set; }

    /// <summary>
    /// Gets or sets the effective plugin data directory (SQLite DB, probe cache, recycle bin root).
    /// Shown on Overview so users can copy the path when troubleshooting DB-init failures on
    /// Docker/rootless setups where the folder ownership is wrong.
    /// </summary>
    public string? DataDirectory { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the recycle bin lives on a different volume than any library folder.
    /// When true the plugin has to copy+delete on recycle instead of rename, needing free space on the bin's volume.
    /// </summary>
    public bool RecycleBinCrossVolume { get; set; }

    /// <summary>Gets or sets the current recycle-bin size in bytes. Shown on Overview so users see that "space trimmed" is not the same as "disk freed" during the retention window.</summary>
    public long RecycleBinBytes { get; set; }

    /// <summary>Gets or sets the current recycle-bin file count. Companion to <see cref="RecycleBinBytes"/>.</summary>
    public int RecycleBinFileCount { get; set; }

    /// <summary>Gets or sets the configured recycle-bin retention window in days, so the Overview can say "auto-purges after N days".</summary>
    public int RecycleBinRetentionDays { get; set; }

    /// <summary>Gets or sets the summary of the most-recently-completed fix run (attempted / succeeded / failed / top reason), or null if no run has ever completed.</summary>
    public FixRunSummary? LastFixRun { get; set; }

    /// <summary>Gets or sets a human-readable reason the current fix run is paused, or null when the run is not paused.</summary>
    public string? FixPauseReason { get; set; }

    /// <summary>Gets or sets <see cref="FixPauseReason"/> as translatable parts, or null.</summary>
    public IReadOnlyList<LocalizedText>? FixPauseText { get; set; }

    /// <summary>Gets or sets the fraction (0..1) of the current file's own work — e.g. 0.45 while ffmpeg is 45% through a transcode. Null when the current fixer doesn't report per-file progress.</summary>
    public double? CurrentOperationProgress { get; set; }

    /// <summary>Gets or sets the current list of detected redownload / restore cases (see <see cref="RedownloadDetector"/>).</summary>
    public IReadOnlyList<RedownloadWarning> RedownloadWarnings { get; set; } = Array.Empty<RedownloadWarning>();

    /// <summary>
    /// Gets or sets open issues that came back at the same path after being fixed, most-fixed
    /// first and capped at <see cref="StatusQueryService.RecurringIssueListCap"/>. Feeds the
    /// Overview "These issues keep coming back" banner.
    /// </summary>
    public IReadOnlyList<RecurringIssue> RecurringIssues { get; set; } = Array.Empty<RecurringIssue>();

    /// <summary>Gets or sets the total number of open issues that came back after a fix (may exceed the listed rows).</summary>
    public int RecurringIssueTotal { get; set; }

    /// <summary>
    /// Gets or sets the Playability repair-ladder tally: 30-day + lifetime counts, saved
    /// bytes, and per-rung breakdown. Feeds the Overview "Broken files repaired" panel.
    /// Always populated; empty fields mean no repairs have succeeded yet.
    /// </summary>
    public RepairSummary Repair { get; set; } = new();

    /// <summary>
    /// Gets or sets whether TVDb can be reached (issue #81). Null when TVDb tracking isn't available.
    /// The Overview shows a banner while <see cref="TvdbStatus.Reachable"/> is false.
    /// </summary>
    public TvdbStatus? Tvdb { get; set; }

    /// <summary>
    /// Gets or sets the startup database check result the user still has to acknowledge, or null when
    /// there is nothing to show. The dashboard shows it in a popup.
    /// </summary>
    public DatabaseHealth? DatabaseHealth { get; set; }
}
