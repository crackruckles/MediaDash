using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.MediaDash.Configuration;
using Jellyfin.Plugin.MediaDash.Data;
using Jellyfin.Plugin.MediaDash.Fixers;
using MediaBrowser.Common.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

[Collection("MediaDashDb")]
public sealed class DurableBackupStorageTests : IDisposable
{
    private const string LegacyTag =
        "Signature: 8a477f597d28d172789f06886806bc55\n# This file is a cache directory tag created by MediaDash.\n# For information about cache directory tags see https://bford.info/cachedir/\n";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("md-backup-");
    private readonly Plugin? _previousPlugin = Plugin.Instance;
    private readonly string? _previousDataDirectory = MediaDashDb.DataDirectory;

    [Fact]
    public void FreshAndRepeatedStartupNeverCreateACacheTag()
    {
        var paths = CreatePaths(_root.FullName);
        var data = Path.Combine(_root.FullName, "mediadash");
        new MediaDashDb(paths);
        Assert.False(File.Exists(Path.Combine(data, "CACHEDIR.TAG")));
        Assert.True(File.Exists(Path.Combine(data, "mediadash.db")));

        File.WriteAllText(Path.Combine(data, "CACHEDIR.TAG"), LegacyTag, new UTF8Encoding(false));
        new MediaDashDb(paths);
        Assert.False(File.Exists(Path.Combine(data, "CACHEDIR.TAG")));
        new MediaDashDb(paths);
        Assert.False(File.Exists(Path.Combine(data, "CACHEDIR.TAG")));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("bom")]
    [InlineData("crlf")]
    [InlineData("same-size")]
    [InlineData("trailing")]
    public void RecognizedSignatureIsNotEnoughToRemoveAnotherMarker(string variation)
    {
        var marker = Path.Combine(_root.FullName, "CACHEDIR.TAG");
        var contents = variation switch
        {
            "foreign" => "Signature: 8a477f597d28d172789f06886806bc55\n# Another backup owner.\n",
            "bom" => "\uFEFF" + LegacyTag,
            "crlf" => LegacyTag.Replace("\n", "\r\n", StringComparison.Ordinal),
            "same-size" => LegacyTag.Replace("MediaDash", "MediaCash", StringComparison.Ordinal),
            _ => LegacyTag + "# Retain my note.\n"
        };
        File.WriteAllText(marker, contents, new UTF8Encoding(false));

        Assert.Equal(DurableBackupStorage.MarkerMigration.UnknownPreserved, DurableBackupStorage.MigrateMarker(_root.FullName));
        Assert.Equal(Encoding.UTF8.GetBytes(contents), File.ReadAllBytes(marker));
    }

    [Fact]
    public void InterruptedMigrationCanBeRetriedWithoutRewritingTheTag()
    {
        var marker = Path.Combine(_root.FullName, "CACHEDIR.TAG");
        File.WriteAllText(marker, LegacyTag, new UTF8Encoding(false));
        using (new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Startup may not be able to read the marker. Its best-effort check must not throw.
            DurableBackupStorage.Check(_root.FullName);
            Assert.True(File.Exists(marker));
        }

        Assert.Equal(DurableBackupStorage.MarkerMigration.RemovedLegacy, DurableBackupStorage.MigrateMarker(_root.FullName));
        Assert.Equal(DurableBackupStorage.MarkerMigration.Absent, DurableBackupStorage.MigrateMarker(_root.FullName));
    }

    [Theory]
    [InlineData(DriveType.Fixed, "xfs", 0)]
    [InlineData(DriveType.Fixed, "overlay", 0)]
    [InlineData(DriveType.Network, "NTFS", 1)]
    [InlineData(DriveType.Unknown, "nfs4", 1)]
    [InlineData(DriveType.Fixed, "CIFS", 1)]
    [InlineData(DriveType.Fixed, "tmpfs", 2)]
    [InlineData(DriveType.Ram, null, 2)]
    public void ClassifiesOnlyRecognizedNetworkOrVolatileStorage(DriveType type, string? format, int expected)
    {
        Assert.Equal((DurableBackupStorage.StorageRisk)expected, DurableBackupStorage.Classify(type, format));
    }

    [Fact]
    public void ConsistentWalBackupAndTwoBinsRecoverApprovalsProtectionHistoryAndOriginalBytes()
    {
        var live = Directory.CreateDirectory(Path.Combine(_root.FullName, "live")).FullName;
        var paths = CreatePaths(live);
        var db = new MediaDashDb(paths);
        var data = Path.Combine(live, "mediadash");
        var originalDb = Path.Combine(data, "mediadash.db");
        var config = InstallPluginConfig();
        var bin = new RecycleBin(paths, NullLogger<RecycleBin>.Instance, db.History);
        var customRoot = Directory.CreateDirectory(Path.Combine(live, "custom-recycle")).FullName;
        var defaultRoot = Path.Combine(data, "recycle");
        string[] originalPaths = [Path.Combine(live, "Movie.bin"), Path.Combine(live, "Show.bin")];
        byte[][] bytes = [[0x00, 0x19, 0xff], [0x44, 0x00, 0x81, 0xfe]];
        var recycledPaths = new string[2];
        for (var i = 0; i < originalPaths.Length; i++)
        {
            File.WriteAllBytes(originalPaths[i], bytes[i]);
            config.RecycleBinPath = i == 0 ? string.Empty : customRoot;
            // Separate service/bin instances mirror reconfiguration plus restart.
            bin = new RecycleBin(paths, NullLogger<RecycleBin>.Instance, db.History);
            recycledPaths[i] = bin.MoveToBin(originalPaths[i]);
            Assert.Equal(bytes[i], File.ReadAllBytes(recycledPaths[i]));
        }

        // Pooled SQLite connections may checkpoint at last close. Hold a source connection
        // open and disable automatic checkpoint on the writer so the test proves a WAL exists.
        var staged = Directory.CreateDirectory(Path.Combine(_root.FullName, "backup")).FullName;
        var backupDb = Path.Combine(staged, "mediadash.db");
        using (var source = OpenSqlite(originalDb))
        {
            using var settings = source.CreateCommand();
            settings.CommandText = "PRAGMA wal_autocheckpoint=0;";
            settings.ExecuteNonQuery();

            var approved = Path.Combine(live, "Later.mkv");
            db.Issues.ReplaceDetectedIssues(IssueType.AudioLanguage, [new Issue { Type = IssueType.AudioLanguage, Path = approved, DetailsJson = "{}", DetectedAtUtc = DateTime.UtcNow }]);
            var issue = Assert.Single(db.Issues.GetIssues(IssueType.AudioLanguage));
            db.Issues.BulkUpdateOpenIssueStatus([issue.Id], IssueStatus.Queued);
            db.Protection.Add(new ProtectionRule { Target = live, FixersMask = "*", Note = "backup recovery sentinel" });
            for (var i = 0; i < originalPaths.Length; i++)
            {
                db.AddHistory(new HistoryEntry { Path = originalPaths[i], Type = IssueType.AudioLanguage, Action = "Recycled original", RecyclePath = recycledPaths[i], FixedAtUtc = DateTime.UtcNow, Success = true });
            }

            Assert.True(new FileInfo(originalDb + "-wal").Length > 32);
            using var destination = OpenSqlite(backupDb);
            source.BackupDatabase(destination);
        }

        // Quiesce SQLite before staging the application and its two bin roots. Preserve the
        // original layout for restored history/manifest absolute path assertions.
        SqliteConnection.ClearAllPools();
        CopyTree(defaultRoot, Path.Combine(staged, "default"));
        CopyTree(customRoot, Path.Combine(staged, "custom"));
        var registry = Directory.CreateDirectory(Path.Combine(data, "mounted-recycle-roots")).FullName;
        var managedRoot = Directory.CreateDirectory(Path.Combine(live, ".mediadash-recycle-0123456789abcdef0123456789abcdef")).FullName;
        File.WriteAllText(Path.Combine(registry, "fixture.root"), managedRoot);
        CopyTree(registry, Path.Combine(staged, "registry"));
        Directory.Move(data, Path.Combine(_root.FullName, "offline-data"));
        Directory.Move(customRoot, Path.Combine(_root.FullName, "offline-custom"));

        Directory.CreateDirectory(data);
        File.Copy(backupDb, originalDb);
        CopyTree(Path.Combine(staged, "default"), defaultRoot);
        CopyTree(Path.Combine(staged, "custom"), customRoot);
        CopyTree(Path.Combine(staged, "registry"), registry);

        var restarted = new MediaDashDb(paths);
        Assert.Single(restarted.Issues.GetIssues(status: IssueStatus.Queued));
        Assert.Equal("backup recovery sentinel", Assert.Single(restarted.Protection.GetAll()).Note);
        Assert.Equal(managedRoot, File.ReadAllText(Path.Combine(registry, "fixture.root")));
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(managedRoot, Assert.Single(new MountedRecycleRoots(registry).List()));
        }
        Assert.Equal(recycledPaths.OrderBy(path => path), restarted.History.GetRecyclePaths().OrderBy(path => path));
        bin = new RecycleBin(paths, NullLogger<RecycleBin>.Instance, restarted.History);
        for (var i = 0; i < originalPaths.Length; i++)
        {
            var manifest = RecycleBin.ReadOriginManifest(Path.GetDirectoryName(recycledPaths[i])!);
            Assert.Equal(originalPaths[i], Assert.Single(manifest));
            bin.Restore(recycledPaths[i], originalPaths[i]);
            Assert.Equal(SHA256.HashData(bytes[i]), SHA256.HashData(File.ReadAllBytes(originalPaths[i])));
        }
    }

    public void Dispose()
    {
        typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, _previousPlugin);
        typeof(MediaDashDb).GetProperty(nameof(MediaDashDb.DataDirectory))!.SetValue(null, _previousDataDirectory);
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    private static PluginConfiguration InstallPluginConfig()
    {
        var config = new PluginConfiguration();
        var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        typeof(Plugin).BaseType!.GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, config);
        typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, plugin);
        return config;
    }

    private static IApplicationPaths CreatePaths(string path)
    {
        var paths = DispatchProxy.Create<IApplicationPaths, OriginalLanguageFlowTests.CallProxy>();
        ((OriginalLanguageFlowTests.CallProxy)(object)paths).Call = (method, _) => method.Name == "get_DataPath" ? path : null;
        return paths;
    }

    private static SqliteConnection OpenSqlite(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}
