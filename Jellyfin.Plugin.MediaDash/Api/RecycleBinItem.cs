using System;

namespace Jellyfin.Plugin.MediaDash.Api;

// RecycleProvenance moved to RecycleProvenance.cs (00-D file-layout move).

/// <summary>
/// One file held in the recycle bin, with everything the UI needs to explain what it is, why it's
/// there, and how the user can recover it. Fields are pre-computed server-side so the UI is a
/// pure renderer.
/// </summary>
public sealed class RecycleBinItem
{
    /// <summary>Gets or sets the recycled file's name (no path).</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>Gets or sets the file size in bytes.</summary>
    public long SizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the recorded library size reduction, not disk space reclaimed while the
    /// original is still in the bin. Negative means the fix grew the library file; null means unknown.
    /// </summary>
    public long? LibraryBytesSaved { get; set; }

    /// <summary>Gets or sets when the file was recycled (UTC).</summary>
    public DateTime RecycledAtUtc { get; set; }

    /// <summary>
    /// Gets or sets when this file will be permanently deleted by the retention purge (UTC). Null
    /// when retention days is 0 (bin never auto-purges) or when the recycle timestamp couldn't be
    /// parsed. The UI renders "auto-deletes on YYYY-MM-DD" from this so users know their deadline.
    /// </summary>
    public DateTime? AutoPurgesAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the id of the history entry that recycled this file. Null when the bin file has no
    /// matching history row - either it was recycled by a pre-history build, or the row was purged.
    /// The UI uses this to decide whether the per-item Restore button routes through History/{id}/Restore.
    /// </summary>
    public long? HistoryId { get; set; }

    /// <summary>
    /// Gets or sets the original path this file would be restored to. Populated either from a
    /// matching HistoryEntry or from the bin batch's origin manifest sidecar.
    /// </summary>
    public string? OriginalPath { get; set; }

    /// <summary>
    /// Gets or sets the bin path — populated for every row so callers can always POST
    /// RecycleBin/Items/Restore with this value. Frontends that want a one-click restore for
    /// items that also have a HistoryId should still prefer History/{id}/Restore, which carries
    /// richer state for the restored HistoryEntry. Populating BinPath unconditionally closes
    /// F-207 / issue #26: clients previously had no way to obtain the BinPath for History rows.
    /// </summary>
    public string? BinPath { get; set; }

    /// <summary>
    /// Gets or sets where the file's metadata came from — drives whether the UI can promise a
    /// one-click restore, a manifest-fallback restore, or a manual move.
    /// </summary>
    public RecycleProvenance Provenance { get; set; }

    /// <summary>
    /// Gets or sets a short human-readable reason the file was recycled — derived from the
    /// underlying IssueType when a HistoryEntry is present, or "Manual delete via Files tab" for
    /// user-initiated deletes. Used as a badge on each row.
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the raw IssueType name (e.g. "Duplicate", "SubtitleLanguage") for rows that
    /// have a HistoryEntry. Empty for manifest-only / orphan rows. The UI uses this to pick a
    /// colour + icon consistent with the Issues tab.
    /// </summary>
    public string IssueType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the verbatim Action string from the HistoryEntry — the exact human description
    /// the fixer emitted (e.g. "Removed 2 unwanted audio tracks."). Rendered under the reason so
    /// the user sees precisely what MediaDash did before they decide to restore.
    /// </summary>
    public string ActionText { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the raw technical text that backed the fix (ffmpeg stderr, exception
    /// message). Null when the fix had no technical backing (most success rows and manual
    /// deletes). Rendered by the UI behind a "Technical detail" disclosure below ActionText.
    /// </summary>
    public string? TechnicalDetail { get; set; }

    /// <summary>
    /// Gets or sets plain-language recovery guidance for this specific row. Non-empty for every
    /// row so the UI can render it verbatim in a tooltip / expand-out panel next to the Restore
    /// button. Examples: "Click Restore to put the file back at &lt;original path&gt;.",
    /// "This file was recycled by an older MediaDash build; use the Files tab to move it back.".
    /// </summary>
    public string RestoreHint { get; set; } = string.Empty;
}
