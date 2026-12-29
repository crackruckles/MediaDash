using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Fixers;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.MediaDash.Api;

// Old diagnostics do not have an operation ID. Correlate to their own recorded attempts,
// never by a filename extracted from free text. Ambiguous/missing history stays actionable.
internal static class MoveDiagnosticRecovery
{
    private const string MoveRefused = "MediaMove.Refused";
    private const string NativeIndex = "Move.NativeIndex";
    private const string NativePendingMessage = "The files were moved, but Jellyfin has not picked them up at their new location yet. Run 'Scan Media Library' in the Jellyfin dashboard. Details: Jellyfin has not picked up the moved item at its new location yet. Run 'Scan Media Library' in the Jellyfin dashboard, then try again.";
    private const string PendingHistory = " Run Jellyfin's library scan to finish indexing and restore watched state.";
    private static readonly TimeSpan AttemptWindow = TimeSpan.FromSeconds(5);

    internal static bool IsCandidate(DiagnosticEntry entry) =>
        entry.Source == MoveRefused || (entry.Source == NativeIndex && entry.Message == NativePendingMessage);

    internal static HashSet<(string Source, int MessageHash)> FindResolved(
        IReadOnlyList<DiagnosticEntry> entries, MediaDashDb? db, ILibraryManager? library)
    {
        var candidates = entries.Where(IsCandidate).ToArray();
        HashSet<(string, int)> resolved = [];
        if (candidates.Length == 0 || db is null || library is null)
        {
            return resolved;
        }

        try
        {
            var history = db.History.GetMoveDiagnosticHistory(candidates.Min(e => e.AtUtc));
            if (history.Count >= HistoryStore.MoveDiagnosticHistoryLimit)
            {
                return resolved; // Partial history is not enough to verify a grouped entry.
            }

            var verified = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var entry in candidates)
            {
                if (IsResolved(entry, history, Verify))
                {
                    resolved.Add((entry.Source, entry.MessageHash));
                }
            }

            bool Verify(HistoryEntry attempt)
            {
                if (attempt.MoveOperationId is not { } operationId)
                {
                    return false;
                }

                if (!verified.TryGetValue(operationId, out var indexed))
                {
                    indexed = IsIndexed(db, library, attempt, operationId);
                    verified.Add(operationId, indexed);
                }

                return indexed;
            }
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The Errors tab must still load if the evidence cannot be read.
        }

        return resolved;
    }

    internal static bool IsResolved(DiagnosticEntry entry, IReadOnlyList<HistoryEntry> history, Func<HistoryEntry, bool> verify)
    {
        if (!IsCandidate(entry) || entry.Count < 1 || entry.AtUtc > entry.LastAtUtc)
        {
            return false;
        }

        var indexing = entry.Source == NativeIndex;
        var matches = history.Where(h => !h.WasDryRun && h.FixedAtUtc >= entry.AtUtc
            && h.FixedAtUtc - entry.LastAtUtc <= AttemptWindow
            && (indexing
                ? h.Success && h.Action.EndsWith(PendingHistory, StringComparison.Ordinal)
                : !h.Success && h.Action == entry.Message))
            .OrderBy(h => h.FixedAtUtc).ToArray();
        if (matches.Length != entry.Count || matches[0].FixedAtUtc - entry.AtUtc > AttemptWindow
            || matches[^1].FixedAtUtc < entry.LastAtUtc)
        {
            return false;
        }

        if (indexing)
        {
            return matches.All(verify);
        }

        // A later failed attempt must not disappear behind an earlier successful attempt.
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return matches.All(failed =>
            history.Where(h => !h.WasDryRun && h.Type == failed.Type && comparer.Equals(h.Path, failed.Path) && h.FixedAtUtc > failed.FixedAtUtc)
                .OrderByDescending(h => h.FixedAtUtc).ThenByDescending(h => h.Id).FirstOrDefault() is { Success: true } completed
                && verify(completed));
    }

    private static bool IsIndexed(MediaDashDb db, ILibraryManager library, HistoryEntry attempt, string operationId)
    {
        if (db.Moves.Read(operationId) is not { State: "Completed", CleanupComplete: true } operation
            || operation.HistoryId != attempt.Id
            || MediaMoveManifest.TryRead(operation.ManifestJson, operationId) is not { UndoOf: null } manifest)
        {
            return false;
        }

        var plan = manifest.Plan;
        if (plan.Type != attempt.Type || plan.Entries.Length == 0)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var paths = plan.ItemBindings.Select(binding => binding.Path).Append(plan.ItemPath)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Where(source => !string.IsNullOrEmpty(source))
            .Select(source => (Source: source, Entry: plan.Entries.FirstOrDefault(e => LibraryGuard.IsUnder(source, e.Source))))
            .Where(match => match.Entry is not null).ToArray();
        if (paths.Length == 0 || !plan.Entries.Any(e => string.Equals(e.Source, attempt.Path, comparison)))
        {
            return false;
        }

        foreach (var (source, entry) in paths)
        {
            var destination = Path.GetFullPath(Path.Combine(entry!.Destination, Path.GetRelativePath(entry.Source, source)));
            var indexed = library.FindByPath(destination, null);
            if (indexed is null || library.GetItemById(indexed.Id) is not { } item
                || !string.Equals(item.Path, destination, comparison)
                || (!File.Exists(destination) && !Directory.Exists(destination)))
            {
                return false;
            }
        }

        return true;
    }
}
