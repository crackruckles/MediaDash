using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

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

    // Do not conflate "not library content" with "safe to lose when moving an ancestor".
    private static readonly HashSet<string> RegenerableFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "@eaDir", "eaDir", ".@__thumb", ".AppleDouble", ".Spotlight-V100", ".fseventsd",
    };

    private static readonly HashSet<string> RegenerableFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Thumbs.db", "desktop.ini", ".DS_Store",
    };

    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "#recycle", "#snapshot", "@Recycle", "@Recently-Snapshot", "$RECYCLE.BIN",
        "System Volume Information", "lost+found", ".zfs", ".snapshot", ".TemporaryItems", ".Trashes",
    };

    /// <summary>Gets the Jellyfin ignore-pattern names this filter mirrors.</summary>
    internal static IReadOnlyCollection<string> MirroredNames { get; } = [.. RegenerableFolders, .. RegenerableFiles, .. ProtectedNames];

    /// <summary>
    /// True for an entry Jellyfin never indexes: a known NAS/OS name or any hidden (dot-prefixed)
    /// name. Such entries are never walked into or reported.
    /// </summary>
    /// <param name="name">A single file or folder name.</param>
    /// <returns>True when the entry must never be reported.</returns>
    internal static bool IsSystemName(string? name)
        => !string.IsNullOrEmpty(name) && (name[0] == '.' || IsDisposableName(name) || IsProtectedName(name));

    /// <summary>Whether a name refers to regenerated housekeeping, not user recovery data.</summary>
    /// <param name="name">Single filesystem entry name.</param>
    /// <returns>Whether this name can denote regenerable data.</returns>
    internal static bool IsDisposableName(string? name)
        => !string.IsNullOrEmpty(name)
            && (RegenerableFolders.Contains(name)
                || RegenerableFiles.Contains(name)
                || name.StartsWith("._", StringComparison.Ordinal));

    /// <summary>Whether a name belongs to a NAS or OS subtree that can contain user data.</summary>
    /// <param name="name">Single filesystem entry name.</param>
    /// <returns>Whether the name identifies a protected system entry.</returns>
    internal static bool IsProtectedName(string? name)
        => !string.IsNullOrEmpty(name)
            && (ProtectedNames.Contains(name) || name.StartsWith(".Trash-", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether an entry must veto moving or disposing of its containing folder.</summary>
    /// <param name="entry">Entry being evaluated.</param>
    /// <param name="preserveIgnore">Whether an explicit Jellyfin marker is preserved with the file group.</param>
    /// <returns>Whether this entry blocks a whole-directory action.</returns>
    internal static bool IsProtectedEntry(FileSystemInfo entry, bool preserveIgnore = false)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return true;
        }

        return (IsSystemName(entry.Name) || (entry.Attributes & FileAttributes.Hidden) != 0) && !IsRegenerableEntry(entry)
            && !(preserveIgnore && entry is FileInfo && string.Equals(entry.Name, DotIgnoreFileName, StringComparison.Ordinal));
    }

    private static bool IsRegenerableEntry(FileSystemInfo entry)
        => entry is DirectoryInfo
            ? RegenerableFolders.Contains(entry.Name)
            : RegenerableFiles.Contains(entry.Name) || entry.Name.StartsWith("._", StringComparison.Ordinal);

    /// <summary>
    /// Walks ordinary library entries without descending into system directories, links or .ignore
    /// scopes. Destructive inspection also yields those protected boundaries, never their contents.
    /// </summary>
    /// <param name="root">Directory to walk.</param>
    /// <param name="destructiveInspection">Whether to return protected boundary entries.</param>
    /// <param name="ignoreInaccessible">Whether inaccessible entries may be skipped.</param>
    /// <param name="preserveIgnore">Whether the explicit Jellyfin exclusion marker can travel intact.</param>
    /// <param name="includeUnknownHidden">Whether to check unknown dot names for suspicious files.</param>
    /// <param name="takeEntry">Optional bounded inspection budget, including pruned entries.</param>
    /// <param name="excludeRecovery">Optional boundary check for plugin recovery locations.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>Entries that are visible for this walk.</returns>
    internal static IEnumerable<FileSystemInfo> EnumerateEntries(string root, bool destructiveInspection, bool ignoreInaccessible = false, bool preserveIgnore = false, bool includeUnknownHidden = false, Func<bool>? takeEntry = null, Func<string, bool>? excludeRecovery = null, CancellationToken cancellationToken = default)
    {
        var pending = new Stack<(DirectoryInfo Directory, bool InRegenerable)>();
        var start = new DirectoryInfo(root);
        if (excludeRecovery?.Invoke(start.FullName) == true)
        {
            yield break;
        }

        var mounts = LinuxMountBoundaries.ReadCurrent();
        if (destructiveInspection && OperatingSystem.IsLinux()
            && LinuxMountBoundaries.BlocksRecursiveAction(Path.TrimEndingDirectorySeparator(start.FullName), mounts, includeDirectoryMount: true))
        {
            // Includes ordinary-named directory and file mounts, including bind mounts from
            // the same device. Do not touch any child of an unverified recursive target.
            throw new IOException("Cannot safely inspect this folder recursively: a Linux mount is present or could not be ruled out.");
        }

        if ((start.Attributes & FileAttributes.ReparsePoint) != 0 || (!preserveIgnore && !includeUnknownHidden && HasDotIgnore(root)))
        {
            if (destructiveInspection)
            {
                yield return start;
            }

            yield break;
        }

        pending.Push((start, false));
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = ignoreInaccessible };
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in current.Directory.EnumerateFileSystemInfos("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (takeEntry is not null && !takeEntry())
                {
                    throw new IOException("Folder inspection budget reached.");
                }

                if (excludeRecovery?.Invoke(entry.FullName) == true)
                {
                    continue;
                }

                if (mounts?.Contains(entry.FullName) == true)
                {
                    // A separately configured library may scan this as its own root, but a
                    // parent library must not implicitly cross the mount.
                    continue;
                }

                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (destructiveInspection)
                    {
                        yield return entry;
                    }

                    continue;
                }

                if (IsRegenerableEntry(entry))
                {
                    // The cache itself is ignored, but a nested recovery boundary still matters
                    // before the enclosing directory is removed. Inspect names only.
                    if (destructiveInspection && entry is DirectoryInfo cache)
                    {
                        pending.Push((cache, true));
                    }

                    continue;
                }

                var excluded = includeUnknownHidden
                    ? IsProtectedName(entry.Name) || IsDisposableName(entry.Name)
                    : IsProtectedEntry(entry, preserveIgnore) || (!preserveIgnore && entry is DirectoryInfo && HasDotIgnore(entry.FullName));
                if (excluded)
                {
                    if (destructiveInspection)
                    {
                        yield return entry;
                    }

                    continue;
                }

                if (!current.InRegenerable)
                {
                    yield return entry;
                }

                if (entry is DirectoryInfo child)
                {
                    pending.Push((child, current.InRegenerable));
                }
            }
        }
    }

    // Null means the full tree could not be proven safe.
    internal static bool? HasProtectedEntriesForApproval(string directory, Func<bool> takeEntry, CancellationToken cancellationToken)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return null;
            }

            Fixers.MediaMoveSnapshot.ValidateAncestors(directory);
            if (EnumerateEntries(directory, destructiveInspection: true, takeEntry: takeEntry, cancellationToken: cancellationToken)
                .Any(entry => IsProtectedEntry(entry) || (entry is DirectoryInfo && HasDotIgnore(entry.FullName))))
            {
                return true;
            }

            return OperatingSystem.IsLinux() && LinuxMountBoundaries.BlocksRecursiveAction(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                LinuxMountBoundaries.ReadCurrent(),
                includeDirectoryMount: true)
                ? null
                : false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Fails closed on protected content or failed inspection.</summary>
    /// <param name="directory">Directory to inspect.</param>
    /// <param name="cancellationToken">Cancels the inspection.</param>
    /// <returns>Whether a complete directory action is unsafe.</returns>
    internal static bool ContainsProtectedEntries(string directory, CancellationToken cancellationToken = default)
        => ContainsProtectedEntries(directory, false, cancellationToken);

    /// <summary>Fails closed if a directory contains a protected path or could not be inspected.</summary>
    /// <param name="directory">Directory to inspect.</param>
    /// <param name="preserveIgnore">Whether to permit a Jellyfin exclusion marker.</param>
    /// <param name="cancellationToken">Cancels the inspection.</param>
    /// <returns>Whether a complete directory action is unsafe.</returns>
    internal static bool ContainsProtectedEntries(string directory, bool preserveIgnore, CancellationToken cancellationToken = default)
    {
        try
        {
            return EnumerateEntries(directory, true, false, preserveIgnore, false, cancellationToken: cancellationToken)
                .Any(entry => IsProtectedEntry(entry, preserveIgnore) || (!preserveIgnore && entry is DirectoryInfo && HasDotIgnore(entry.FullName)))
                || (OperatingSystem.IsLinux() && LinuxMountBoundaries.BlocksRecursiveAction(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                    LinuxMountBoundaries.ReadCurrent(),
                    includeDirectoryMount: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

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
        => IsInsideSystemEntry(path, InnermostRoot(path, roots));

    /// <summary>Matches documented NAS/OS names only. Unknown dot paths cannot be silently purged.</summary>
    /// <param name="path">Path to check.</param>
    /// <param name="roots">Library roots.</param>
    /// <returns>Whether there is a known housekeeping segment below the configured root.</returns>
    internal static bool IsInsideKnownSystemEntry(string path, IEnumerable<string> roots)
        => Segments(path, InnermostRoot(path, roots)).Any(name => IsDisposableName(name) || IsProtectedName(name));

    private static string? InnermostRoot(string path, IEnumerable<string> roots)
        => roots.Where(root => !string.IsNullOrWhiteSpace(root) && Fixers.LibraryGuard.IsUnder(path, root))
            .OrderByDescending(root => root.Length)
            .FirstOrDefault();

    /// <summary>True when the folder carries Jellyfin's <c>.ignore</c> exclusion marker.</summary>
    /// <param name="folder">Folder to check.</param>
    /// <returns>True when Jellyfin skips the folder.</returns>
    internal static bool HasDotIgnore(string folder)
    {
        try
        {
            // Files API callers validate containment/link boundaries before invoking this read-only inspection.
#pragma warning disable CA3003
            return File.Exists(Path.Combine(folder, DotIgnoreFileName));
#pragma warning restore CA3003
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
