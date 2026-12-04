using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.MediaDash.Fixers;

/// <summary>Conservative recovery fence for a rename whose remote result might not be known.</summary>
internal static class RecycleRenameJournal
{
    internal const string JournalDirectoryName = "recycle-rename-journal";
    internal const string PendingFileName = ".mediadash-rename-needs-review";

    internal static string ClaimPath(string journalRoot, string libraryPath)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryPath));
        if (OperatingSystem.IsWindows())
        {
            path = path.ToUpperInvariant();
        }

        return Path.Combine(journalRoot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))) + ".json");
    }

    internal static bool HasPending(string batch) => ExistsOrUnverifiable(Path.Combine(batch, PendingFileName));

    internal static string BatchClaimPath(string journalRoot, string batch) =>
        Path.Combine(journalRoot, "batch-" + Path.GetFileName(ClaimPath(journalRoot, batch)));

    internal static bool HasClaim(string journalRoot, string path) =>
        HasJournalRecord(journalRoot, ClaimPath(journalRoot, path));

    internal static bool HasBatchClaim(string journalRoot, string batch) =>
        HasJournalRecord(journalRoot, BatchClaimPath(journalRoot, batch));

    internal static void WriteNewDurable(string path, ReadOnlySpan<byte> payload)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        stream.Write(payload);
        stream.Flush(flushToDisk: true);
    }

    [SuppressMessage(
        "Security",
        "CA3003:Review code for file path injection vulnerabilities",
        Justification = "Consolidation operates on owned recycle batches under controller allowlisted source and configured target roots. Deletes apply only to recovery sidecars created by this method.")]
    internal static void RenameBatch(string journalRoot, string batch, string target, Action<string, string, bool>? rename = null)
    {
        var oldClaim = BatchClaimPath(journalRoot, batch);
        var newClaim = BatchClaimPath(journalRoot, target);
        var marker = Path.Combine(batch, PendingFileName);
        Directory.CreateDirectory(journalRoot);
        var intent = JsonSerializer.SerializeToUtf8Bytes(new { Source = batch, Target = target, CreatedUtc = DateTime.UtcNow });
        WriteNewDurable(oldClaim, intent);
        WriteNewDurable(newClaim, intent);
        WriteNewDurable(marker, intent);
        try
        {
            (rename ?? MediaMoveSafety.RenameNoCopy)(batch, target, true);
        }
        catch (MediaMoveSafety.CrossFilesystemRenameException)
        {
            File.Delete(marker);
            File.Delete(newClaim);
            File.Delete(oldClaim);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RecycleRenameNeedsReviewException(ex);
        }

        try
        {
            File.Delete(Path.Combine(target, PendingFileName));
            File.Delete(newClaim);
            File.Delete(oldClaim);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RecycleRenameNeedsReviewException(ex);
        }
    }

    internal static void Rename(
        string journalRoot,
        string libraryPath,
        string batch,
        string source,
        string target,
        bool directory,
        Action<string, string, bool> rename,
        bool holdAfterSuccess = false,
        bool reuseHeldBatch = false)
    {
        var claim = ClaimPath(journalRoot, libraryPath);
        var batchClaim = BatchClaimPath(journalRoot, batch);
        var marker = Path.Combine(batch, PendingFileName);
        if (LibraryGuard.HasReparsePointAncestor(Path.GetFullPath(journalRoot))
            || LibraryGuard.HasReparsePointAncestor(Path.GetFullPath(batch)))
        {
            throw new IOException("Cannot start recycle recovery journal through a symbolic link or junction.");
        }

        var markerExists = HasPending(batch);
        var batchClaimExists = HasBatchClaim(journalRoot, batch);
        if (reuseHeldBatch ? !markerExists || !batchClaimExists : markerExists || batchClaimExists)
        {
            throw new RecycleRenameNeedsReviewException();
        }

        Directory.CreateDirectory(journalRoot);
        if (ExistsOrUnverifiable(claim))
        {
            throw new RecycleRenameNeedsReviewException();
        }

        var intent = JsonSerializer.SerializeToUtf8Bytes(new { Source = source, Target = target, CreatedUtc = DateTime.UtcNow });
        WriteNewDurable(claim, intent);
        if (!reuseHeldBatch)
        {
            WriteNewDurable(batchClaim, intent);
            WriteNewDurable(marker, intent);
        }

        try
        {
            rename(source, target, directory);
        }
        catch (MediaMoveSafety.CrossFilesystemRenameException)
        {
            // An explicit EXDEV means the filesystem refused before renaming; only this
            // known non-mutation may release both fences for the mounted-bin fallback.
            if (!reuseHeldBatch)
            {
                File.Delete(marker);
                File.Delete(batchClaim);
            }

            File.Delete(claim);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RecycleRenameNeedsReviewException(ex);
        }

        try
        {
            if (!holdAfterSuccess)
            {
                File.Delete(marker);
                File.Delete(batchClaim);
            }

            File.Delete(claim);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The moved copy exists, but do not report completion if a durable fence still
            // needs review. In neither error path is it safe to remove recovery metadata.
            throw new RecycleRenameNeedsReviewException(ex);
        }
    }

    private static bool HasJournalRecord(string journalRoot, string claim)
    {
        // An absent journal on first use is normal. A directory that exists only as an
        // unreachable link, a regular file, or an inaccessible location is not.
        try
        {
            var flags = File.GetAttributes(journalRoot);
            return (flags & FileAttributes.Directory) == 0 || (flags & FileAttributes.ReparsePoint) != 0
                || ExistsOrUnverifiable(claim);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            // Path.GetAttributes reports this when the plugin data directory has not been
            // created yet by the test or first run. Rename must still create it successfully.
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool ExistsOrUnverifiable(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            // A failed remote lookup may be surfaced as ENOENT; one positive parent lookup
            // is required before treating the marker as missing. Other errors fail closed.
            try
            {
                return (File.GetAttributes(Path.GetDirectoryName(path)!) & FileAttributes.Directory) == 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
