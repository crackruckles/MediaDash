using System;
using System.IO;
using Jellyfin.Plugin.MediaDash.Api;
using Jellyfin.Plugin.MediaDash.Fixers;

namespace Jellyfin.Plugin.MediaDash.Data;

/// <summary>
/// Keeps recoverable MediaDash state out of generic cache-exclusion rules and reports unsafe DB storage.
/// </summary>
internal static class DurableBackupStorage
{
    private const string MarkerName = "CACHEDIR.TAG";

    internal enum MarkerMigration
    {
        Absent,
        RemovedLegacy,
        UnknownPreserved
    }

    internal enum StorageRisk
    {
        NoneDetected,
        Remote,
        Volatile
    }

    // All previous MediaDash writers emitted precisely this UTF-8/no-BOM/LF payload. The shared
    // CACHEDIR.TAG signature alone does not establish ownership.
    private static ReadOnlySpan<byte> LegacyMarker =>
        "Signature: 8a477f597d28d172789f06886806bc55\n# This file is a cache directory tag created by MediaDash.\n# For information about cache directory tags see https://bford.info/cachedir/\n"u8;

    /// <summary>Removes only the obsolete MediaDash-authored marker, without following a linked marker.</summary>
    /// <param name="dataDirectory">Absolute application data directory.</param>
    /// <returns>Whether a marker was absent, safely removed, or preserved.</returns>
    internal static MarkerMigration MigrateMarker(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, MarkerName);
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return MarkerMigration.Absent;
        }

        var expected = LegacyMarker;
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
            || LibraryGuard.HasReparsePointAncestor(Path.GetFullPath(path))
            || new FileInfo(path).Length != expected.Length)
        {
            return MarkerMigration.UnknownPreserved;
        }

        // Bound the read. The tag is not a media file and is never moved into the recycle bin.
        Span<byte> payload = stackalloc byte[expected.Length];
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (input.Length != expected.Length || input.ReadAtLeast(payload, payload.Length, false) != payload.Length
                || !payload.SequenceEqual(expected) || input.ReadByte() != -1)
            {
                return MarkerMigration.UnknownPreserved;
            }
        }

        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
        {
            return MarkerMigration.UnknownPreserved;
        }

        File.Delete(path);
        return MarkerMigration.RemovedLegacy;
    }

    /// <summary>Reports a backup warning without moving the SQLite database or making startup depend on the check.</summary>
    /// <param name="dataDirectory">Absolute application data directory.</param>
    internal static void Check(string dataDirectory)
    {
        try
        {
            if (MigrateMarker(dataDirectory) == MarkerMigration.UnknownPreserved)
            {
                Diagnostics.Record("MediaDashDb.BackupExclusion", "MediaDash left an unrecognized CACHEDIR.TAG in its data folder. Cache-excluding backup jobs may skip the database, recovery registry and default recycle bins. Explicitly include the MediaDash data folder and every recycle location in your backups.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Keep the original marker if the storage is read-only or cannot be safely inspected.
            Diagnostics.Record("MediaDashDb.BackupExclusion", "MediaDash could not inspect or remove its old cache exclusion marker. Explicitly include its data folder and all recycle locations in your backup, and check the permissions of the Jellyfin account.");
        }

        try
        {
            var risk = Classify(dataDirectory);
            if (risk is StorageRisk.Remote)
            {
                Diagnostics.Record("MediaDashDb.RemoteStorage", "The MediaDash database directory appears to be on a network filesystem. SQLite WAL requires suitable local filesystem locking and shared memory. Keep Jellyfin application data on a persistent local volume; media and recycle locations can remain on the NAS. MediaDash did not move your data.");
            }
            else if (risk is StorageRisk.Volatile)
            {
                Diagnostics.Record("MediaDashDb.VolatileStorage", "The MediaDash database directory appears to be on temporary storage. Recovery history and protection rules can disappear on restart. Give Jellyfin a dedicated persistent local data volume and back it up. MediaDash did not move your data.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Unsupported filesystems or path probes are not proof of unsafe storage.
        }
    }

    private static StorageRisk Classify(string path)
    {
        if (OperatingSystem.IsWindows()
            && (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                || (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal))))
        {
            return StorageRisk.Remote;
        }

        var drive = new DriveInfo(path);
        return Classify(drive.DriveType, drive.DriveFormat);
    }

    internal static StorageRisk Classify(DriveType type, string? format)
    {
        if (type == DriveType.Network)
        {
            return StorageRisk.Remote;
        }

        if (type == DriveType.Ram)
        {
            return StorageRisk.Volatile;
        }

        return format?.ToLowerInvariant() switch
        {
            "nfs" or "nfs4" or "cifs" or "smb" or "smb2" or "smb3" or "smbfs" or "fuse.sshfs" or "sshfs" or "afpfs" or "9p" or "fuse.rclone" => StorageRisk.Remote,
            "tmpfs" or "ramfs" => StorageRisk.Volatile,
            _ => StorageRisk.NoneDetected
        };
    }
}
