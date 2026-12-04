using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.MediaDash.Scanners;

/// <summary>Read-only view of mount boundaries in Jellyfin's own Linux mount namespace.</summary>
internal static class LinuxMountBoundaries
{
    internal static HashSet<string>? ReadCurrent()
        => OperatingSystem.IsLinux() ? Read(() => File.ReadLines("/proc/self/mountinfo")) : new(StringComparer.Ordinal);

    internal static HashSet<string>? Read(Func<IEnumerable<string>> readLines)
    {
        try
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in readLines())
            {
                // mountinfo: ID parent major:minor root mountpoint options [optional...] - fstype source super-options
                var fields = line.Split(' ');
                var separator = Array.IndexOf(fields, "-");
                if (separator < 6 || fields.Length != separator + 4 || !TryDecodePath(fields[4], out var path))
                {
                    return null;
                }

                paths.Add(path);
            }

            // A real process mount namespace always includes the mount containing its root.
            return paths.Contains("/") ? paths : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool BlocksRecursiveAction(string directory, HashSet<string>? mounts, bool includeDirectoryMount = false)
    {
        if (mounts is null || !IsCanonicalAbsolutePath(directory))
        {
            return true;
        }

        var prefix = directory == "/" ? directory : directory + "/";
        return (includeDirectoryMount && mounts.Contains(directory))
            || mounts.Any(path => path != directory && path.StartsWith(prefix, StringComparison.Ordinal));
    }

    internal static bool BlocksOwnedDirectoryAction(string directory, string ownerRoot)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var owner = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ownerRoot));
        return BlocksOwnedDirectoryAction(target, owner, ReadCurrent());
    }

    internal static bool BlocksOwnedDirectoryAction(string target, string owner, HashSet<string>? mounts)
    {
        if (mounts is null || !IsCanonicalAbsolutePath(owner)
            || target == owner || !target.StartsWith(owner == "/" ? owner : owner + "/", StringComparison.Ordinal)
            || BlocksRecursiveAction(target, mounts))
        {
            return true;
        }

        // The configured owner may itself be a NAS mount. A mounted batch, or a mount
        // anywhere between owner and target, is a separate topology and is not owned.
        for (var length = target.Length; length > owner.Length; length = target.LastIndexOf('/', length - 1))
        {
            if (mounts.Contains(target[..length]))
            {
                return true;
            }
        }

        return false;
    }

    internal static void RequireOwnedDirectoryAction(string directory, string ownerRoot)
    {
        if (BlocksOwnedDirectoryAction(directory, ownerRoot))
        {
            throw new IOException("MediaDash could not verify that the managed folder stays on one mounted filesystem. No recursive deletion was attempted.");
        }
    }

    private static bool TryDecodePath(string encoded, out string path)
    {
        var builder = new StringBuilder(encoded.Length);
        for (var i = 0; i < encoded.Length; i++)
        {
            if (encoded[i] != '\\')
            {
                builder.Append(encoded[i]);
                continue;
            }

            if (i + 3 >= encoded.Length)
            {
                path = string.Empty;
                return false;
            }

            var decoded = encoded.AsSpan(i + 1, 3) switch
            {
                "040" => ' ',
                "011" => '\t',
                "012" => '\n',
                "134" => '\\',
                _ => '\0'
            };
            if (decoded == '\0')
            {
                path = string.Empty;
                return false;
            }

            builder.Append(decoded);
            i += 3;
        }

        path = builder.ToString();
        return IsCanonicalAbsolutePath(path);
    }

    private static bool IsCanonicalAbsolutePath(string path)
        => path == "/" || (path.StartsWith('/') && !path.EndsWith('/') && !path.Contains('\0', StringComparison.Ordinal)
            && path[1..].Split('/').All(segment => segment.Length > 0 && segment is not "." and not ".."));
}
