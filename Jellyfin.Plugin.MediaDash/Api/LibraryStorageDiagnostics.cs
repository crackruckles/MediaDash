using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaDash.Fixers;
using Jellyfin.Plugin.MediaDash.ScheduledTasks;

namespace Jellyfin.Plugin.MediaDash.Api;

/// <summary>Non-mutating access checks and an explicitly requested disposable write test.</summary>
internal static class LibraryStorageDiagnostics
{
    internal const string ScratchName = ".mediadash-access-probe";

    private static readonly ConcurrentDictionary<string, Lazy<Task>> PendingReads =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, Lazy<Task<bool>>> PendingWrites =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static async Task<LibraryAccessResult> ReadAsync(string name, string path, CancellationToken cancellationToken)
    {
        var result = new LibraryAccessResult { Name = name, Path = path };
        var state = await LibraryMountContinuity.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        if (!state.Directory)
        {
            result.Error = "Jellyfin could not verify this folder. Check the path, account permissions and whether the share is mounted.";
            return result;
        }

        try
        {
            // Native mount/stat checks do not prove that the Jellyfin account can list children.
            // This is a separate read check, not a claim about write access.
            var work = PendingReads.GetOrAdd(path, static candidate => new Lazy<Task>(() => Task.Run(() => CheckRead(candidate))));
            var read = work.Value;
            _ = read.ContinueWith(
                completed =>
                {
                    _ = completed.Exception;
                    PendingReads.TryRemove(new KeyValuePair<string, Lazy<Task>>(path, work));
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            await read.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            result.CanRead = true;
            if (state.State == LibraryMountContinuity.StorageState.ReadOnly)
            {
                result.WriteState = "ReadOnly";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or TimeoutException)
        {
            result.Error = "Jellyfin could not list this folder. Check access and mount health.";
        }

        return result;
    }

    internal static async Task<LibraryAccessResult> VerifyScratchAsync(string root, CancellationToken cancellationToken)
    {
        var result = await ReadAsync("Scratch write check", root, cancellationToken).ConfigureAwait(false);
        if (!result.CanRead || result.WriteState == "ReadOnly")
        {
            return result;
        }

        var scratch = Path.GetFullPath(Path.Combine(root, ScratchName));
        if (!LibraryGuard.IsUnder(scratch, Path.GetFullPath(root))
            || LibraryGuard.HasReparsePointAncestor(scratch)
            || !Directory.Exists(scratch)
            || !File.Exists(Path.Combine(scratch, ".ignore")))
        {
            result.Error = "Write test not run. Create a disposable .mediadash-access-probe folder with a .ignore file inside it and retry. Links are not allowed.";
            return result;
        }

        var owner = await LibraryMountContinuity.ProbeAsync(root, cancellationToken).ConfigureAwait(false);
        var before = await LibraryMountContinuity.ProbeAsync(scratch, cancellationToken).ConfigureAwait(false);
        if (owner.State != LibraryMountContinuity.StorageState.Ready
            || before.State != LibraryMountContinuity.StorageState.Ready
            || !before.Directory
            || !string.Equals(owner.MountId, before.MountId, StringComparison.Ordinal)
            || !string.Equals(owner.MountDescriptor, before.MountDescriptor, StringComparison.Ordinal))
        {
            result.Error = "Write test not run. The scratch folder must be on the same verified writable filesystem.";
            return result;
        }

        var token = Guid.NewGuid().ToString("N");
        var from = Path.Combine(scratch, token + ".probe");
        var to = Path.Combine(scratch, token + ".renamed");
        var created = false;
        try
        {
            using (var stream = new FileStream(from, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.WriteByte(1);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            MediaMoveSafety.RenameNoCopy(from, to, directory: false);
            var after = await LibraryMountContinuity.ProbeAsync(scratch, cancellationToken).ConfigureAwait(false);
            if (after != before || LibraryGuard.HasReparsePointAncestor(scratch))
            {
                result.Error = "The scratch folder changed while testing. Check the disposable folder before retrying.";
                result.WriteState = "ProbeFailed";
                return result;
            }

            File.Delete(to);
            result.CanWrite = true;
            result.WriteState = "VerifiedScratchOnly";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            result.WriteState = "ProbeFailed";
            result.Error = created
                ? "Scratch write test did not complete. The disposable probe folder may contain a test file."
                : "The scratch file could not be created. Check the mount, permissions and free space.";
            // Never issue extra mutations through an uncertain mount to tidy a disposable probe.
        }

        return result;
    }

    internal static async Task<LibraryAccessResult> VerifySelectedRootAsync(
        string name, string root, bool allowWrite, CancellationToken cancellationToken, bool isRecycleBin = false)
    {
        var result = await ReadAsync(name, root, cancellationToken).ConfigureAwait(false);
        if (!result.CanRead)
        {
            return result;
        }

        if (result.WriteState == "ReadOnly")
        {
            result.Error = "The filesystem is read-only.";
            return result;
        }

        var before = await LibraryMountContinuity.ProbeAsync(root, cancellationToken).ConfigureAwait(false);
        if (!allowWrite || !Path.IsPathFullyQualified(root) || before.State != LibraryMountContinuity.StorageState.Ready
            || !before.Directory
            // A configured recycle bin may be dot-prefixed; known NAS/system folders are never probed.
            || (isRecycleBin
                ? Scanners.SystemFolderFilter.IsInsideKnownSystemEntry(root, [])
                : Scanners.SystemFolderFilter.IsInsideSystemEntry(root)))
        {
            result.Error = "Write access was not verified because this location could not be safely tested.";
            return result;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A blocked SMB call cannot be stopped safely. Bound the request, not the OS
            // call, and reuse the outstanding operation rather than retrying a mutation.
            var work = PendingWrites.GetOrAdd(root, static candidate => new Lazy<Task<bool>>(() => Task.Run(() => WriteTemporaryFile(candidate))));
            var write = work.Value;
            _ = write.ContinueWith(
                completed =>
                {
                    _ = completed.Exception;
                    PendingWrites.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(root, work));
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            var removed = await write.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);

            var after = await LibraryMountContinuity.ProbeAsync(root, cancellationToken).ConfigureAwait(false);
            if (before != after || !removed)
            {
                result.WriteState = "ProbeFailed";
                result.Error = "The folder changed or the temporary probe was not removed.";
                return result;
            }

            result.CanWrite = true;
            result.WriteState = "VerifiedTemporaryFile";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            result.WriteState = "ProbeFailed";
            result.Error = "Jellyfin could not create, write and remove a temporary file. Check permissions, mount health and free space.";
        }
        catch (TimeoutException)
        {
            result.WriteState = "ProbeFailed";
            result.Error = "The temporary write did not finish in time. Check whether the share is responsive.";
        }

        return result;
    }

    private static bool WriteTemporaryFile(string root)
    {
        if (LibraryGuard.HasReparsePointAncestor(root))
        {
            throw new IOException("The probe root became a link.");
        }

        var path = Path.Combine(root, ".mediadash-access-" + Guid.NewGuid().ToString("N") + ".probe");
        // Exclusive creation never opens existing files. Tie cleanup to the open file,
        // rather than attempting an extra delete through a potentially changed mount.
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose))
        {
            file.WriteByte(1);
            file.Flush();
        }

        return !LibraryGuard.HasReparsePointAncestor(root) && !File.Exists(path);
    }

    private static void CheckRead(string path)
    {
        using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
        _ = entries.MoveNext();
    }
}
