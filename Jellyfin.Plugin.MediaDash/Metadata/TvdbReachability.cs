using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.Metadata;

/// <summary>
/// Tracks whether the server can reach TVDb (api4.thetvdb.com). Issue #81: a Docker container on a NAS
/// that could not reach TVDb waited out a 30-second timeout inside the scan. This class tests the
/// connection once (at startup, before a scan needs TVDb, or when the user clicks "Test again"),
/// remembers the answer, and lets <see cref="TvdbClient"/> skip TVDb straight away while it is down.
/// Media grouping and duplicate checks then fall back to Jellyfin's own ids and file names; scans and
/// fixes carry on.
/// </summary>
public sealed class TvdbReachability : IDisposable
{
    /// <summary>The address tested. Any HTTP answer at all, even an error status, means TVDb is reachable.</summary>
    internal static readonly Uri ProbeUri = new("https://api4.thetvdb.com/v4/");

    /// <summary>How long the test waits for an answer.</summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a result is trusted before TVDb is tested again.</summary>
    internal static readonly TimeSpan RecheckAfter = TimeSpan.FromMinutes(15);

    private readonly Func<HttpClient> _clientFactory;
    private readonly ILogger _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _probeTimeout;
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly object _sync = new();
    private bool? _reachable;
    private DateTime? _checkedUtc;
    private string? _error;

    /// <summary>Initializes a new instance of the <see cref="TvdbReachability"/> class.</summary>
    /// <param name="httpClientFactory">Jellyfin's HTTP client factory.</param>
    /// <param name="logger">Logger.</param>
    public TvdbReachability(IHttpClientFactory httpClientFactory, ILogger<TvdbReachability> logger)
        : this(() => httpClientFactory.CreateClient(nameof(TvdbReachability)), logger, () => DateTime.UtcNow)
    {
    }

    internal TvdbReachability(Func<HttpClient> clientFactory, ILogger logger, Func<DateTime> utcNow, TimeSpan? probeTimeout = null)
    {
        _clientFactory = clientFactory;
        _logger = logger;
        _utcNow = utcNow;
        _probeTimeout = probeTimeout ?? ProbeTimeout;
    }

    /// <summary>
    /// Gets a value indicating whether TVDb failed its most recent test and that result is still fresh.
    /// While true, <see cref="TvdbClient"/> does not contact TVDb at all.
    /// </summary>
    public bool IsUnreachable
    {
        get
        {
            lock (_sync)
            {
                return _reachable == false && _checkedUtc is DateTime at && _utcNow() - at < RecheckAfter;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => _probeGate.Dispose();

    /// <summary>Gets the current state for the dashboard.</summary>
    /// <returns>The snapshot.</returns>
    public Api.TvdbStatus Snapshot()
    {
        lock (_sync)
        {
            return new Api.TvdbStatus
            {
                Reachable = _reachable,
                CheckedAtUtc = _checkedUtc,
                Error = _error,
                Host = ProbeUri.Host
            };
        }
    }

    /// <summary>
    /// Tests TVDb unless a result from the last <see cref="RecheckAfter"/> is still fresh.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when TVDb can be used.</returns>
    public async Task<bool> EnsureCheckedAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_reachable is bool known && _checkedUtc is DateTime at && _utcNow() - at < RecheckAfter)
            {
                return known;
            }
        }

        return await CheckAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tests TVDb now, whatever the last result was.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when TVDb answered.</returns>
    public async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        await _probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_probeTimeout);
            try
            {
                using var client = _clientFactory();
                client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
                using var request = new HttpRequestMessage(HttpMethod.Get, ProbeUri);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                ReportSuccess();
                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                ReportFailure("no answer within " + Math.Max(1, (int)_probeTimeout.TotalSeconds) + " seconds");
                return false;
            }
            catch (HttpRequestException ex)
            {
                ReportFailure(ex.Message);
                return false;
            }
        }
        finally
        {
            _probeGate.Release();
        }
    }

    /// <summary>Records that TVDb answered a request.</summary>
    internal void ReportSuccess()
    {
        bool recovered;
        lock (_sync)
        {
            recovered = _reachable == false;
            _reachable = true;
            _checkedUtc = _utcNow();
            _error = null;
        }

        if (recovered)
        {
            _logger.LogInformation("TVDb ({Host}) can be reached again; media grouping and duplicate checks use it from the next scan.", ProbeUri.Host);
        }
    }

    /// <summary>Records that TVDb could not be reached.</summary>
    /// <param name="error">What went wrong, in plain words.</param>
    internal void ReportFailure(string error)
    {
        bool firstFailure;
        lock (_sync)
        {
            firstFailure = _reachable != false;
            _reachable = false;
            _checkedUtc = _utcNow();
            _error = error;
        }

        if (firstFailure)
        {
            _logger.LogWarning("TVDb ({Host}) can't be reached: {Error}. MediaDash skips TVDb and groups and de-duplicates media by Jellyfin's ids and file names only; scans and fixes continue.", ProbeUri.Host, error);
            Api.Diagnostics.Record(
                "Tvdb.Unreachable",
                "MediaDash can't reach TVDb (" + ProbeUri.Host + "), so media grouping and duplicate checks use Jellyfin's ids and file names only and may be less accurate. Scans and fixes carry on. If Jellyfin runs in Docker or behind a firewall, check the server can open https://" + ProbeUri.Host + ". Details: " + error);
        }
    }
}
