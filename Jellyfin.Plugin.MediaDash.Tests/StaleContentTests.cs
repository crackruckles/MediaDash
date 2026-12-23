using System;
using System.Collections.Generic;
using Jellyfin.Plugin.MediaDash.Scanners;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

public sealed class StaleContentTests
{
    private static readonly DateTime Cutoff = new(2026, 01, 01, 00, 00, 00, DateTimeKind.Utc);

    [Fact]
    public void FreshlyAdded_NeverPlayed_IsNotStale()
    {
        // Freshly imported items get a grace period — being new is not enough to be stale.
        Assert.False(StaleContentScanner.IsStale(Cutoff.AddDays(1), null, Cutoff));
    }

    [Fact]
    public void OldItem_NeverPlayed_IsStale()
    {
        Assert.True(StaleContentScanner.IsStale(Cutoff.AddDays(-1), null, Cutoff));
    }

    [Fact]
    public void OldItem_PlayedRecently_IsNotStale()
    {
        Assert.False(StaleContentScanner.IsStale(Cutoff.AddDays(-30), Cutoff.AddDays(1), Cutoff));
    }

    [Fact]
    public void OldItem_PlayedLongAgo_IsStale()
    {
        Assert.True(StaleContentScanner.IsStale(Cutoff.AddDays(-30), Cutoff.AddDays(-1), Cutoff));
    }

    [Fact]
    public void OldItem_PlayedOnCutoff_IsStale()
    {
        // Boundary: "played exactly at the cutoff" is not fresher than the cutoff, so it's stale.
        // Cutoff means "played since this point is fresh" — inclusive of moments strictly after.
        Assert.True(StaleContentScanner.IsStale(Cutoff.AddDays(-30), Cutoff, Cutoff));
    }

    [Fact]
    public void SeriesLastPlayIncludesRecentEpisodeAndDoesNotMixShows()
    {
        var show = Guid.NewGuid();
        var unwatched = Guid.NewGuid();
        var oldEpisode = new Episode { SeriesId = show };
        var recentlyPlayed = new Episode { SeriesId = show };
        var similarNamedShow = new Episode { SeriesId = Guid.NewGuid() };
        var neverPlayed = new Episode { SeriesId = unwatched };
        var dates = StaleContentScanner.LatestSeriesPlays(
            new HashSet<Guid> { show, unwatched },
            [oldEpisode, recentlyPlayed, similarNamedShow, neverPlayed],
            episode => ReferenceEquals(episode, oldEpisode) ? Cutoff.AddDays(-5)
                : ReferenceEquals(episode, recentlyPlayed) ? Cutoff.AddDays(2)
                : ReferenceEquals(episode, neverPlayed) ? null
                : throw new InvalidOperationException("Unrelated plays should not be read."),
            default);
        Assert.Equal(Cutoff.AddDays(2), dates[show]);
        Assert.Null(dates[unwatched]);
    }
}
