using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.MediaDash.Fixers;

// Jellyfin can return a malformed path read from a library .mblink file (#81). Keep the
// library's identity/scope but ignore unusable roots. Never change Jellyfin's objects.
internal static class LibraryLocations
{
    private static readonly ConditionalWeakTable<ILibraryManager, WarningState> WarningStates = new();

    internal static List<VirtualFolderInfo> Folders(ILibraryManager? manager)
    {
        if (manager?.GetVirtualFolders() is not { } folders)
        {
            return [];
        }

        var clean = new List<VirtualFolderInfo>(folders.Count);
        HashSet<string>? affected = null;
        foreach (var folder in folders)
        {
            if (folder is null)
            {
                continue;
            }

            if (folder.Locations is { } locations && locations.All(IsUsable))
            {
                clean.Add(folder);
                continue;
            }

            clean.Add(new VirtualFolderInfo
            {
                Name = folder.Name,
                ItemId = folder.ItemId,
                PrimaryImageItemId = folder.PrimaryImageItemId,
                CollectionType = folder.CollectionType,
                LibraryOptions = folder.LibraryOptions,
                Locations = (folder.Locations ?? []).Where(IsUsable).ToArray()
            });
            if (folder.Locations is { Length: > 0 })
            {
                (affected ??= new HashSet<string>(StringComparer.Ordinal)).Add(folder.Name ?? "(Unnamed library)");
            }
        }

        if (affected is not null)
        {
            // One warning shared by scan, fixes and the polled Overview. Do not echo paths or
            // hidden bytes into the warning (users may copy it into a public issue).
            var state = WarningStates.GetValue(manager, static _ => new WarningState());
            if (state.ShouldReport())
            {
                var names = string.Join(", ", affected.OrderBy(name => name, StringComparer.Ordinal).Take(5));
                var more = affected.Count > 5 ? ", and other libraries" : string.Empty;
                Api.Diagnostics.Record(
                    "Library.InvalidFolderPath",
                    "MediaDash skipped one or more invalid folder locations in: " + names + more
                    + ". Check these libraries in Jellyfin Dashboard > Libraries. Other locations are still included.");
            }
        }

        return clean;
    }

    internal static IEnumerable<string> Paths(ILibraryManager? manager) =>
        Folders(manager).SelectMany(folder => folder.Locations);

    private static bool IsUsable(string? location)
    {
        if (string.IsNullOrWhiteSpace(location) || !Path.IsPathFullyQualified(location))
        {
            return false;
        }

        try
        {
            _ = Path.GetFullPath(location);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private sealed class WarningState
    {
        private long _lastWarningTicks;

        internal bool ShouldReport()
        {
            var now = DateTime.UtcNow.Ticks;
            var last = Interlocked.Read(ref _lastWarningTicks);
            return now - last >= TimeSpan.TicksPerHour
                && Interlocked.CompareExchange(ref _lastWarningTicks, now, last) == last;
        }
    }
}
