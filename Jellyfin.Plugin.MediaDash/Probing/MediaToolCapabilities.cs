using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Configuration;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.MediaDash.Probing;

/// <summary>Effective media-tool capabilities inside the Jellyfin process's environment.</summary>
public sealed class MediaToolCapabilities
{
    private const int OutputLimit = 131072;
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(5);
    private static readonly SemaphoreSlim ProbeLock = new(1, 1);
    private static ToolProbe? _cached;

    /// <summary>Gets the architecture of the Jellyfin process, which can differ from the NAS host.</summary>
    public string Architecture { get; init; } = RuntimeInformation.ProcessArchitecture.ToString();

    /// <summary>Gets the version token from the configured FFmpeg binary, or null when not verified.</summary>
    public string? FfmpegVersion { get; init; }

    /// <summary>Gets the version token from the configured FFprobe binary, or null when not verified.</summary>
    public string? FfprobeVersion { get; init; }

    /// <summary>Gets a value indicating whether FFmpeg's hardware encoder listing completed successfully.</summary>
    public bool HardwareEncoderListingVerified { get; init; }

    /// <summary>Gets hardware encoder names compiled into FFmpeg. This is not a device, driver, or permissions test.</summary>
    public IReadOnlyList<string> HardwareEncoders { get; init; } = [];

    /// <summary>Gets a value indicating whether a DRM render or NVIDIA device node is visible on Linux. Null means not checked or unknown; visibility does not prove permission or functionality.</summary>
    public bool? LinuxGpuDeviceVisible { get; init; }

    /// <summary>Gets a value indicating whether MediaDash is in low system impact mode.</summary>
    public bool LowSystemImpact { get; init; }

    /// <summary>Gets the upper bound on concurrent MediaDash media processes in the current mode.</summary>
    public int ConcurrentMediaProcessLimit { get; init; }

    /// <summary>Gets a value indicating whether hardware encoding is requested for quality re-encodes.</summary>
    public bool HardwareEncodingRequested { get; init; }

    /// <summary>Gets a value indicating whether hardware failure may fall back to software encoding.</summary>
    public bool SoftwareFallbackAllowed { get; init; }

    internal static async Task<MediaToolCapabilities> InspectAsync(IMediaEncoder encoder, PluginConfiguration? config, CancellationToken cancellationToken)
    {
        var ffmpegPath = encoder.EncoderPath ?? string.Empty;
        var ffprobePath = encoder.ProbePath ?? string.Empty;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ProbeBudget);
        ToolProbe? result = null;
        try
        {
            await ProbeLock.WaitAsync(budget.Token).ConfigureAwait(false);
            try
            {
                if (_cached is { } cached && cached.FfmpegPath == ffmpegPath && cached.FfprobePath == ffprobePath
                    && cached.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    result = cached;
                }
                else
                {
                    var ffmpeg = ParseVersion(await QueryAsync(ffmpegPath, "-version", budget.Token).ConfigureAwait(false), "ffmpeg");
                    var ffprobe = ParseVersion(await QueryAsync(ffprobePath, "-version", budget.Token).ConfigureAwait(false), "ffprobe");
                    var listing = ffmpeg is null ? null : await QueryAsync(ffmpegPath, "-encoders", budget.Token).ConfigureAwait(false);
                    var expiresAt = DateTimeOffset.UtcNow.AddSeconds(ffmpeg is not null && ffprobe is not null && listing is not null ? 300 : 15);
                    result = _cached = new ToolProbe(ffmpegPath, ffprobePath, ffmpeg, ffprobe, listing is not null, ParseHardwareEncoders(listing), expiresAt);
                }
            }
            finally
            {
                ProbeLock.Release();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A busy media-process slot or slow/missing executable does not make diagnostics unusable.
        }

        var lowImpact = config?.LowSystemImpactMode ?? true;
        return new MediaToolCapabilities
        {
            FfmpegVersion = result?.FfmpegVersion,
            FfprobeVersion = result?.FfprobeVersion,
            HardwareEncoderListingVerified = result?.HardwareEncoderListingVerified == true,
            HardwareEncoders = result?.HardwareEncoders ?? [],
            LinuxGpuDeviceVisible = SeeLinuxGpuDevice(),
            LowSystemImpact = lowImpact,
            ConcurrentMediaProcessLimit = lowImpact ? 1 : MediaProcess.MaxConcurrent,
            HardwareEncodingRequested = config?.UseHardwareEncoder == true,
            SoftwareFallbackAllowed = config?.AllowSoftwareEncodingFallback == true
        };
    }

    internal static string? ParseVersion(string? output, string name)
    {
        if (output is null)
        {
            return null;
        }

        var tokens = output.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length >= 3
            && string.Equals(tokens[0], name, StringComparison.Ordinal)
            && string.Equals(tokens[1], "version", StringComparison.Ordinal)
            && tokens[2].Length <= 80
            && tokens[2].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '+' or '.' or '-' or '~')
            ? tokens[2]
            : null;
    }

    internal static IReadOnlyList<string> ParseHardwareEncoders(string? output)
    {
        if (output is null)
        {
            return [];
        }

        var matches = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var row in output.Split('\n'))
        {
            var tokens = row.Split([' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2 || tokens[0].Length != 6 || tokens[0][0] != 'V')
            {
                continue;
            }

            var parts = tokens[1].Split('_');
            if (parts.Length == 2 && (parts[0] is "h264" or "hevc" or "av1" or "vp9")
                && (parts[1] is "nvenc" or "amf" or "qsv" or "vaapi" or "videotoolbox"))
            {
                matches.Add(tokens[1]);
            }
        }

        return [.. matches];
    }

    private static bool? SeeLinuxGpuDevice()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            // Device names and paths are not disclosed. Nodes may be absent in a container or
            // present but inaccessible to its service account; this is not a hardware readiness test.
            return File.Exists("/dev/nvidia0")
                || (Directory.Exists("/dev/dri") && Directory.EnumerateFileSystemEntries("/dev/dri", "renderD*").Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<string?> QueryAsync(string executable, string argument, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return null;
        }

        try
        {
            var media = await MediaProcess.AcquireAsync(cancellationToken).ConfigureAwait(false);
            await using var lifetime = media.ConfigureAwait(false);
            var process = media.Process;
            process.StartInfo.FileName = executable;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.ArgumentList.Add(argument);
            if (!media.Start())
            {
                return null;
            }

            var stdoutTask = ReadBoundedAsync(process.StandardOutput, keep: true, cancellationToken);
            var stderrTask = ReadBoundedAsync(process.StandardError, keep: false, cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode == 0 ? await stdoutTask.ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Do not return the configured executable path or raw diagnostics in a report.
            return null;
        }
    }

    private static async Task<string?> ReadBoundedAsync(StreamReader reader, bool keep, CancellationToken cancellationToken)
    {
        var result = keep ? new StringBuilder() : null;
        var buffer = new char[4096];
        var total = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (keep && total <= OutputLimit)
            {
                total += read;
                if (total <= OutputLimit)
                {
                    result!.Append(buffer, 0, read);
                }
            }
        }

        return total <= OutputLimit ? result?.ToString() : null;
    }

    private sealed record ToolProbe(
        string FfmpegPath, string FfprobePath, string? FfmpegVersion, string? FfprobeVersion,
        bool HardwareEncoderListingVerified, IReadOnlyList<string> HardwareEncoders, DateTimeOffset ExpiresAt);
}
