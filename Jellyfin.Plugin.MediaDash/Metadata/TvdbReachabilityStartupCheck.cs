using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.Metadata;

/// <summary>
/// Tests TVDb shortly after Jellyfin starts so the Overview banner can say "TVDb can't be reached"
/// before the first scan needs it (issue #81). Skipped when both checks that use TVDb (Duplicates and
/// Ungrouped) are switched off. Never blocks startup and never throws.
/// </summary>
internal sealed class TvdbReachabilityStartupCheck : IHostedService, IDisposable
{
    // Let Jellyfin finish starting (network, plugins) before testing.
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);

    private readonly TvdbReachability _reachability;
    private readonly ILogger<TvdbReachabilityStartupCheck> _logger;
    private CancellationTokenSource? _cts;

    public TvdbReachabilityStartupCheck(TvdbReachability reachability, ILogger<TvdbReachabilityStartupCheck> logger)
    {
        _reachability = reachability;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = RunAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
    }

    public void Dispose() => _cts?.Dispose();

    internal static bool TvdbChecksEnabled(PluginConfiguration? config)
        => config is not null
            && !string.IsNullOrWhiteSpace(config.TvdbApiKey)
            && (config.DuplicateFixMode != FixMode.Off || config.UngroupedFixMode != FixMode.Off);

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(StartupDelay, cancellationToken).ConfigureAwait(false);
            if (!TvdbChecksEnabled(Plugin.Instance?.Configuration))
            {
                return;
            }

            await _reachability.CheckAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TVDb startup check could not run.");
        }
    }
}
