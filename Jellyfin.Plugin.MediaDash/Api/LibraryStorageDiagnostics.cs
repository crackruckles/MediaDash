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

    private static void CheckRead(string path)
    {
        using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
        _ = entries.MoveNext();
    }
}
