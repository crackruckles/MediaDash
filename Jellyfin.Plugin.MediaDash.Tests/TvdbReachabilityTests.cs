using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Metadata;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

// Issue #81: a server that can't reach api4.thetvdb.com must get a clear status (for the Overview
// banner), skip TVDb straight away instead of waiting on timeouts, and keep scanning.
[Collection("Diagnostics")]
public sealed class TvdbReachabilityTests
{
    [Fact]
    public async Task AnyHttpAnswerCountsAsReachable()
    {
        var probe = new ProbeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        var reachability = New(probe);

        Assert.True(await reachability.CheckAsync(CancellationToken.None));
        var status = reachability.Snapshot();
        Assert.True(status.Reachable);
        Assert.Null(status.Error);
        Assert.Equal("api4.thetvdb.com", status.Host);
        Assert.Equal(TvdbReachability.ProbeUri, Assert.Single(probe.Requests));
        Assert.False(reachability.IsUnreachable);
    }

    [Fact]
    public async Task ConnectionFailureIsReportedAsUnreachable()
    {
        var reachability = New(new ProbeHandler(_ => throw new HttpRequestException("Name or service not known")));

        Assert.False(await reachability.CheckAsync(CancellationToken.None));
        var status = reachability.Snapshot();
        Assert.False(status.Reachable);
        Assert.Contains("Name or service not known", status.Error, StringComparison.Ordinal);
        Assert.NotNull(status.CheckedAtUtc);
        Assert.True(reachability.IsUnreachable);
    }

    [Fact]
    public async Task NoAnswerWithinTheTimeoutIsUnreachable()
    {
        var reachability = New(new ProbeHandler(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }), probeTimeout: TimeSpan.FromMilliseconds(100));

        Assert.False(await reachability.CheckAsync(CancellationToken.None));
        Assert.Contains("no answer", reachability.Snapshot().Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsAnOutage()
    {
        var reachability = New(new ProbeHandler(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reachability.CheckAsync(cts.Token));
        Assert.Null(reachability.Snapshot().Reachable);
    }

    [Fact]
    public async Task ResultIsReusedThenRetestedAfterTheRecheckWindow()
    {
        var now = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);
        var fail = true;
        var probe = new ProbeHandler(_ => fail
            ? throw new HttpRequestException("refused")
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var reachability = New(probe, () => now);

        Assert.False(await reachability.EnsureCheckedAsync(CancellationToken.None));
        Assert.False(await reachability.EnsureCheckedAsync(CancellationToken.None));
        Assert.Single(probe.Requests);

        fail = false;
        now += TvdbReachability.RecheckAfter + TimeSpan.FromSeconds(1);
        Assert.False(reachability.IsUnreachable);
        Assert.True(await reachability.EnsureCheckedAsync(CancellationToken.None));
        Assert.Equal(2, probe.Requests.Count);
        Assert.True(reachability.Snapshot().Reachable);
    }

    [Fact]
    public async Task ClientSkipsTvdbWithoutANetworkCallWhileItIsUnreachable()
    {
        var reachability = New(new ProbeHandler(_ => throw new HttpRequestException("refused")));
        await reachability.CheckAsync(CancellationToken.None);
        var tvdb = new MediaIdentityTests.FakeTvdb();
        using var client = new TvdbClient(() => new HttpClient(tvdb, false), NullLogger.Instance, TimeSpan.Zero, reachability);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.SearchAsync("key", "The Mentalist", "series", CancellationToken.None));
        Assert.Contains("skipped", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, client.RequestsSent);
        Assert.Equal(0, tvdb.Logins);
        Assert.Equal(0, tvdb.Searches);
        Assert.False(await client.IsAvailableAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ClientReportsItsOwnTimeoutAsAnOutageNotACancellation()
    {
        var reachability = New(new ProbeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        // HttpClient reports its own timeout as a TaskCanceledException while the caller's token is not cancelled.
        var handler = new ProbeHandler(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing."));
        using var client = new TvdbClient(() => new HttpClient(handler, false), NullLogger.Instance, TimeSpan.Zero, reachability);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.SearchAsync("key", "The Mentalist", "series", CancellationToken.None));
        Assert.Contains("did not answer", error.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.True(reachability.IsUnreachable);
        Assert.False(reachability.Snapshot().Reachable);
    }

    [Fact]
    public async Task ClientSuccessAfterTheRecheckWindowMarksTvdbReachableAgain()
    {
        var now = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);
        var reachability = New(new ProbeHandler(_ => throw new HttpRequestException("unused")), () => now);
        reachability.ReportFailure("earlier outage");
        Assert.True(reachability.IsUnreachable);
        var tvdb = new MediaIdentityTests.FakeTvdb();
        tvdb.Search["The Mentalist"] = """[{"tvdb_id":"82459","name":"The Mentalist","year":"2008"}]""";
        using var client = new TvdbClient(() => new HttpClient(tvdb, false), NullLogger.Instance, TimeSpan.Zero, reachability);

        now += TvdbReachability.RecheckAfter + TimeSpan.FromMinutes(1);
        var hits = await client.SearchAsync("key", "The Mentalist", "series", CancellationToken.None);

        Assert.Single(hits);
        Assert.True(reachability.Snapshot().Reachable);
        Assert.False(reachability.IsUnreachable);
    }

    [Theory]
    [InlineData(FixMode.Off, FixMode.Off, "test-key", false)]
    [InlineData(FixMode.ManualApprove, FixMode.Off, "test-key", true)]
    [InlineData(FixMode.Off, FixMode.Automatic, "test-key", true)]
    [InlineData(FixMode.ManualApprove, FixMode.Automatic, "", false)]
    [InlineData(FixMode.ManualApprove, FixMode.Automatic, "  ", false)]
    public void StartupTestOnlyRunsWhenAFeatureUsesConfiguredTvdb(FixMode duplicates, FixMode ungrouped, string key, bool expected)
    {
        var config = new PluginConfiguration { DuplicateFixMode = duplicates, UngroupedFixMode = ungrouped, TvdbApiKey = key };
        Assert.Equal(expected, TvdbReachabilityStartupCheck.TvdbChecksEnabled(config));
    }

    internal static TvdbReachability New(ProbeHandler probe, Func<DateTime>? utcNow = null, TimeSpan? probeTimeout = null)
        => new(() => new HttpClient(probe, false), NullLogger.Instance, utcNow ?? (() => DateTime.UtcNow), probeTimeout);

    internal sealed class ProbeHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return respond(cancellationToken);
        }
    }
}

// Separate class: it opens a MediaDashDb and clears SQLite pools, so it belongs with the other DB tests.
[Collection("MediaDashDb")]
public sealed class TvdbUnreachableGroupingTests
{
    [Fact]
    public async Task SeriesGroupingSkipsTvdbAndStillFinishesWhenItIsUnreachable()
    {
        var root = Directory.CreateTempSubdirectory("md-tvdb-down-");
        try
        {
            var db = new MediaDashDb(Path.Combine(root.FullName, "test.db"));
            var reachability = TvdbReachabilityTests.New(new TvdbReachabilityTests.ProbeHandler(_ => throw new HttpRequestException("Connection refused")));
            var tvdb = new MediaIdentityTests.FakeTvdb();
            tvdb.Search["Some Unidentified Show"] = """[{"tvdb_id":"1","name":"Some Unidentified Show","year":"2020"}]""";
            using var client = new TvdbClient(() => new HttpClient(tvdb, false), NullLogger.Instance, TimeSpan.Zero, reachability);
            var folder = Path.Combine(root.FullName, "TV", "Some Unidentified Show");
            Directory.CreateDirectory(folder);
            var show = new Series { Id = Guid.NewGuid(), Name = "Some Unidentified Show", Path = folder };
            var service = new MediaIdentityService(db.Identities, client, NullLogger.Instance, () => new List<Series> { show });

            var masters = await service.ResolveSeriesMastersAsync([], new PluginConfiguration { TvTargetPath = Path.Combine(root.FullName, "TV"), TvdbApiKey = "test-key" }, CancellationToken.None);

            Assert.Empty(masters);
            Assert.Equal(0, tvdb.Logins);
            Assert.Equal(0, tvdb.Searches);
            Assert.Equal(0, client.RequestsSent);
            Assert.False(reachability.Snapshot().Reachable);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
