using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Probing;
using Jellyfin.Plugin.MediaDash.Scanners;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.Fixers;

/// <summary>
/// Removes the four kinds of orphaned debris the <see cref="OrphanCleanupScanner"/> flags. Re-verifies
/// at fix time — a subtitle whose companion video reappeared between scan and fix is refused rather
/// than deleted, so a live re-import doesn't get its sidecars pulled out from under it.
/// </summary>
public sealed class OrphanCleanupFixer : IFixer
{
    private readonly LibraryGuard _libraryGuard;
    private readonly RecycleBin _recycleBin;
    private readonly ILogger<OrphanCleanupFixer> _logger;
    private readonly ProtectionService? _protection;

    /// <summary>Initializes a new instance of the <see cref="OrphanCleanupFixer"/> class.</summary>
    /// <param name="libraryGuard">Confirms library-side deletions stay inside a configured library root.</param>
    /// <param name="recycleBin">Destination when the user's disposal setting is RecycleBin.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="protection">Protection rules for whole-directory cleanup.</param>
    public OrphanCleanupFixer(
        LibraryGuard libraryGuard,
        RecycleBin recycleBin,
        ILogger<OrphanCleanupFixer> logger,
        ProtectionService? protection = null)
    {
        _libraryGuard = libraryGuard;
        _recycleBin = recycleBin;
        _logger = logger;
        _protection = protection;
    }

    /// <inheritdoc />
    public bool CanFix(IssueType type) => type == IssueType.OrphanedDebris;

    /// <inheritdoc />
    public Task<FixResult> FixAsync(Issue issue, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_libraryGuard.IsMoveReserved(issue.Path, issue.ItemId))
        {
            return Task.FromResult(FixResult.Refused(FixReason.MoveNeedsReview, "This path belongs to an unfinished move. Review that move before cleaning up its files."));
        }

        if (issue.IsReportOnly)
        {
            return Task.FromResult(FixResult.NoChange(FixReason.NothingToRemove, OrphanCleanupScanner.GroupedLeftoverReviewMessage));
        }

        var kind = ReadKind(issue.DetailsJson);
        if (kind is null)
        {
            return Task.FromResult(FixResult.Refused(FixReason.SourceChanged, "Refused: issue is missing its orphan kind tag — cannot pick a delete strategy."));
        }

        // Issue #102: findings detected before NAS / OS housekeeping was filtered (Synology @eaDir and
        // the like) must never run. Jellyfin's own metadata folders are judged by their own rules below.
        if (kind != OrphanCleanupScanner.KindOrphanMetadata && _libraryGuard.IsInsideSystemEntry(issue.Path))
        {
            return Task.FromResult(FixResult.NoChange(FixReason.NothingToRemove, "This is NAS or operating-system housekeeping (for example Synology's @eaDir), not part of your library. MediaDash leaves it alone."));
        }

        // Per-kind safety gates + live re-verification. Any failure returns FixResult.Fail rather
        // than proceeding — stale detections must not cause deletions.
        switch (kind)
        {
            case OrphanCleanupScanner.KindEmptyFolder:
                return Task.FromResult(RemoveEmptyFolder(issue, cancellationToken));
            case OrphanCleanupScanner.KindOrphanSubtitle:
                return Task.FromResult(RemoveOrphanSubtitle(issue, cancellationToken));
            case OrphanCleanupScanner.KindOrphanTrickplay:
                return Task.FromResult(RemoveOrphanTrickplay(issue, cancellationToken));
            case OrphanCleanupScanner.KindOrphanMetadata:
                return Task.FromResult(RemoveOrphanMetadata(issue, cancellationToken));
            case OrphanCleanupScanner.KindGroupedLeftover:
                return Task.FromResult(RemoveGroupedLeftover(issue, cancellationToken));
            default:
                return Task.FromResult(FixResult.Refused(FixReason.UnsupportedFormat, "Refused: unknown orphan kind \"" + kind + "\"."));
        }
    }

    // Set by the scanner for folders in a Movies or Shows library; re-verified with the same rule.
    internal static bool ReadVideoLibrary(string detailsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(detailsJson) ? "{}" : detailsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("videoLibrary", out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string? ReadKind(string detailsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(detailsJson);
            // Phase 1: guard root + property shape (F-015/F-016 pattern).
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!doc.RootElement.TryGetProperty("kind", out var el) || el.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return el.GetString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private FixResult RemoveEmptyFolder(Issue issue, CancellationToken cancellationToken)
    {
        if (!_libraryGuard.IsInsideLibrary(issue.Path))
        {
            return FixResult.Refused(FixReason.OutsideLibrary, "Refused: folder is not inside a configured library — " + issue.Path);
        }

        if (!Directory.Exists(issue.Path))
        {
            return FixResult.Fail(FixReason.SourceMissing, "The folder no longer exists: " + issue.Path);
        }

        if (OrphanCleanupScanner.IsCompanionFolder(issue.Path) || OrphanCleanupScanner.SubtreeHasMediaOrCompanions(issue.Path, ReadVideoLibrary(issue.DetailsJson)))
        {
            return FixResult.NoChange(FixReason.NothingToRemove, "The folder could not be confirmed free of media, companion files, or protected system entries. It was left in place.");
        }

        return DisposeOfPath(issue, isDirectory: true, verb: "empty folder", cancellationToken: cancellationToken);
    }

    private FixResult RemoveGroupedLeftover(Issue issue, CancellationToken cancellationToken)
    {
        if (!_libraryGuard.IsInsideLibrary(issue.Path))
        {
            return FixResult.Refused(FixReason.OutsideLibrary, "Refused: folder is not inside a configured library — " + issue.Path);
        }

        if (!Directory.Exists(issue.Path))
        {
            return FixResult.Fail(FixReason.SourceMissing, "The folder no longer exists: " + issue.Path);
        }

        string? master = null;
        var untracked = false;
        int? tvdbId = null;
        try
        {
            using var doc = JsonDocument.Parse(issue.DetailsJson);
            if (doc.RootElement.TryGetProperty("master", out var value) && value.ValueKind == JsonValueKind.String)
            {
                master = value.GetString();
            }

            untracked = doc.RootElement.TryGetProperty("untracked", out var inferred) && inferred.ValueKind == JsonValueKind.True;
            if (doc.RootElement.TryGetProperty("tvdbId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var parsedId))
            {
                tvdbId = parsedId;
            }
        }
        catch (JsonException)
        {
        }

        if (string.IsNullOrWhiteSpace(master) || !Directory.Exists(master) || !_libraryGuard.IsInsideLibrary(master))
        {
            return FixResult.Refused(FixReason.SourceChanged, "Refused: the series' master folder is missing, so this folder may still be the only copy. Scan again.");
        }

        if (OrphanCleanupScanner.HasPlayableMedia(issue.Path))
        {
            return FixResult.NoChange(FixReason.NothingToRemove, "The folder holds media again. It was left in place.");
        }

        if (untracked && Metadata.MediaIdentityService.ReadSeriesNfoTvdbId(issue.Path) is int currentId && currentId != tvdbId)
        {
            return FixResult.Refused(FixReason.SourceChanged, "The folder's series identity changed after detection. Scan again; the folder was left in place.");
        }

        if (untracked && !OrphanCleanupScanner.HasOnlySeriesMetadata(issue.Path, master, cancellationToken))
        {
            return FixResult.NoChange(FixReason.NothingToRemove, "This folder contains files other than recognised series or episode artwork and NFO metadata. Review them in Files; the folder was left in place.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return DisposeOfPath(issue, isDirectory: true, verb: "leftover folder", recycleOnly: untracked, cancellationToken: cancellationToken);
    }

    private FixResult RemoveOrphanSubtitle(Issue issue, CancellationToken cancellationToken)
    {
        if (!_libraryGuard.IsInsideLibrary(issue.Path))
        {
            return FixResult.Refused(FixReason.OutsideLibrary, "Refused: subtitle is not inside a configured library — " + issue.Path);
        }

        if (!File.Exists(issue.Path))
        {
            return FixResult.Fail(FixReason.SourceMissing, "The subtitle no longer exists: " + issue.Path);
        }

        if (OrphanCleanupScanner.HasCompanionVideo(issue.Path))
        {
            return FixResult.RefreshedFinding(null);
        }

        return DisposeOfPath(issue, isDirectory: false, verb: "orphan subtitle", cancellationToken: cancellationToken);
    }

    private FixResult RemoveOrphanTrickplay(Issue issue, CancellationToken cancellationToken)
    {
        if (!_libraryGuard.IsInsideLibrary(issue.Path))
        {
            return FixResult.Refused(FixReason.OutsideLibrary, "Refused: trickplay folder is not inside a configured library — " + issue.Path);
        }

        if (!Directory.Exists(issue.Path))
        {
            return FixResult.Fail(FixReason.SourceMissing, "The trickplay folder no longer exists: " + issue.Path);
        }

        if (OrphanCleanupScanner.HasCompanionVideoForTrickplay(issue.Path))
        {
            return FixResult.NoChange(FixReason.NothingToRemove, "Nothing to remove any more — the companion video reappeared next to \"" + Path.GetFileName(issue.Path) + "\" after the scan.");
        }

        return DisposeOfPath(issue, isDirectory: true, verb: "orphan trickplay folder", cancellationToken: cancellationToken);
    }

    private FixResult RemoveOrphanMetadata(Issue issue, CancellationToken cancellationToken)
    {
        if (!_libraryGuard.IsOrphanMetadataPath(issue.Path, issue.ItemId))
        {
            return FixResult.Refused(FixReason.OutsideLibrary, "Refused: metadata folder is not under a Jellyfin metadata root — " + issue.Path);
        }

        if (!Directory.Exists(issue.Path))
        {
            return FixResult.Fail(FixReason.SourceMissing, "The metadata folder no longer exists: " + issue.Path);
        }

        if (!PhysicalFileIdentity.TryRead(issue.Path, out var identity) || identity.IsReparsePoint)
        {
            return FixResult.Deferred(FixReason.SourceChanged, "Could not verify the metadata folder identity. It was left in place.");
        }

        return DisposeOfPath(issue, isDirectory: true, verb: "orphan metadata folder", metadataIdentity: identity, cancellationToken: cancellationToken);
    }

    private FixResult DisposeOfPath(Issue issue, bool isDirectory, string verb, PhysicalFileIdentity.Value? metadataIdentity = null, bool recycleOnly = false, CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance!.Configuration;
        var previewOnly = config.DryRun;
        if (metadataIdentity.HasValue)
        {
            if (SystemFolderFilter.ContainsProtectedEntries(issue.Path, cancellationToken))
            {
                return ProtectDirectory();
            }

            var refusal = VerifyMetadataForDisposal(issue, metadataIdentity.Value, cancellationToken, out config);
            if (refusal is not null)
            {
                return refusal;
            }

            previewOnly |= config.DryRun;
            if (!previewOnly)
            {
                if (!OrphanMetadataObservation.IsCurrent(issue, out var observation, cancellationToken))
                {
                    return MetadataChanged();
                }

                // Hashing may be slow on remote storage; authorization must follow the full read.
                refusal = VerifyMetadataForDisposal(issue, metadataIdentity.Value, cancellationToken, out config);
                if (refusal is not null)
                {
                    return refusal;
                }

                previewOnly |= config.DryRun;
                if (!observation.IsCurrent(cancellationToken))
                {
                    return MetadataChanged();
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        if (isDirectory && !metadataIdentity.HasValue)
        {
            if (_libraryGuard.IsLibraryRoot(issue.Path)
                || System.Linq.Enumerable.Any(_libraryGuard.GetEnabledLibraryLocations(null), root => LibraryGuard.IsUnder(root, issue.Path)))
            {
                return FixResult.Refused(FixReason.OutsideLibrary, "A library folder or its parent cannot be removed.");
            }

            if (_protection?.IsFixerBlocked(issue.Path, issue.Type) == true || _protection?.IsAnyDescendantProtected(issue.Path, issue.Type) == true)
            {
                return FixResult.Refused(FixReason.Protected, "The folder contains protected content. It was left in place.");
            }
        }

        if (isDirectory && SystemFolderFilter.ContainsProtectedEntries(issue.Path, cancellationToken))
        {
            return ProtectDirectory();
        }

        if (!metadataIdentity.HasValue)
        {
            var observed = OrphanRemovalObservation.Capture(issue.Path, cancellationToken);
            if (observed is null || !string.Equals(OrphanRemovalObservation.ReadDigest(issue.DetailsJson), observed, StringComparison.Ordinal))
            {
                if (observed is not null && !isDirectory && config.OrphanScanSubtitles
                    && ReadKind(issue.DetailsJson) == OrphanCleanupScanner.KindOrphanSubtitle)
                {
                    if (OrphanCleanupScanner.InspectSubtitle(issue.Path) is not { } fresh)
                    {
                        return FixResult.RefreshedFinding(null);
                    }

                    OrphanRemovalObservation.Attach(fresh, observed);
                    return FixResult.RefreshedFinding(fresh);
                }

                return FixResult.Fail(FixReason.SourceChanged, "MediaDash could not verify that these leftovers still match the scan. Nothing was removed. Run a fresh scan before removing them.");
            }
        }

        // Inferred leftovers can contain different artwork; retain a recoverable copy.
        var disposal = recycleOnly ? DisposalMethod.RecycleBin : config.OrphanCleanupDisposal;
        var fileName = Path.GetFileName(issue.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var descriptor = string.Format(
            CultureInfo.InvariantCulture,
            "Delete {0} \"{1}\" ({2}).",
            verb,
            fileName,
            disposal == DisposalMethod.RecycleBin ? "moved to recycle bin" : "permanent");

        if (previewOnly || config.DryRun)
        {
            return FixResult.DryRun(descriptor, issue.SizeSavings);
        }

        try
        {
            string? recyclePath = null;
            if (disposal == DisposalMethod.RecycleBin)
            {
                recyclePath = metadataIdentity.HasValue
                    ? _recycleBin.MoveManagedMetadataToBin(issue.Path)
                    : _recycleBin.MoveToBin(issue.Path);
            }
            else if (isDirectory)
            {
                Directory.Delete(issue.Path, recursive: true);
            }
            else
            {
                File.Delete(issue.Path);
            }

            _logger.LogInformation("OrphanCleanupFixer: {Desc}", descriptor);
            return new FixResult
            {
                Success = true,
                Outcome = FixOutcome.Applied,
                Message = descriptor,
                BytesFreed = issue.SizeSavings,
                RecyclePath = recyclePath
            };
        }
        catch (RecycleRenameNeedsReviewException ex)
        {
            return FixResult.Refused(FixReason.MoveNeedsReview, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "OrphanCleanupFixer: could not remove {Path}", issue.Path);
            if (ex.Message == MediaMoveSafety.UnsafeSourceDeletionMessage)
            {
                return FixResult.Fail(FixReason.RepairFailed, "Could not recycle orphan. Choose a recycle bin folder on the same mount as the source. The source was left in place.", ex.Message);
            }

            Api.Diagnostics.Record("OrphanCleanupFixer.Delete", "Could not remove the leftover \"" + issue.Path + "\". Give the user Jellyfin runs as write access there, or delete it by hand. Details: " + ex.Message);
            return FixResult.Fail(FixReason.AccessDenied, "Couldn't delete \"" + fileName + "\" — check that Jellyfin has write access to the containing folder.", ex.Message);
        }
    }

    private static FixResult ProtectDirectory()
        => FixResult.Refused(FixReason.Protected, "The folder contains a protected system, linked or hidden entry, or could not be fully checked. It was left in place.");

    private FixResult? VerifyMetadataForDisposal(Issue issue, PhysicalFileIdentity.Value identity, CancellationToken cancellationToken, out PluginConfiguration config)
    {
        cancellationToken.ThrowIfCancellationRequested();
        config = Plugin.Instance!.Configuration;
        if (!config.DryRun && !_libraryGuard.HasConfirmingMetadataScan(issue))
        {
            return FixResult.Deferred(FixReason.SourceChanged, "Metadata cleanup is waiting for confirmation. Run Jellyfin's Scan Media Library task after this finding was detected, then retry. The folder and approval were left in place.");
        }

        if (!config.OrphanScanMetadata || !_libraryGuard.IsOrphanMetadataInEnabledLocations(issue.Path, issue.ItemId, _libraryGuard.GetEnabledLibraryLocations(config.EnabledLibraries))
            || !LibraryGuard.HasOnlyManagedMetadata(issue.Path))
        {
            return FixResult.Deferred(FixReason.SourceChanged, "The metadata folder's scope, missing owner or cache-only contents could not be verified. It was left in place.");
        }

        config = Plugin.Instance!.Configuration;
        var enabled = _libraryGuard.GetEnabledLibraryLocations(config.EnabledLibraries).Count > 0;
        var policy = FixPolicyEvaluator.Evaluate(config, issue.Type, IssueStatus.Queued, FixIntent.Approved, enabled, false, false);
        if (!config.OrphanScanMetadata || !policy.Allowed)
        {
            return FixResult.Deferred(FixReason.TypeDisabled, "Metadata cleanup or its enabled library scope changed. The folder was left in place.");
        }

        if (_protection?.IsFixerBlocked(issue.Path, issue.Type) == true || _protection?.IsAnyDescendantProtected(issue.Path, issue.Type) == true)
        {
            return FixResult.Refused(FixReason.Protected, "The metadata folder contains protected content. It was left in place.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return !PhysicalFileIdentity.TryRead(issue.Path, out var current) || current != identity || current.IsReparsePoint
            ? MetadataChanged() : null;
    }

    private static FixResult MetadataChanged() => FixResult.Deferred(
        FixReason.SourceChanged,
        "The metadata folder changed or its original observation is unavailable. Undo this approval and rescan before approving the new finding. The folder was left in place.");
}
