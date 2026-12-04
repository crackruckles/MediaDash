using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Fixers;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.MediaDash.ScheduledTasks;

/// <summary>
/// Read-only, bounded checks for the filesystem seen by this Jellyfin process. Path existence,
/// filesystem free space and a successful read are never treated as proof of write capability.
/// </summary>
internal static class LibraryMountContinuity
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly ConcurrentDictionary<string, Lazy<Task<Observation>>> Pending = new(PathComparer);
    private static readonly ConcurrentDictionary<string, Observation> SessionRoots = new(PathComparer);
    private static readonly ConcurrentDictionary<string, byte> RejectedRoots = new(PathComparer);
    private static readonly SemaphoreSlim ProbeSlots = new(16);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly object LedgerGate = new();

    internal enum StorageState
    {
        Unavailable,
        Missing,
        Unverified,
        ReadOnly,
        Ready
    }

    internal static string NormalizeRoot(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static async Task<Observation> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return new(StorageState.Unverified);
        }

        var key = NormalizeRoot(path);
        var lazy = Pending.GetOrAdd(key, static path => new Lazy<Task<Observation>>(
            () => Task.Run(() =>
            {
                if (!ProbeSlots.Wait(0))
                {
                    return new Observation(StorageState.Unverified);
                }

                try
                {
                    return ProbeCore(path);
                }
                finally
                {
                    ProbeSlots.Release();
                }
            })));
        var pending = lazy.Value;
        _ = pending.ContinueWith(
            _ => Pending.TryRemove(new System.Collections.Generic.KeyValuePair<string, Lazy<Task<Observation>>>(key, lazy)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            return await pending.WaitAsync(ProbeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new(StorageState.Unavailable);
        }
    }

    // Capture only from scan, never from a permission/status GET or a queued mutation. The durable
    // ledger lives with MediaDash's recovery state; no media, mount or NAS is written by this probe.
    internal static bool ObserveScanRoot(string root, Observation observation, out string? reason)
    {
        root = NormalizeRoot(root);
        reason = null;
        if (!observation.HasIdentity || !observation.Directory)
        {
            reason = observation.State is StorageState.Unavailable or StorageState.Missing
                ? "the folder is missing, unreadable or did not respond"
                : "Jellyfin could not verify the folder's backing storage";
            return false;
        }

        if (RejectedRoots.ContainsKey(root))
        {
            reason = "the backing storage changed during this Jellyfin session";
            return false;
        }

        lock (LedgerGate)
        {
            if (SessionRoots.TryGetValue(root, out var initial) && !SameObservation(initial, observation))
            {
                RejectedRoots.TryAdd(root, 0);
                reason = "the backing storage changed during this Jellyfin session";
                return false;
            }

            var stored = ReadPin(root);
            if (stored is not null && !string.Equals(stored, observation.DurableId, StringComparison.Ordinal))
            {
                RejectedRoots.TryAdd(root, 0);
                reason = "the backing storage does not match the previously scanned library";
                return false;
            }

            if (stored is null && !StoreFirstPin(root, observation.DurableId))
            {
                reason = "MediaDash could not save a durable storage identity";
                return false;
            }

            SessionRoots[root] = observation;
        }

        return true;
    }

    internal static void RejectChangedRoot(string root) => RejectedRoots.TryAdd(NormalizeRoot(root), 0);

    internal static bool SameObservation(Observation first, Observation current)
        => first.HasIdentity && current.HasIdentity
           && first.Directory == current.Directory
           && string.Equals(first.MountId, current.MountId, StringComparison.Ordinal)
           && string.Equals(first.MountDescriptor, current.MountDescriptor, StringComparison.Ordinal)
           && string.Equals(first.FileId, current.FileId, StringComparison.Ordinal);

    internal static string? EvaluateWrite(Observation root, Observation destination, string? durablePin, Observation? sessionPin, bool rejected, bool requirePriorScan = true)
    {
        if (rejected || (sessionPin is { } initial && !SameObservation(initial, root))
            || (durablePin is not null && root.HasIdentity && !string.Equals(durablePin, root.DurableId, StringComparison.Ordinal)))
        {
            return "The library's backing storage changed. The write was refused; reconnect the original storage, restart Jellyfin if it was remounted, and review a fresh scan.";
        }

        if (root.State == StorageState.ReadOnly || destination.State == StorageState.ReadOnly)
        {
            return "Jellyfin sees this storage as read-only. Scanning is allowed; writing was refused.";
        }

        if (!root.HasIdentity || !root.Directory || !destination.HasIdentity)
        {
            return "Jellyfin could not verify the library and destination storage. The write was refused.";
        }

        if ((requirePriorScan || root.Remote || destination.Remote) && durablePin is null && sessionPin is null)
        {
            return "Run a scan against this library before writing. MediaDash has no previously verified storage identity.";
        }

        if (!string.Equals(root.MountId, destination.MountId, StringComparison.Ordinal)
            || !string.Equals(root.MountDescriptor, destination.MountDescriptor, StringComparison.Ordinal))
        {
            return "This path uses a different mount from its configured library root. Add the mount as its own library location before writing.";
        }

        return null;
    }

    internal static bool IsLocalSidecarOnPinnedRoot(string path, System.Collections.Generic.IReadOnlyList<string> allowedRoots, CancellationToken cancellationToken)
    {
        var root = FindMatchingRoot(path, allowedRoots);
        return root is not null
            && SessionRoots.TryGetValue(root, out var pin)
            && !pin.Remote
            && !cancellationToken.IsCancellationRequested
            && VerifyPathAsync(path, allowedRoots, cancellationToken).GetAwaiter().GetResult() is null;
    }

    internal static async Task<string?> VerifyPathAsync(string path, System.Collections.Generic.IReadOnlyList<string> allowedRoots, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            return "The library path could not be verified.";
        }

        path = NormalizeRoot(path);
        var root = FindMatchingRoot(path, allowedRoots);
        if (root is null)
        {
            return "The path is not inside an enabled library.";
        }

        var before = await ProbeAsync(root, cancellationToken).ConfigureAwait(false);
        var destination = PathComparer.Equals(root, path) ? before : await ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        // Rename/creation previews can name a non-existing output; check the closest existing
        // parent, never moving above the configured library or after an explicit read-only result.
        for (var parent = Path.GetDirectoryName(path);
             destination.State == StorageState.Missing && !string.IsNullOrEmpty(parent)
                && (PathComparer.Equals(root, parent) || LibraryGuard.IsUnder(parent, root));
             parent = Path.GetDirectoryName(parent))
        {
            destination = PathComparer.Equals(root, parent) ? before : await ProbeAsync(parent, cancellationToken).ConfigureAwait(false);
        }

        var after = await ProbeAsync(root, cancellationToken).ConfigureAwait(false);
        if (!SameObservation(before, after))
        {
            if (before.HasIdentity && after.HasIdentity)
            {
                RejectChangedRoot(root);
            }

            return "Jellyfin could not establish continuous access to the same library storage. The write was refused.";
        }

        var currentPin = SessionRoots.TryGetValue(root, out var observed) ? observed : (Observation?)null;
        return EvaluateWrite(after, destination, ReadPin(root), currentPin, RejectedRoots.ContainsKey(root), requirePriorScan: MediaDashDb.DataDirectory is not null);
    }

    internal static string? FindMatchingRoot(string? path, System.Collections.Generic.IReadOnlyList<string> allowedRoots)
        => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ? null
            : allowedRoots.Select(NormalizeRoot)
                .Where(candidate => PathComparer.Equals(candidate, NormalizeRoot(path)) || LibraryGuard.IsUnder(path, candidate))
                .OrderByDescending(candidate => candidate.Length)
                .FirstOrDefault();

    internal static bool HasKnownRoot(string root)
        => SessionRoots.ContainsKey(NormalizeRoot(root)) || ReadPin(NormalizeRoot(root)) is not null;

    internal static bool IsOnSameMount(Observation root, Observation path)
        => root.HasIdentity && path.HasIdentity
            && string.Equals(root.MountId, path.MountId, StringComparison.Ordinal)
            && string.Equals(root.MountDescriptor, path.MountDescriptor, StringComparison.Ordinal);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string? PinPath(string root)
    {
        var directory = MediaDashDb.DataDirectory;
        if (directory is null)
        {
            return null;
        }

        var key = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        return Path.Combine(directory, "library-storage-identity", Hash(key));
    }

    private static string? ReadPin(string root)
    {
        var path = PinPath(root);
        if (path is null)
        {
            return null;
        }

        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty; // Not missing; treat unreadable or corrupt identity as mismatch.
        }
    }

    private static bool StoreFirstPin(string root, string identity)
    {
        var path = PinPath(root);
        if (path is null)
        {
            // Tests or host initialisation without application paths: session-only verification.
            return true;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            file.Write(Encoding.ASCII.GetBytes(identity));
            file.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Equals(ReadPin(root), identity, StringComparison.Ordinal);
        }
    }

    private static Observation ProbeCore(string path)
    {
        try
        {
            var observed = OperatingSystem.IsLinux() ? ProbeLinux(path)
                : OperatingSystem.IsWindows() ? ProbeWindows(path) : new Observation(StorageState.Unverified);
            if (observed.HasIdentity && observed.Directory)
            {
                // Stat/attributes are possible without list permission. Verify we can actually
                // read the directory, but an empty directory is a legitimate observation.
                using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
                _ = entries.MoveNext();
            }

            return observed;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(StorageState.Missing);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or EntryPointNotFoundException or DllNotFoundException)
        {
            return new(StorageState.Unverified);
        }
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Statx(int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStatx info);

    private static Observation ProbeLinux(string path)
    {
        const uint required = 0x1u | 0x100u | 0x1000u; // TYPE | INO | MNT_ID
        if (Statx(-100, path, 0x100, required, out var info) != 0) // AT_FDCWD, AT_SYMLINK_NOFOLLOW
        {
            return new(Marshal.GetLastPInvokeError() is 2 or 20 ? StorageState.Missing : StorageState.Unavailable);
        }

        var type = info.Mode & 0xf000;
        if ((info.Mask & required) != required || info.Inode == 0 || type == 0xa000)
        {
            return new(StorageState.Unverified);
        }

        var id = info.MountId.ToString(CultureInfo.InvariantCulture);
        foreach (var line in File.ReadLines("/proc/self/mountinfo"))
        {
            var fields = line.Split(' ');
            if (fields.Length < 10 || !string.Equals(fields[0], id, StringComparison.Ordinal))
            {
                continue;
            }

            var separator = Array.IndexOf(fields, "-");
            if (separator < 6 || separator + 3 >= fields.Length)
            {
                break;
            }

            var fs = fields[separator + 1];
            var remote = fs is "nfs" or "nfs4" or "cifs" or "smb3" or "ceph" or "9p" or "afs" or "davfs" or "gfs2"
                || fs.StartsWith("fuse.", StringComparison.Ordinal);
            var readOnly = fields[5].Split(',').Contains("ro", StringComparer.Ordinal)
                || fields[separator + 3].Split(',').Contains("ro", StringComparer.Ordinal);
            // Mount source can contain an endpoint or other private data. Persist only a hash.
            var descriptor = Hash(string.Join('\n', fs, fields[separator + 2], fields[3], fields[4]));
            // Kernel-assigned SMB/NFS device numbers may change on reconnect/reboot; the
            // source/export descriptor and root inode are the durable identifiers there.
            var fileId = remote
                ? info.Inode.ToString(CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{info.DeviceMajor}:{info.DeviceMinor}:{info.Inode}");
            return new(readOnly ? StorageState.ReadOnly : StorageState.Ready, id, descriptor, fileId, remote, type == 0x4000);
        }

        return new(StorageState.Unverified);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle OpenWindowsPath(string name, uint access, uint share, IntPtr attributes, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadWindowsFileId(SafeFileHandle handle, int infoClass, out WindowsFileId info, uint bufferSize);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadWindowsVolume(SafeFileHandle handle, IntPtr name, uint nameSize, IntPtr serial, IntPtr maximumName, out uint flags, IntPtr fileSystemName, uint fileSystemNameSize);

    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDriveType(string? root);

    private static Observation ProbeWindows(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return new(StorageState.Unverified);
        }

        using var handle = OpenWindowsPath(Path.GetFullPath(path), 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return new(StorageState.Unavailable);
        }

        if (!ReadWindowsFileId(handle, 18, out var identity, 24) || (identity.High == 0 && identity.Low == 0)
            || !ReadWindowsVolume(handle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var volumeFlags, IntPtr.Zero, 0))
        {
            return new(StorageState.Unverified);
        }

        var volume = identity.Volume.ToString("X", CultureInfo.InvariantCulture);
        var mapping = Path.GetPathRoot(path) ?? string.Empty;
        var remote = mapping.StartsWith(@"\\", StringComparison.Ordinal) || GetDriveType(mapping) == 4;
        return new(
            (volumeFlags & 0x80000) != 0 ? StorageState.ReadOnly : StorageState.Ready,
            volume,
            Hash(volume + "\n" + (remote ? mapping.ToUpperInvariant() : string.Empty)),
            string.Create(CultureInfo.InvariantCulture, $"{identity.High:X16}{identity.Low:X16}"),
            remote,
            (attributes & FileAttributes.Directory) != 0);
    }

    internal readonly record struct Observation(StorageState State, string MountId = "", string MountDescriptor = "", string FileId = "", bool Remote = false, bool Directory = false)
    {
        internal bool HasIdentity => State is StorageState.ReadOnly or StorageState.Ready;

        internal string DurableId => Hash(MountDescriptor + "\n" + FileId);
    }

    // Linux statx UAPI: fixed 256-byte structure across Linux ABIs. Only read named stable fields.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)]
        public uint Mask;

        [FieldOffset(28)]
        public ushort Mode;

        [FieldOffset(32)]
        public ulong Inode;

        [FieldOffset(136)]
        public uint DeviceMajor;

        [FieldOffset(140)]
        public uint DeviceMinor;

        [FieldOffset(144)]
        public ulong MountId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileId
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }
}
