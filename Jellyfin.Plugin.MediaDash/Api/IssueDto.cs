using System;
using System.Collections.Generic;
using System.Text.Json;
using Jellyfin.Plugin.MediaDash.Data;

namespace Jellyfin.Plugin.MediaDash.Api;

/// <summary>
/// An issue as shown in the dashboard.
/// </summary>
public sealed class IssueDto
{
    /// <summary>
    /// Gets or sets the issue id.
    /// </summary>
    public long Id { get; set; }

    /// <summary>
    /// Gets or sets the Jellyfin library item id — used by the UI to link back to the item's detail page.
    /// </summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets Jellyfin's verified series ID for a stale TV episode.</summary>
    public Guid? StaleSeriesId { get; set; }

    /// <summary>Gets or sets the show name for a stale TV episode.</summary>
    public string? StaleSeriesName { get; set; }

    /// <summary>
    /// Gets or sets the issue type name.
    /// </summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the full file path.
    /// </summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the file name without directory.
    /// </summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the plain-language description of the suggested fix.
    /// </summary>
    public string SuggestedFix { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets scanner-specific details as JSON.
    /// </summary>
    public string DetailsJson { get; set; } = "{}";

    /// <summary>
    /// Gets or sets the estimated bytes reclaimed by the fix.
    /// </summary>
    public long SizeSavings { get; set; }

    /// <summary>
    /// Gets or sets the issue status name.
    /// </summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Gets or sets the current setting, library or protection restriction that blocks approval, or null. Execution still rechecks safety.</summary>
    public string? FixBlockedReason { get; set; }

    /// <summary>Gets or sets a value indicating whether the scanner reported this for review only.</summary>
    public bool ReportOnly { get; set; }

    /// <summary>Gets or sets a value indicating whether a fresh scan is required before this finding can be approved.</summary>
    public bool FixRequiresRescan { get; set; }

    /// <summary>Gets or sets a value indicating whether the move is blocked only by an earlier move left needing review, which "Move anyway" resolves.</summary>
    public bool CanMoveAnyway { get; set; }

    /// <summary>Gets or sets a value indicating whether the move waits only on an unknown season, which the user can enter.</summary>
    public bool NeedsSeason { get; set; }

    /// <summary>Gets or sets the single incoming file the admin can explicitly recycle after a move collision.</summary>
    public string? OccupiedRecyclePath { get; set; }

    /// <summary>Gets or sets the preview revision that must still match when the admin confirms.</summary>
    public string? OccupiedRecycleFingerprint { get; set; }

    /// <summary>
    /// Gets or sets when the issue was detected (UTC).
    /// </summary>
    public DateTime DetectedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user previously restored a file at this
    /// (path, type). When true, MediaDash keeps the row Detected instead of auto-queuing it —
    /// the UI renders a "You restored this before" badge so the user understands why the row
    /// isn't scheduled for a fix run and can Approve or Dismiss it manually.
    /// </summary>
    public bool WasPreviouslyRestored { get; set; }

    /// <summary>
    /// Gets or sets how many earlier issues at this same path and type were marked Fixed before
    /// this one was detected. Above zero means the issue came back after a fix: the UI shows a
    /// "came back" badge so the user knows something is recreating it or the fix didn't take.
    /// </summary>
    public int TimesFixedBefore { get; set; }

    /// <summary>Gets or sets when the most recent earlier fix at this path ran, when <see cref="TimesFixedBefore"/> is above zero.</summary>
    public DateTime? LastFixedBeforeAtUtc { get; set; }

    /// <summary>Gets or sets what the most recent earlier fix at this path reported, when <see cref="TimesFixedBefore"/> is above zero.</summary>
    public string? LastFixedBeforeMessage { get; set; }

    /// <summary>
    /// Gets or sets the data-loss / consent warnings the scanner attached to this issue.
    /// Empty when the fix incurs no data loss (the common case). The UI renders each warning
    /// under the row and, for blocking warnings, hoists the "⚠ needs review" chip so the user
    /// knows an Approve click is required before the fix runs. Parsed from
    /// <c>DetailsJson.warnings[]</c> — malformed roots yield an empty list, never throw
    /// (CLAUDE.md safety invariant #6).
    /// </summary>
    public IReadOnlyList<IssueWarning> Warnings { get; set; } = Array.Empty<IssueWarning>();

    /// <summary>Gets or sets the plain-language message from the most recent non-dry-run fix attempt,
    /// or null when this issue has never been attempted. Present so the Issues tab can explain a
    /// Queued row that keeps failing silently ("last attempt: eng: no matches from any provider").</summary>
    public string? LastAttemptMessage { get; set; }

    /// <summary>Gets or sets the UTC time of the most recent non-dry-run fix attempt, or null.</summary>
    public DateTime? LastAttemptAtUtc { get; set; }

    /// <summary>Gets or sets whether the most recent attempt succeeded. Null when never attempted.
    /// A row that's still Queued but has <c>LastAttemptSuccess == false</c> is a "failed and will
    /// retry" case; UI treats it distinctly from a never-run Queued item.</summary>
    public bool? LastAttemptSuccess { get; set; }

    /// <summary>Gets or sets a value indicating whether repair failed for this unchanged file and Delete needs approval.</summary>
    public bool RepairFailed { get; set; }

    /// <summary>
    /// Maps a database issue to the DTO.
    /// </summary>
    /// <param name="issue">The issue.</param>
    /// <returns>The DTO.</returns>
    public static IssueDto FromIssue(Issue issue)
    {
        return new IssueDto
        {
            Id = issue.Id,
            ItemId = issue.ItemId,
            Type = issue.Type.ToString(),
            Path = issue.Path,
            FileName = System.IO.Path.GetFileName(issue.Path),
            SuggestedFix = issue.Type == IssueType.MalwareRisk
                ? Scanners.SuspiciousFileScanner.DescribeFinding(issue.Path, issue.DetailsJson)
                : issue.SuggestedFix,
            DetailsJson = issue.DetailsJson,
            ReportOnly = issue.IsReportOnly,
            SizeSavings = issue.SizeSavings,
            Status = issue.Status.ToString(),
            DetectedAtUtc = issue.DetectedAtUtc,
            Warnings = ParseWarnings(issue.DetailsJson),
            RepairFailed = PlayabilityRepairState.IsCurrent(issue)
        };
    }

    /// <summary>
    /// Parses the <c>warnings[]</c> array out of a raw DetailsJson blob. Never throws:
    /// malformed roots, missing keys, wrong types, and non-object entries all yield an empty
    /// list. Kept internal and static so unit tests can pin the guardrail directly.
    /// </summary>
    /// <param name="detailsJson">The raw DetailsJson from the DB.</param>
    /// <returns>The list of warnings; empty when none apply.</returns>
    internal static IReadOnlyList<IssueWarning> ParseWarnings(string detailsJson)
    {
        if (string.IsNullOrWhiteSpace(detailsJson))
        {
            return Array.Empty<IssueWarning>();
        }

        try
        {
            using var doc = JsonDocument.Parse(detailsJson);
            // F-016 pattern: TryGetProperty on non-object throws IOE, not JsonException.
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("warnings", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<IssueWarning>();
            }

            var list = new List<IssueWarning>();
            foreach (var w in arr.EnumerateArray())
            {
                if (w.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                list.Add(new IssueWarning
                {
                    Code = ReadString(w, "code") ?? string.Empty,
                    Message = ReadString(w, "message") ?? string.Empty,
                    Blocking = w.TryGetProperty("blocking", out var b) && b.ValueKind == JsonValueKind.True
                });
            }

            return list;
        }
        catch (JsonException)
        {
            return Array.Empty<IssueWarning>();
        }
    }

    private static string? ReadString(JsonElement obj, string key)
    {
        return obj.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }
}
