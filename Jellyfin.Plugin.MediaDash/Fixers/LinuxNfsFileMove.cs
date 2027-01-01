using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.MediaDash.Fixers;

/// <summary>
/// No-clobber regular-file move for Linux NFS mounts that reject RENAME_NOREPLACE.
/// Never uses a plain rename to a caller-visible destination. A durable private
/// hold records any incomplete operation; uncertain outcomes preserve all survivors.
/// </summary>
[SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "Callers authorize both paths; this helper pins verified same-mount directories and creates only exclusive recovery paths.")]
internal static class LinuxNfsFileMove
{
    internal const string HoldPrefix = ".mediadash-nfs-hold-";
    private const string IntentName = ".mediadash-nfs-intent.json";
    private const string PayloadName = "payload";
    private const int Cwd = -100;
    private const int NoFollow = 0x100;
    private const int EmptyPath = 0x1000;
    private const int ForceSync = 0x2000;
    private const int RemoveDir = 0x200;
    private const int CloseOnExec = 0x80000;
    private const int PathOnly = 0x200000;
    private const int NonBlocking = 0x800;
    private const int FollowLink = 0x400;
    private const int WriteOnly = 1;
    private const int Create = 0x40;
    private const int Exclusive = 0x80;
    private const int ExistsError = 17;
    private const int MissingError = 2;
    private const uint RequiredStats = 0x137f; // basic identity, size, mtime and mount ID
    private const ushort RegularType = 0x8000;
    private const ushort DirectoryType = 0x4000;

    [DllImport("libc", EntryPoint = "statx", CharSet = CharSet.Ansi, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int StatAt(int directory, string path, int flags, uint mask, out Stat stat);

    [DllImport("libc", EntryPoint = "openat", CharSet = CharSet.Ansi, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int OpenAt(int directory, string path, int flags, uint mode);

    [DllImport("libc", EntryPoint = "mkdirat", CharSet = CharSet.Ansi, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MkDirAt(int directory, string path, uint mode);

    [DllImport("libc", EntryPoint = "renameat", CharSet = CharSet.Ansi, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int RenameAt(int sourceDirectory, string source, int targetDirectory, string target);

    [DllImport("libc", EntryPoint = "linkat", CharSet = CharSet.Ansi, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int LinkAt(int sourceDirectory, string source, int targetDirectory, string target, int flags);

    [DllImport("libc", EntryPoint = "unlinkat", CharSet = CharSet.Ansi, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int UnlinkAt(int directory, string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Sync(int descriptor);

    [DllImport("libc", EntryPoint = "geteuid")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern uint EffectiveUser();

    internal static bool IsHoldPath(string path) => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        .Any(part => part.StartsWith(HoldPrefix, StringComparison.Ordinal));

    // Capture the source before the first native rename. Unsupported statx or
    // mount IDs leave the existing rename path available, but disable fallback.
    internal static Intent? Capture(string source, string target)
    {
        try
        {
            if (!OperatingSystem.IsLinux() || !MediaMovePlan.Canonical(source) || !MediaMovePlan.Canonical(target)
                || IsHoldPath(source) || IsHoldPath(target))
            {
                return null;
            }

            var original = Read(Cwd, source);
            var sourceParent = Read(Cwd, Path.GetDirectoryName(source)!);
            var targetParent = Read(Cwd, Path.GetDirectoryName(target)!);
            return original.IsRegular && sourceParent.IsDirectory && targetParent.IsDirectory
                && original.MountId == sourceParent.MountId && sourceParent.MountId == targetParent.MountId
                ? new Intent(original, sourceParent, targetParent) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

    internal static bool IsNfs(ulong mountId, System.Collections.Generic.IEnumerable<string> mountInfo)
    {
        var id = mountId.ToString(CultureInfo.InvariantCulture);
        var matches = mountInfo.Where(line => line.StartsWith(id + " ", StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1)
        {
            return false;
        }

        var fields = matches[0].Split(' ');
        var separator = Array.IndexOf(fields, "-");
        return separator >= 6 && fields.Length == separator + 4 && fields[separator + 1] is "nfs" or "nfs4";
    }

    internal static bool Eligible(int error, Intent? intent)
    {
        if (error is not (17 or 22 or 95) || intent is null)
        {
            return false;
        }

        try
        {
            return IsNfs(intent.Source.MountId, File.ReadLines("/proc/self/mountinfo"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Internal checkpoint seam allows offline tests to force collisions or interruption
    // in the same real syscall sequence on owned Linux files. Production enters only
    // after an unsupported no-replace error and verified NFS mount identity.
    internal static void Move(string source, string target, Intent expected, Action<string>? checkpoint = null)
    {
        MediaMoveSnapshot.ValidateAncestors(source);
        MediaMoveSnapshot.ValidateAncestors(target);
        var sourceParent = Path.GetDirectoryName(source)!;
        var targetParent = Path.GetDirectoryName(target)!;
        var sourceName = Path.GetFileName(source);
        var targetName = Path.GetFileName(target);
        using var sourceDir = OpenDirectory(Cwd, sourceParent, expected.SourceParent);
        using var targetDir = OpenDirectory(Cwd, targetParent, expected.TargetParent);
        var sfd = Descriptor(sourceDir);
        var tfd = Descriptor(targetDir);
        RequireNoHold(sourceParent);
        if (!string.Equals(sourceParent, targetParent, StringComparison.Ordinal))
        {
            RequireNoHold(targetParent);
        }

        RequireFile(sfd, sourceName, expected.Source);
        RequireVacant(tfd, targetName);
        using var originalHandle = Open(sfd, sourceName, PathOnly | CloseOnExec, 0);
        if (!expected.Source.SameFile(Read(Descriptor(originalHandle), string.Empty, EmptyPath)))
        {
            throw new IOException("The source changed before the NFS move could be prepared");
        }

        var originalFdPath = "/proc/self/fd/" + Descriptor(originalHandle).ToString(CultureInfo.InvariantCulture);
        var holdName = HoldPrefix + Guid.NewGuid().ToString("N");
        var holdPath = Path.Combine(sourceParent, holdName);
        // mkdirat is exclusive; the directory is private to Jellyfin (0700). Never
        // open or reuse an existing directory after an uncertain mkdir reply.
        var mkdirResult = MkDirAt(sfd, holdName, 448);
        if (mkdirResult != 0)
        {
            throw new IOException(
                "NFS move did not start. Preserve the source and destination, and check whether '" + holdPath + "' was created.",
                NativeError("create private NFS holding directory", Marshal.GetLastWin32Error()));
        }

        var cleanCollision = false;
        SafeFileHandle? holdingDir = null;
        try
        {
            var holdIdentity = Read(sfd, holdName);
            if (!holdIdentity.IsDirectory || (holdIdentity.Mode & 0x1ff) != 448
                || holdIdentity.User != EffectiveUser() || holdIdentity.MountId != expected.Source.MountId)
            {
                throw new IOException("Cannot verify the private NFS recovery directory");
            }

            holdingDir = OpenDirectory(sfd, holdName, holdIdentity);
            var hfd = Descriptor(holdingDir);
            var intent = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Source = source,
                Target = target,
                Holding = Path.Combine(holdPath, PayloadName),
                expected.Source.Inode,
                expected.Source.DeviceMajor,
                expected.Source.DeviceMinor,
                expected.Source.Size,
                CreatedUtc = DateTime.UtcNow
            });
            using (var marker = Open(hfd, IntentName, WriteOnly | Create | Exclusive | CloseOnExec, 384))
            using (var stream = new FileStream(marker, FileAccess.Write))
            {
                stream.Write(intent);
                stream.Flush(flushToDisk: true);
            }

            Check(Sync(hfd), "persist NFS recovery directory");
            Check(Sync(sfd), "persist NFS recovery location");
            RequireDirectory(sourceParent, expected.SourceParent);
            RequireDirectory(targetParent, expected.TargetParent);
            RequireFile(sfd, sourceName, expected.Source);
            checkpoint?.Invoke("BeforeLink");
            // linkat creates the destination only if no entry exists. Never fall
            // back again, not even for symlinks, directories or ambiguous replies.
            // Link the pinned inode through procfs, not the replaceable public
            // name. AT_SYMLINK_FOLLOW follows only the owned descriptor link.
            var linkResult = LinkAt(Cwd, originalFdPath, tfd, targetName, FollowLink);
            var linkError = Marshal.GetLastWin32Error();
            if (linkResult != 0)
            {
                // A real occupied destination isn't a mutation. On NFS even EEXIST
                // can be a lost successful reply, hence verify the survivor first.
                if (linkError == ExistsError && TryRead(tfd, targetName, out var occupied) && !expected.Source.SameObject(occupied)
                    && TryRead(sfd, sourceName, out var current) && expected.Source.SameFile(current))
                {
                    Cleanup(sfd, hfd, holdName, holdIdentity);
                    cleanCollision = true;
                    throw new IOException("Not moved: the destination is already occupied. The original and destination were left unchanged.");
                }

                throw NativeError("publish NFS hard link", linkError);
            }

            checkpoint?.Invoke("Linked");
            RequireDirectory(targetParent, expected.TargetParent);
            RequireFile(tfd, targetName, expected.Source);
            RequireDirectory(sourceParent, expected.SourceParent);
            RequireFile(sfd, sourceName, expected.Source);
            RequireVacant(hfd, PayloadName);
            checkpoint?.Invoke("BeforeHold");
            // Plain rename is permitted ONLY into the exclusively created private
            // directory, never into the user's target. If the public source was
            // replaced in the gap, the replacement remains in the private hold
            // and verification refuses to remove it.
            Check(RenameAt(sfd, sourceName, hfd, PayloadName), "capture original name into private NFS hold");
            checkpoint?.Invoke("Held");
            RequireDirectory(targetParent, expected.TargetParent);
            RequireDirectory(sourceParent, expected.SourceParent);
            RequireVacant(sfd, sourceName);
            RequireFile(tfd, targetName, expected.Source);
            var held = RequireFile(hfd, PayloadName, expected.Source);
            if (held.Links < 2)
            {
                throw new IOException("The published link could not be confirmed while the original was held");
            }

            Check(Sync(tfd), "persist published NFS destination");
            Check(Sync(hfd), "persist held NFS original");
            checkpoint?.Invoke("BeforePrivateUnlink");
            // Recheck after any pause/fault. Never unlink a public source or
            // destination. The only deletion is the verified private link.
            RequireFile(tfd, targetName, expected.Source);
            if (RequireFile(hfd, PayloadName, expected.Source).Links < 2)
            {
                throw new IOException("The destination link disappeared while the original was held");
            }

            Check(UnlinkAt(hfd, PayloadName, 0), "remove verified private NFS link");
            RequireFile(tfd, targetName, expected.Source);
            RequireVacant(sfd, sourceName);
            Cleanup(sfd, hfd, holdName, holdIdentity);
        }
        catch (Exception error) when (!cleanCollision && error is (IOException or UnauthorizedAccessException or EntryPointNotFoundException or DllNotFoundException))
        {
            // Never guess whether a remote operation committed. All survivors
            // and the durable intent are retained for review on uncertainty.
            throw new IOException(
                "NFS move needs review. Preserve source '" + source + "', destination '" + target
                    + "' and recovery location '" + holdPath + "'. " + error.Message,
                error);
        }
        finally
        {
            holdingDir?.Dispose();
        }
    }

    private static void RequireNoHold(string parent)
    {
        var pending = Directory.EnumerateDirectories(parent, HoldPrefix + "*", new EnumerationOptions { AttributesToSkip = 0 }).FirstOrDefault();
        if (pending is not null)
        {
            throw new IOException("An earlier NFS move requires review. Preserve '" + pending + "' before retrying.");
        }
    }

    private static void Cleanup(int sfd, int hfd, string holdName, Stat identity)
    {
        RequireVacant(hfd, PayloadName);
        if (!identity.SameObject(Read(sfd, holdName)))
        {
            throw new IOException("The private NFS recovery path changed; it was not removed");
        }

        Check(UnlinkAt(hfd, IntentName, 0), "remove completed NFS intent");
        Check(UnlinkAt(sfd, holdName, RemoveDir), "remove empty private NFS directory");
    }

    private static Stat RequireFile(int directory, string name, Stat expected)
    {
        var found = Read(directory, name);
        if (!expected.SameFile(found))
        {
            throw new IOException("A file changed while its NFS move was being verified");
        }

        return found;
    }

    private static void RequireDirectory(string path, Stat expected)
    {
        var found = Read(Cwd, path);
        if (!found.IsDirectory || !expected.SameObject(found))
        {
            throw new IOException("An NFS parent directory changed during the move");
        }
    }

    private static void RequireVacant(int directory, string name)
    {
        var result = StatAt(directory, name, NoFollow | ForceSync, RequiredStats, out _);
        var error = Marshal.GetLastWin32Error();
        if (result == 0)
        {
            throw new IOException("A name needed for an NFS move is already occupied");
        }

        if (error != MissingError)
        {
            throw NativeError("verify vacant NFS name", error);
        }
    }

    private static SafeFileHandle OpenDirectory(int directory, string path, Stat expected)
    {
        var handle = Open(directory, path, CloseOnExec | NonBlocking, 0);
        try
        {
            var opened = Read(Descriptor(handle), string.Empty, EmptyPath);
            if (!opened.IsDirectory || !expected.SameObject(opened))
            {
                throw new IOException("Cannot verify the opened NFS directory");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle Open(int directory, string path, int flags, uint mode)
    {
        var fd = OpenAt(directory, path, flags, mode);
        if (fd < 0)
        {
            throw NativeError("open NFS path", Marshal.GetLastWin32Error());
        }

        return new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
    }

    private static int Descriptor(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();

    private static Stat Read(int directory, string path, int flags = 0)
    {
        if (StatAt(directory, path, NoFollow | ForceSync | flags, RequiredStats, out var stat) != 0)
        {
            throw NativeError("read NFS file identity", Marshal.GetLastWin32Error());
        }

        if ((stat.Mask & RequiredStats) != RequiredStats || stat.Inode == 0 || stat.MountId == 0)
        {
            throw new IOException("Filesystem did not provide complete NFS identity information");
        }

        return stat;
    }

    private static bool TryRead(int directory, string path, out Stat stat)
    {
        try
        {
            stat = Read(directory, path);
            return true;
        }
        catch (IOException)
        {
            stat = default;
            return false;
        }
    }

    private static void Check(int result, string activity)
    {
        if (result != 0)
        {
            throw NativeError(activity, Marshal.GetLastWin32Error());
        }
    }

    private static IOException NativeError(string activity, int code)
        => new("Could not " + activity + " (errno " + code.ToString(CultureInfo.InvariantCulture) + ")", new Win32Exception(code));

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct Stat
    {
        [FieldOffset(0)]
        public uint Mask;

        [FieldOffset(16)]
        public uint Links;

        [FieldOffset(20)]
        public uint User;

        [FieldOffset(24)]
        public uint Group;

        [FieldOffset(28)]
        public ushort Mode;

        [FieldOffset(32)]
        public ulong Inode;

        [FieldOffset(40)]
        public ulong Size;

        [FieldOffset(112)]
        public long ModifiedSeconds;

        [FieldOffset(120)]
        public uint ModifiedNanos;

        [FieldOffset(136)]
        public uint DeviceMajor;

        [FieldOffset(140)]
        public uint DeviceMinor;

        [FieldOffset(144)]
        public ulong MountId;

        internal readonly bool IsRegular => (Mode & 0xf000) == RegularType;

        internal readonly bool IsDirectory => (Mode & 0xf000) == DirectoryType;

        internal readonly bool SameObject(Stat other) => Inode != 0 && Inode == other.Inode
            && DeviceMajor == other.DeviceMajor && DeviceMinor == other.DeviceMinor && MountId == other.MountId;

        internal readonly bool SameFile(Stat other) => IsRegular && other.IsRegular && SameObject(other)
            && Mode == other.Mode && User == other.User && Group == other.Group && Size == other.Size
            && ModifiedSeconds == other.ModifiedSeconds && ModifiedNanos == other.ModifiedNanos;
    }

    internal sealed record Intent(Stat Source, Stat SourceParent, Stat TargetParent);
}
