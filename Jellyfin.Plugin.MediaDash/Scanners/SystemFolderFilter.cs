using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Jellyfin.Plugin.MediaDash.Scanners;

/// <summary>
/// NAS and operating-system housekeeping entries that Jellyfin itself ignores (issue #102). They are
/// never library content, so MediaDash must never report them as debris, and the regenerated ones must
/// not keep an otherwise empty folder alive. Mirrors the NAS/OS part of Jellyfin's built-in ignore
/// patterns plus its hidden-file rule; Jellyfin entries ignored for other reasons (<c>metadata</c>,
/// <c>extrafanart</c>, <c>extrathumbs</c>, <c>*.trickplay</c>) keep their existing handling.
/// </summary>
internal static class SystemFolderFilter
{
    /// <summary>The file Jellyfin honours to exclude a folder from its library scan.</summary>
    internal const string DotIgnoreFileName = ".ignore";

    /// <summary>
    /// Housekeeping created and recreated by a NAS or operating system. Never reported, and never
    /// counted as content when deciding whether a folder still holds anything.
    /// </summary>
    private static readonly HashSet<string> DisposableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Synology
        "@eaDir",
        "eaDir",
        "#recycle",
        "#snapshot",

        // QNAP
        "@Recycle",
        "@Recently-Snapshot",
        ".@__thumb",

        // Windows
        "$RECYCLE.BIN",
        "System Volume Information",
        "Thumbs.db",
        "desktop.ini",

        // Linux, ZFS, NetApp
        "lost+found",
        ".zfs",
        ".snapshot",

        // macOS
        ".DS_Store",
        ".AppleDouble",
        ".Spotlight-V100",
        ".fseventsd",
        ".TemporaryItems",
        ".Trashes",
    };

    /// <summary>Gets the Jellyfin ignore-pattern names this filter mirrors (documented for the drift test).</summary>
    internal static IReadOnlyCollection<string> MirroredNames => DisposableNames;

    /// <summary>
    /// True for an entry Jellyfin never indexes: a known NAS/OS name or any hidden (dot-prefixed)
    /// name. Such entries are never walked into or reported.
    /// </summary>
    /// <param name="name">A single file or folder name.</param>
    /// <returns>True when the entry must never be reported.</returns>
    internal static bool IsSystemName(string? name)
        => !string.IsNullOrEmpty(name) && (name[0] == '.' || DisposableNames.Contains(name));

    /// <summary>
    /// True for regenerated housekeeping (the known NAS/OS names, AppleDouble <c>._*</c> files and
    /// <c>.Trash-*</c> folders) that must not count as content. Other hidden entries are still never
    /// reported, but where unknown files keep a folder for review (grouped leftovers) they still count.
    /// </summary>
    /// <param name="name">A single file or folder name.</param>
    /// <returns>True when the entry is disposable housekeeping.</returns>
    internal static bool IsDisposableName(string? name)
        => !string.IsNullOrEmpty(name)
            && (DisposableNames.Contains(name)
                || name.StartsWith("._", StringComparison.Ordinal)
                || name.StartsWith(".Trash-", StringComparison.Ordinal));

    /// <summary>True when any segment of <paramref name="path"/> below <paramref name="root"/> is a system name.</summary>
    /// <param name="path">File or folder path.</param>
    /// <param name="root">Folder the check starts below; null checks the whole path.</param>
    /// <returns>True when the path is, or is inside, a system entry.</returns>
    internal static bool IsInsideSystemEntry(string path, string? root = null) => Segments(path, root).Any(IsSystemName);

    /// <summary>True when any segment of <paramref name="path"/> below <paramref name="root"/> is disposable housekeeping.</summary>
    /// <param name="path">File or folder path.</param>
    /// <param name="root">Folder the check starts below; null checks the whole path.</param>
    /// <returns>True when the path is, or is inside, disposable housekeeping.</returns>
    internal static bool IsInsideDisposableEntry(string path, string? root = null) => Segments(path, root).Any(IsDisposableName);

    /// <summary>
    /// True when <paramref name="path"/> is a system entry, or sits inside one, below whichever of
    /// <paramref name="roots"/> contains it (the deepest one). Paths outside every root are checked whole.
    /// </summary>
    /// <param name="path">File or folder path.</param>
    /// <param name="roots">Library roots.</param>
    /// <returns>True when the path must never be acted on as library content.</returns>
    internal static bool IsInsideSystemEntry(string path, IEnumerable<string> roots)
    {
        var root = roots
            .Where(r => !string.IsNullOrWhiteSpace(r) && Fixers.LibraryGuard.IsUnder(path, r))
            .OrderByDescending(r => r.Length)
            .FirstOrDefault();
        return IsInsideSystemEntry(path, root);
    }

    /// <summary>True when the folder carries Jellyfin's <c>.ignore</c> exclusion marker.</summary>
    /// <param name="folder">Folder to check.</param>
    /// <returns>True when Jellyfin skips the folder.</returns>
    internal static bool HasDotIgnore(string folder)
    {
        try
        {
            return File.Exists(Path.Combine(folder, DotIgnoreFileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the file or folder, or any folder between it and <paramref name="root"/>, carries a
    /// <c>.ignore</c> marker. <paramref name="cache"/> remembers folder answers within one pass.
    /// </summary>
    /// <param name="path">File or folder path.</param>
    /// <param name="root">Library root (never itself checked).</param>
    /// <param name="cache">Per-pass folder cache.</param>
    /// <returns>True when Jellyfin excludes the path.</returns>
    internal static bool IsUnderDotIgnore(string path, string root, Dictionary<string, bool> cache)
    {
        var stop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var dir = Directory.Exists(path) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : Path.GetDirectoryName(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (!string.IsNullOrEmpty(dir) && !string.Equals(dir, stop, comparison) && Fixers.LibraryGuard.IsUnder(dir, stop))
        {
            if (!cache.TryGetValue(dir, out var ignored))
            {
                ignored = HasDotIgnore(dir);
                cache[dir] = ignored;
            }

            if (ignored)
            {
                return true;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return false;
    }

    private static string[] Segments(string path, string? root)
    {
        if (string.IsNullOrEmpty(path))
        {
            return [];
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var relative = full;
        if (!string.IsNullOrWhiteSpace(root))
        {
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (Fixers.LibraryGuard.IsUnder(full, rootFull))
            {
                relative = Path.GetRelativePath(rootFull, full);
                if (relative == ".")
                {
                    return [];
                }
            }
        }
        else
        {
            var pathRoot = Path.GetPathRoot(full) ?? string.Empty;
            relative = full[pathRoot.Length..];
        }

        return relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
    }
}
