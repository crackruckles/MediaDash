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

    private static readonly HashSet<string> ArtworkExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".tbn"
    };

    private static readonly HashSet<string> ArtworkNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "poster", "folder", "backdrop", "banner", "logo", "clearart", "clearlogo",
        "disc", "thumb", "landscape", "characterart", "fanart"
    };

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
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var sameStem = string.Equals(name, stem, StringComparison.OrdinalIgnoreCase);
        if (SubtitleFormats.Extensions.Contains(extension))
        {
            return sameStem || name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(extension, ".nfo", StringComparison.OrdinalIgnoreCase))
        {
            return sameStem || string.Equals(name, "movie", StringComparison.OrdinalIgnoreCase);
        }

        if (!ArtworkExtensions.Contains(extension))
        {
            return false;
        }

        return sameStem || ArtworkNames.Contains(name)
            || (name.StartsWith(stem + "-", StringComparison.OrdinalIgnoreCase)
                && ArtworkNames.Contains(name[(stem.Length + 1)..]));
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
