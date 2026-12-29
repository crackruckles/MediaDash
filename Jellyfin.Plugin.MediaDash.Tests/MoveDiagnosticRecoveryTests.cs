using System;
using Jellyfin.Plugin.MediaDash.Api;
using Jellyfin.Plugin.MediaDash.Data;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public class MoveDiagnosticRecoveryTests
{
    private static readonly DateTime Now = new(2026, 12, 29, 7, 0, 0, DateTimeKind.Utc);
    private const string Refusal = "Not moved: source changed.";
    private const string Pending = "The files were moved, but Jellyfin has not picked them up at their new location yet. Run 'Scan Media Library' in the Jellyfin dashboard. Details: Jellyfin has not picked up the moved item at its new location yet. Run 'Scan Media Library' in the Jellyfin dashboard, then try again.";
    private const string PendingAction = "Moved. Run Jellyfin's library scan to finish indexing and restore watched state.";

    [Fact]
    public void RefusalRequiresMatchingAttemptAndLaterVerifiedMoveOfSamePathAndType()
    {
        var error = Entry("MediaMove.Refused", Refusal);
        var failed = Attempt("/a.mkv", Refusal, 1, false);
        var other = Attempt("/b.mkv", "Moved.", 10);
        var recovered = Attempt("/a.mkv", "Moved.", 11);
        Assert.False(MoveDiagnosticRecovery.IsResolved(error, [failed, other], _ => true));
        Assert.False(MoveDiagnosticRecovery.IsResolved(error, [failed, recovered], _ => false));
        Assert.True(MoveDiagnosticRecovery.IsResolved(error, [failed, recovered], _ => true));
        Assert.False(MoveDiagnosticRecovery.IsResolved(error, [failed, recovered, Attempt("/a.mkv", Refusal, 20, false)], _ => true));
        Assert.False(error.Resolved);
        Assert.Equal("Error", error.Severity);
    }

    [Fact]
    public void DeduplicatedIndexWarningNeedsEveryOccurrenceVerified()
    {
        var error = Entry("Move.NativeIndex", Pending);
        error.Count = 2;
        error.LastAtUtc = Now.AddMinutes(10);
        var first = Attempt("/a.mkv", PendingAction, 1);
        var last = Attempt("/b.mkv", PendingAction, 601);
        Assert.False(MoveDiagnosticRecovery.IsResolved(error, [first], _ => true));
        Assert.False(MoveDiagnosticRecovery.IsResolved(error, [first, last], h => h.Path == first.Path));
        Assert.True(MoveDiagnosticRecovery.IsResolved(error, [first, last], _ => true));
        Assert.False(MoveDiagnosticRecovery.IsResolved(Entry("Move.NativeIndex", Pending + " different failure"), [first], _ => true));
    }

    [Fact]
    public void ResolvedSeverityDoesNotMisclassifyRealErrors()
    {
        Assert.Equal("Information", new DiagnosticEntry { Resolved = true }.Severity);
        Assert.Equal("Error", Entry("LibraryScanHold.RestartFailed", "Failed.").Severity);
    }

    private static DiagnosticEntry Entry(string source, string message) =>
        new() { Source = source, Message = message, AtUtc = Now, LastAtUtc = Now };

    private static HistoryEntry Attempt(string path, string action, int seconds, bool success = true) =>
        new() { Type = IssueType.Ungrouped, Path = path, Action = action, FixedAtUtc = Now.AddSeconds(seconds), Success = success };
}
