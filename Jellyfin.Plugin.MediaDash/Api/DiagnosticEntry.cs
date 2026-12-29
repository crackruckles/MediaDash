using System;

namespace Jellyfin.Plugin.MediaDash.Api;

/// <summary>One recorded diagnostic event.</summary>
public sealed class DiagnosticEntry
{
    internal const string LibraryDeferredSource = "LibraryScanHold.Deferred";
    internal const string LegacyLibraryHoldSource = "LibraryScanHold";
    internal const string LegacyHoldStartedDuringRun = "A Jellyfin library scan that started during a MediaDash run was paused. It runs when MediaDash finishes.";
    internal const string LegacyHoldRunStarted = "Jellyfin's library scan was paused because a MediaDash run started. It runs when MediaDash finishes.";
    internal const string LegacyHoldRunInProgress = "Jellyfin's library scan was paused because a MediaDash run is in progress. It runs when MediaDash finishes.";
    internal const string PlayabilityUnverifiedSource = "Scanner.Playability.Unverified";

    internal const string ScanPlaybackDeferredSource = "ScanTask.PlaybackDeferred";
    internal const string FixPlaybackDeferredSource = "FixTask.PlaybackDeferred";
    internal const string FixLowImpactHintSource = "FixTask.LowImpactHint";

    /// <summary>Gets the display severity without changing existing persisted diagnostics.</summary>
    public string Severity => Resolved || Source is LibraryDeferredSource or ScanPlaybackDeferredSource or FixPlaybackDeferredSource or FixLowImpactHintSource
        || (Source == LegacyLibraryHoldSource && Message is LegacyHoldStartedDuringRun or LegacyHoldRunStarted or LegacyHoldRunInProgress)
        ? "Information"
        : Source == PlayabilityUnverifiedSource || (Source == "Scanner.Playability"
            && Message.EndsWith("The decode check timed out; the file could not be checked safely.", StringComparison.Ordinal))
            ? "Warning"
            : "Error";

    /// <summary>Gets a value indicating whether a later move and its Jellyfin index were verified.</summary>
    public bool Resolved { get; internal set; }

    /// <summary>Gets or sets when the event was recorded (UTC).</summary>
    public DateTime AtUtc { get; set; }

    /// <summary>Gets or sets a short source label (e.g., "SystemStats.Linux", "PlayabilityScanner").</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the human-readable description of the event.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets how many times this same (source, message) has fired in a row. 1 = single occurrence.</summary>
    public int Count { get; set; } = 1;

    /// <summary>Gets or sets the hash of the pre-truncation message; used to dedup safely when Message itself was truncated.</summary>
    internal int MessageHash { get; set; }

    /// <summary>Gets or sets when the most recent occurrence fired, when this entry represents multiple hits.</summary>
    public DateTime LastAtUtc { get; set; }

    internal DiagnosticEntry AsResolved()
    {
        var result = (DiagnosticEntry)MemberwiseClone();
        result.Resolved = true;
        return result;
    }
}
