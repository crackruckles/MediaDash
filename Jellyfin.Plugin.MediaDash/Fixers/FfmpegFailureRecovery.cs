using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaDash.Fixers;

// Opt-in only for callers with a staged output and their existing output verification/commit gate.
// This component never commits a replacement. It retries at most once and never recurses.
internal sealed class FfmpegFailureRecovery(ILogger logger, IReadOnlyList<IFfmpegRecoveryHandler> handlers)
{
    // Null: no repair identified. False: identified but refused. True: retry and validation passed.
    internal async Task<bool?> TryRetryAsync(
        string inputPath,
        string outputPath,
        IReadOnlyList<string> args,
        string error,
        Func<IReadOnlyList<string>, Task<string?>> runOnce,
        Func<string, Task<string?>> validateOutput,
        CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(inputPath))
        {
            return null;
        }

        var inputIndex = -1;
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "-i")
            {
                if (inputIndex >= 0 || !string.Equals(args[i + 1], inputPath, StringComparison.Ordinal))
                {
                    return null;
                }

                inputIndex = i + 1;
            }
        }

        if (inputIndex < 0 || args.Count <= inputIndex + 1
            || !Path.IsPathFullyQualified(outputPath)
            || !string.Equals(args[^1], outputPath, StringComparison.Ordinal)
            || string.Equals(Path.GetFullPath(args[^1]), Path.GetFullPath(inputPath), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return null;
        }

        DirectoryInfo? workDirectory = null;
        string? workPath = null;
        var planned = false;
        try
        {
            foreach (var handler in handlers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!handler.MatchesFailure(inputPath, error))
                {
                    continue;
                }

                logger.LogInformation("FFmpeg recovery: checking {Handler} for {Input}", handler.Name, inputPath);
                using (var source = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous))
                {
                    var plan = handler.Diagnose(source);
                    if (plan is null)
                    {
                        logger.LogInformation("FFmpeg recovery: {Handler} found no safe repair for {Input}", handler.Name, inputPath);
                        continue;
                    }

                    planned = true;
                    logger.LogInformation("FFmpeg recovery: diagnosed {Handler} in {Input}: {Finding}", handler.Name, inputPath, plan.Finding);
                    workDirectory = Directory.CreateTempSubdirectory("mediadash-recovery-");
                    if (!FreeSpaceGuard.TryGetDiskSpace(workDirectory.FullName, out var available, out _) || available < source.Length)
                    {
                        logger.LogWarning("FFmpeg recovery: insufficient scratch space for {Input}", inputPath);
                        return false;
                    }

                    workPath = Path.Combine(workDirectory.FullName, "input" + Path.GetExtension(inputPath));
                    using var copy = new FileStream(workPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
                    source.Position = 0;
                    await source.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                    if (copy.Length != source.Length || !plan.TryApply(copy))
                    {
                        logger.LogWarning("FFmpeg recovery: working-copy validation failed for {Input}", inputPath);
                        return false;
                    }

                    await copy.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                var retryArgs = new string[args.Count];
                for (var i = 0; i < args.Count; i++)
                {
                    retryArgs[i] = i == inputIndex ? workPath : args[i];
                }

                cancellationToken.ThrowIfCancellationRequested();
                logger.LogInformation("FFmpeg recovery: repaired working copy with {Handler}; retrying operation for {Input}", handler.Name, inputPath);
                var retryError = await runOnce(retryArgs).ConfigureAwait(false);
                if (retryError is null)
                {
                    var validationError = await validateOutput(outputPath).ConfigureAwait(false);
                    if (validationError is null)
                    {
                        logger.LogInformation("FFmpeg recovery: retry and strict staged decode passed for {Input}; caller verification and commit still required", inputPath);
                        return true;
                    }

                    logger.LogWarning("FFmpeg recovery: staged output failed decoding for {Input}; original untouched ({Reason})", inputPath, validationError);
                    return false;
                }

                logger.LogWarning("FFmpeg recovery: retry failed for {Input}; cannot use staged output ({Reason})", inputPath, retryError);
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            logger.LogWarning(ex, "FFmpeg recovery: working-copy operation failed for {Input}", inputPath);
        }
        finally
        {
            try
            {
                if (workPath is not null)
                {
                    File.Delete(workPath);
                }

                workDirectory?.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "FFmpeg recovery: could not remove owned working copy for {Input}", inputPath);
            }
        }

        return planned ? false : null;
    }
}
