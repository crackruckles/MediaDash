using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Jellyfin.Plugin.MediaDash.Probing;

namespace Jellyfin.Plugin.MediaDash.Scanners;

// Consent to clean companions is limited to what was present in the dedicated folder when
// the finding was made. Bound the scan work and leave unreadable/oversized files untouched.
internal static class DuplicateSidecars
{
    private const int MaxEntries = 128;
    private const int MaxCompanions = 16;
    private const int MaxBytes = 2 * 1024 * 1024;

    internal static Dictionary<string, string> Capture(string videoPath, string keeperPath)
    {
        var companions = new Dictionary<string, string>(StringComparer.Ordinal);
        var folder = Path.GetDirectoryName(videoPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.IsNullOrEmpty(folder) || string.Equals(folder, Path.GetDirectoryName(keeperPath), comparison))
        {
            return companions;
        }

        try
        {
            var entries = new DirectoryInfo(folder).EnumerateFileSystemInfos().Take(MaxEntries + 1).ToList();
            if (entries.Count > MaxEntries || entries.Any(e => e is DirectoryInfo
                || (!string.Equals(e.FullName, videoPath, comparison) && MediaFormats.All.Contains(e.Extension))))
            {
                return companions;
            }

            foreach (var entry in entries.Where(e => !string.Equals(e.FullName, videoPath, comparison)
                && IsCompanion(videoPath, e.FullName)).Take(MaxCompanions))
            {
                if (TryFingerprint(entry.FullName) is { } fingerprint)
                {
                    companions.Add(entry.Name, fingerprint);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No inventory means no companion cleanup.
            companions.Clear();
        }

        return companions;
    }

    internal static bool IsCompanion(string videoPath, string path)
    {
        var stem = Path.GetFileNameWithoutExtension(videoPath);
        var name = Path.GetFileName(path);
        return name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(stem + "-", StringComparison.OrdinalIgnoreCase)
            || DuplicateScanner.IsSidecarPath(path);
    }

    internal static string? TryFingerprint(string path)
    {
        try
        {
            if (!PhysicalFileIdentity.TryRead(path, out var identity) || identity.IsReparsePoint || identity.LinkCount != 1)
            {
                return null;
            }

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = file.Length;
            if (length > MaxBytes)
            {
                return null;
            }

            // Read only the observed length, even if a writer grows the file on a platform that
            // does not enforce the Windows share mode.
            var bytes = new byte[(int)length];
            file.ReadExactly(bytes);
            if (file.Length != length || !PhysicalFileIdentity.TryRead(path, out var current)
                || !current.Equals(identity) || current.LinkCount != 1 || current.IsReparsePoint)
            {
                return null;
            }

            return string.Create(CultureInfo.InvariantCulture, $"{identity.Volume}:{identity.FileId}:{Convert.ToHexString(SHA256.HashData(bytes))}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
