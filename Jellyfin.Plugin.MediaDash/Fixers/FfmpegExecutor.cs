using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.Fixers;

/// <summary>
/// Runs the server's bundled ffmpeg for remux and transcode operations.
/// </summary>
public sealed class FfmpegExecutor
{
    internal const string RecoveryRefused = "The attempted FFmpeg recovery did not produce a verified output.";
    private const string IncompleteCodecProbe = "Could not find codec parameters";
    private const string OutTimeKey = "out_time_us=";

    private static readonly string[] ProgressKeys =
    [
        "frame=", "fps=", "bitrate=", "total_size=", "out_time_ms=", "out_time=",
        "dup_frames=", "drop_frames=", "speed=", "progress="
    ];

    // Source demux/decode signatures. The generic invalid-data message is handled separately
    // because an output muxer can emit it for an unsupported stream or missing codec parameters.
    // Real-world provenance: reported by users hitting DVR-recorded .mpg with mpeg2video + ac3
    // corruption ("expacc out-of-range", "Invalid frame dimensions 0x0"), plus the well-known
    // fixture cases (missing MOOV and unreadable EBML headers).
    private static readonly string[] CorruptSourceMarkers =
    [
        "Invalid frame dimensions", // mpeg2video demuxer confusion
        "error decoding", // covers audio-block + video-block decode failures
        "moov atom not found", // MP4 header damage / truncation
        "EBML header parsing failed", // MKV header damage
        "expacc", // ac3 bitstream corruption ("expacc N is out-of-range")
        "bandwidth code", // ac3 header damage
        "ignoring pic cod ext", // mpeg2 picture-extension header damage
        "Header missing" // various demuxer header issues
    ];

    // Any MediaDash-sidecar ffmpeg older than this is considered orphaned (crash / hot-reload leftover)
    // and safe to kill. A living sibling started seconds ago is NOT stale, so the sweep must not touch it.
    private static readonly TimeSpan StaleFfmpegWindow = TimeSpan.FromMinutes(5);

    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<FfmpegExecutor> _logger;
    private readonly FfmpegFailureRecovery _failureRecovery;

    /// <summary>
    /// Initializes a new instance of the <see cref="FfmpegExecutor"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Instance of the <see cref="IMediaEncoder"/> interface.</param>
    /// <param name="logger">The logger.</param>
    public FfmpegExecutor(IMediaEncoder mediaEncoder, ILogger<FfmpegExecutor> logger)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
        _failureRecovery = new FfmpegFailureRecovery(logger, [new MatroskaHevcVersionRepair()]);
    }

    /// <summary>
    /// Runs ffmpeg with the given arguments.
    /// </summary>
    /// <param name="args">The ffmpeg arguments.</param>
    /// <param name="timeout">Maximum run time before the process is killed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional 0..1 progress reporter, driven by ffmpeg's own <c>-progress pipe:2</c> output when <paramref name="totalDurationSeconds"/> is set.</param>
    /// <param name="totalDurationSeconds">The expected total duration of the output; used to convert ffmpeg's out_time_us into a fraction. Set to 0 to skip progress plumbing.</param>
    /// <param name="recordDiagnosticOnTimeout">When false, a wall-clock timeout returns the error string but does NOT surface an Ffmpeg.Timeout to the Errors tab. Used by callers that retry with a longer window (TrackFixer): only the retry's failure should show up, otherwise every successful large-file remux leaves a stale "timeout" in the Errors tab.</param>
    /// <param name="recordDiagnosticOnFailure">When false, an ffmpeg exit-code failure returns the stderr tail but does NOT surface an Ffmpeg.Error to the Errors tab. Used by fall-through pipelines (PlayabilityFixer's repair ladder) where each rung is EXPECTED to fail on files it can't handle — the next rung takes over. The final outcome (rescue vs delete) is what the user should see, not each rung's probe result.</param>
    /// <param name="recoveryInputPath">Opt-in input for one reactive repair retry. Only use for a staged output with caller verification and commit.</param>
    /// <param name="recoveryOutputPath">Caller-owned output sidecar which still goes through normal verification and replacement.</param>
    /// <returns>The last portion of stderr on failure, or null on success.</returns>
    public async Task<string?> RunAsync(
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IProgress<double>? progress = null,
        double totalDurationSeconds = 0,
        bool recordDiagnosticOnTimeout = true,
        bool recordDiagnosticOnFailure = true,
        string? recoveryInputPath = null,
        string? recoveryOutputPath = null)
    {
        var attempt = await RunOnceAsync(args, timeout, progress, totalDurationSeconds, recordDiagnosticOnTimeout, cancellationToken).ConfigureAwait(false);
        if (!attempt.FailedExit || attempt.Error is not string error)
        {
            return attempt.Error;
        }

        if (recoveryInputPath is not null && recoveryOutputPath is not null)
        {
            var recovered = await _failureRecovery.TryRetryAsync(
                recoveryInputPath,
                recoveryOutputPath,
                args,
                error,
                async retryArgs => (await RunOnceAsync(retryArgs, timeout, progress, totalDurationSeconds, false, cancellationToken).ConfigureAwait(false)).Error,
                async stagedPath =>
                {
                    // Bounded strict decode of recovered output only; callers also verify stream
                    // inventory, duration and current policy before any replacement.
                    var validationTimeout = timeout < TimeSpan.FromMinutes(30) ? timeout : TimeSpan.FromMinutes(30);
                    string[] decode = ["-xerror", "-i", stagedPath, "-map", "0:v", "-map", "0:a?", "-f", "null", "-"];
                    return (await RunOnceAsync(decode, validationTimeout, null, 0, false, cancellationToken).ConfigureAwait(false)).Error;
                },
                cancellationToken).ConfigureAwait(false);
            if (recovered == true)
            {
                return null;
            }

            if (recovered == false)
            {
                error = RecoveryRefused;
            }
        }

        if (recordDiagnosticOnFailure && !IsCorruptSourceError(error))
        {
            Api.Diagnostics.Record("Ffmpeg.Error", DescribeFailedAttempt(error) + " FFmpeg details" + FindInputHint(args) + ": " + TrimForDiagnostic(error));
        }

        return error;
    }

    private async Task<(string? Error, bool FailedExit)> RunOnceAsync(
        IReadOnlyList<string> args,
        TimeSpan timeout,
        IProgress<double>? progress,
        double totalDurationSeconds,
        bool recordDiagnosticOnTimeout,
        CancellationToken cancellationToken)
    {
        var encoderPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrEmpty(encoderPath))
        {
            return ("The server has no ffmpeg configured.", false);
        }

        var media = await Probing.MediaProcess.AcquireAsync(cancellationToken).ConfigureAwait(false);
        await using var lifetime = media.ConfigureAwait(false);

        // Orphan-sweep before spawning: a hot-reloaded plugin or a Jellyfin crash mid-encode can leave a
        // stale ffmpeg still writing to our sidecar path. Two ffmpegs open on the same output produces
        // interleaved garbage. Anything that clearly belongs to us (cmdline contains a mediadash.tmp/new
        // marker) gets killed and its output cleaned up so the fresh encode starts on a clean file.
        SweepStaleMediaDashFfmpegs();

        var reportProgress = progress is not null && totalDurationSeconds > 0;

        var process = media.Process;
        process.StartInfo.FileName = encoderPath;
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.CreateNoWindow = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.ArgumentList.Add("-nostdin");
        process.StartInfo.ArgumentList.Add("-y");
        process.StartInfo.ArgumentList.Add("-v");
        process.StartInfo.ArgumentList.Add("error");
        if (reportProgress)
        {
            // ffmpeg writes key=value blocks to fd 2 alongside any error messages;
            // out_time_us gives us elapsed encoded microseconds without polling temp file sizes.
            process.StartInfo.ArgumentList.Add("-progress");
            process.StartInfo.ArgumentList.Add("pipe:2");
            process.StartInfo.ArgumentList.Add("-nostats");
        }

        // Low system impact mode: throttle ffmpeg to native input rate via `-re`, which caps
        // effective throughput at 1x realtime. Turns a 5-minute encode of a 45-minute episode
        // into a 45-minute encode with much lower CPU peaks — the whole point for users whose
        // media server is also their daily-driver desktop. Stream-copy remuxes keep their normal
        // speed so fixed command timeouts remain usable; no-op on calls with no `-i`.
        var effectiveArgs = (Plugin.Instance?.Configuration?.LowSystemImpactMode ?? false)
            ? InjectRealtimeThrottle(args)
            : args;

        foreach (var arg in effectiveArgs)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        _logger.LogInformation("Running ffmpeg {Args}", string.Join(' ', effectiveArgs));
        try
        {
            media.Start();
            TryLowerPriority(process);
            var stderrTail = new StringBuilder();
            string? line;
            while ((line = await process.StandardError.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false)) is not null)
            {
                if (reportProgress && line.StartsWith(OutTimeKey, StringComparison.Ordinal))
                {
                    if (long.TryParse(line.AsSpan(OutTimeKey.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                    {
                        var fraction = us / (totalDurationSeconds * 1_000_000.0);
                        progress!.Report(Math.Clamp(fraction, 0, 1));
                    }

                    continue;
                }

                // Skip the rest of the -progress noise; keep only real error/warning lines for diagnostics.
                if (reportProgress && IsProgressKeyValueLine(line))
                {
                    continue;
                }

                stderrTail.AppendLine(line);
                if (stderrTail.Length > 4000)
                {
                    stderrTail.Remove(0, stderrTail.Length - 2000);
                }
            }

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var tail = stderrTail.ToString();
                var msg = string.IsNullOrWhiteSpace(tail) ? $"ffmpeg exited with code {process.ExitCode}" : tail;
                return (msg, true);
            }

            return (null, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var msg = TimeoutError(timeout);
            if (recordDiagnosticOnTimeout)
            {
                Api.Diagnostics.Record("Ffmpeg.Timeout", "ffmpeg took longer than the " + timeout + " limit" + FindInputHint(args) + " and was stopped. The original was not replaced. Check storage speed or try again when the server is less busy.");
            }

            return (msg, false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to run ffmpeg at {Path}", encoderPath);
            Api.Diagnostics.Record("Ffmpeg.RunFailed", "MediaDash could not run ffmpeg at '" + encoderPath + "', so no re-encode fixes can run. Check the FFmpeg path in Jellyfin's transcoding settings and that the file exists and can be run. Details: " + ex.Message);
            return (ex.Message, false);
        }
    }

    /// <summary>Sentinel test callers use to detect a wall-clock timeout vs any other ffmpeg failure.</summary>
    /// <param name="error">The error string returned by <see cref="RunAsync"/>.</param>
    /// <returns>True if the failure was due to the RunAsync timeout expiring.</returns>
    public static bool IsTimeoutError(string error)
    {
        return error is not null && error.Contains("time limit and was stopped", StringComparison.Ordinal);
    }

    /// <summary>
    /// Classifies whether an ffmpeg stderr tail indicates the SOURCE file is malformed / corrupt.
    /// Callers use this to promote a fixer failure from "raw ffmpeg error" (which needs a Report-an-issue
    /// button) to "source is broken, try the Playability repair ladder instead" (which is actionable).
    /// </summary>
    /// <param name="error">The error string returned by <see cref="RunAsync"/> (stderr tail).</param>
    /// <returns>True if any known corrupt-source signature is present. False for empty input.</returns>
    public static bool IsCorruptSourceError(string? error)
    {
        if (string.IsNullOrEmpty(error))
        {
            return false;
        }

        foreach (var marker in CorruptSourceMarkers)
        {
            if (error.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return error.Contains("Invalid data found when processing", StringComparison.OrdinalIgnoreCase)
            && !error.Contains("Could not write header", StringComparison.OrdinalIgnoreCase)
            && !error.Contains(IncompleteCodecProbe, StringComparison.OrdinalIgnoreCase);
    }

    internal static string DescribeFailedAttempt(string error)
    {
        const string original = " The original was not replaced.";
        if (error.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)
            || error.Contains("There is not enough space", StringComparison.OrdinalIgnoreCase))
        {
            return "FFmpeg ran out of space." + original + " Free space on the output drive, then retry.";
        }

        if (Probing.FfprobeService.HasDecodeInfrastructureError(error))
        {
            return "FFmpeg could not access the file, storage, or decoder." + original + " Check the details before retrying.";
        }

        if (error.Contains("Could not write header", StringComparison.OrdinalIgnoreCase))
        {
            return "FFmpeg could not start writing the output file." + original + " Check the output format and its supported tracks.";
        }

        if (error.Contains(IncompleteCodecProbe, StringComparison.OrdinalIgnoreCase))
        {
            return "FFmpeg could not identify all the media tracks." + original + " Try playback in Jellyfin before deciding whether the file needs repair.";
        }

        return "FFmpeg could not finish processing this file." + original + " The cause was not confirmed; check the details before retrying.";
    }

    private static string TimeoutError(TimeSpan timeout) => $"ffmpeg exceeded the {timeout} time limit and was stopped";

    private static string FindInputHint(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], "-i", StringComparison.Ordinal))
            {
                return " on '" + args[i + 1] + "'";
            }
        }

        return string.Empty;
    }

    private static string TrimForDiagnostic(string message)
    {
        // Diagnostic panel prefers a single readable line — collapse whitespace + cap length.
        var collapsed = System.Text.RegularExpressions.Regex.Replace(message, @"\s+", " ").Trim();
        return collapsed.Length > 400 ? collapsed[..400] + "…" : collapsed;
    }

    private static bool IsProgressKeyValueLine(string line)
    {
        // -progress emits `key=value` lines (fps, bitrate, speed, progress, per-stream stats). Only
        // filter when the line matches the exact `key=value` shape — a real error whose message happens
        // to start with a progress key ("bitrate=" telemetry from x265 that ALSO carries an error, or
        // "stream_0_0: audio stream missing") must still bubble up in the stderr tail.
        foreach (var key in ProgressKeys)
        {
            if (!line.StartsWith(key, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = line.AsSpan(key.Length);
            // A pure progress value has no spaces (e.g. "fps=42.0"); anything else is a real message.
            if (rest.IndexOf(' ') < 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Prepends ffmpeg's <c>-re</c> flag right before the first <c>-i</c> in the caller's arg list,
    /// throttling input reads to native frame rate. Idempotent: if the caller already passed
    /// <c>-re</c>, returns the input unchanged. No-op when there is no <c>-i</c> (e.g. probe-only
    /// or filter-only invocations) since <c>-re</c> is meaningful only against an input.
    /// Internal for direct unit testing.
    /// </summary>
    /// <param name="args">The caller's ffmpeg arguments.</param>
    /// <returns>A new list with <c>-re</c> inserted, or the original list when insertion is a no-op.</returns>
    internal static IReadOnlyList<string> InjectRealtimeThrottle(IReadOnlyList<string> args)
    {
        var hasCopy = false;
        var hasEncoder = false;
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "-c" || args[i] == "-codec" || args[i].StartsWith("-c:", StringComparison.Ordinal)
                || args[i].StartsWith("-codec:", StringComparison.Ordinal) || args[i] is "-vcodec" or "-acodec" or "-scodec")
            {
                hasCopy |= args[i + 1] == "copy";
                hasEncoder |= args[i + 1] != "copy";
            }
        }

        if (hasCopy && !hasEncoder)
        {
            return args;
        }

        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "-re", StringComparison.Ordinal))
            {
                return args;
            }
        }

        var iIndex = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "-i", StringComparison.Ordinal))
            {
                iIndex = i;
                break;
            }
        }

        if (iIndex < 0)
        {
            return args;
        }

        var result = new List<string>(args.Count + 1);
        for (var i = 0; i < args.Count; i++)
        {
            if (i == iIndex)
            {
                result.Add("-re");
            }

            result.Add(args[i]);
        }

        return result;
    }

    // ffmpeg-encoding fixers (Transcode, Track, TrickplayOptimize, EmbeddedCoverArt) are the CPU-heavy
    // side of the plugin. Mirrors FfprobeService.TryLowerPriority so a busy transcode yields to
    // playback / other interactive work. Honours ScanBelowNormalPriority — the config docstring
    // already promises "ffprobe/ffmpeg", this closes the fixer-side gap without a new setting.
    private static void TryLowerPriority(Process process)
    {
        if (!(Plugin.Instance?.Configuration?.ScanBelowNormalPriority ?? true))
        {
            return;
        }

        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception)
        {
            // Process may have exited, or the host may refuse the change (rootless container without
            // CAP_SYS_NICE, some macOS sandboxes). Silent by design — this is a hint, not a contract.
        }
    }

    private void SweepStaleMediaDashFfmpegs()
    {
        // /proc/<pid>/cmdline is the cheap cross-distro way to read a process's argv without shelling out.
        // Windows would need System.Management (WMI) or P/Invoke to CreateToolhelp32Snapshot — not worth
        // pulling in for the primary failure mode we care about (Linux container hot-reload).
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return;
        }

        try
        {
            foreach (var p in Process.GetProcessesByName("ffmpeg"))
            {
                using (p)
                {
                    string? cmd;
                    try
                    {
                        var cmdlinePath = "/proc/" + p.Id.ToString(CultureInfo.InvariantCulture) + "/cmdline";
                        if (!File.Exists(cmdlinePath))
                        {
                            continue;
                        }

                        cmd = File.ReadAllText(cmdlinePath);
                    }
                    catch (IOException)
                    {
                        continue;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        continue;
                    }

                    if (!ContainsMediadashSidecarMarker(cmd))
                    {
                        continue;
                    }

                    // Only kill processes older than the safe-orphan window. A live sibling ffmpeg
                    // started seconds ago is not stale — killing it would corrupt an in-flight fix
                    // (e.g. trickplay conversion running in parallel with a track/transcode fix).
                    try
                    {
                        if ((DateTime.UtcNow - p.StartTime.ToUniversalTime()) < StaleFfmpegWindow)
                        {
                            continue;
                        }
                    }
                    catch (Exception)
                    {
                        // If StartTime is unreadable we can't judge age — err on the side of leaving it alone.
                        continue;
                    }

                    // /proc/pid/cmdline uses NUL as the argv separator. The output path is the last argument.
                    var args = cmd.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    var outputPath = args.Length > 0 ? args[^1] : null;

                    _logger.LogWarning(
                        "Killing stale MediaDash ffmpeg pid={Pid}, output={Output}. Likely an orphan from a hot-reload or a Jellyfin restart mid-encode.",
                        p.Id,
                        outputPath ?? "(unknown)");
                    try
                    {
                        p.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Could not kill stale ffmpeg pid={Pid}", p.Id);
                    }

                    if (outputPath is not null
                        && ContainsMediadashSidecarMarker(outputPath)
                        && File.Exists(outputPath))
                    {
                        try
                        {
                            File.Delete(outputPath);
                        }
                        catch (IOException ex)
                        {
                            _logger.LogWarning(ex, "Could not delete stale sidecar {Path}", outputPath);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MediaDash ffmpeg sweep failed");
        }
    }

    private static bool ContainsMediadashSidecarMarker(string s)
    {
        return s.Contains("mediadash.tmp", StringComparison.Ordinal)
            || s.Contains("mediadash.new", StringComparison.Ordinal)
            || s.Contains("mediadash.swap", StringComparison.Ordinal)
            || s.Contains("mediadash.strip", StringComparison.Ordinal)
            || s.Contains("mediadash.repair.", StringComparison.Ordinal);
    }
}
