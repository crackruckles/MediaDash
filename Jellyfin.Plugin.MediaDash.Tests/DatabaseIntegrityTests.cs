using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.MediaDash.Api;
using Jellyfin.Plugin.MediaDash.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.MediaDash.Tests;

// Startup integrity check: damaged mediadash.db files are backed up, then repaired (indexes rebuilt
// or rows copied into a fresh database) or, failing that, replaced with an empty database. Anything
// that affects the user is kept for the dashboard popup until acknowledged.
[Collection("MediaDashDb")]
public sealed class DatabaseIntegrityTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("md-integrity-");

    private string DbPath => Path.Combine(_dir.FullName, "mediadash.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _dir.Delete(recursive: true);
    }

    [Fact]
    public void MissingDatabaseIsHealthy()
    {
        var result = DatabaseIntegrity.CheckAndRepair(DbPath);

        Assert.Equal(DatabaseHealthState.Healthy, result.State);
        Assert.False(result.NeedsAttention);
    }

    [Fact]
    public void HealthyDatabaseIsLeftAlone()
    {
        CreateWithIssues(3);

        var result = DatabaseIntegrity.CheckAndRepair(DbPath);

        Assert.Equal(DatabaseHealthState.Healthy, result.State);
        Assert.Null(result.BackupPath);
        Assert.Empty(_dir.GetFiles("*.damaged-*"));
        Assert.Equal(3, CountRows("issues"));
    }

    [Fact]
    public void DamagedIndexIsRepairedWithoutLosingRows()
    {
        CreateWithIssues(50);
        ZeroPage(RootPage("idx_issues_type_status"));
        Assert.NotNull(DatabaseIntegrity.FindProblem(DbPath));

        var result = DatabaseIntegrity.CheckAndRepair(DbPath);

        Assert.Equal(DatabaseHealthState.Repaired, result.State);
        Assert.False(result.NeedsAttention);
        Assert.Empty(result.LostTables);
        Assert.True(File.Exists(result.BackupPath));
        Assert.Null(DatabaseIntegrity.FindProblem(DbPath));
        Assert.Equal(50, CountRows("issues"));
    }

    [Fact]
    public void DamagedTableIsRebuiltAndTheLossIsReported()
    {
        CreateWithIssues(10);
        ZeroPage(RootPage("history"));

        var result = DatabaseIntegrity.CheckAndRepair(DbPath);

        Assert.Equal(DatabaseHealthState.RepairedWithDataLoss, result.State);
        Assert.True(result.NeedsAttention);
        Assert.Contains("history", result.LostTables);
        Assert.DoesNotContain("issues", result.LostTables);
        Assert.Contains("fix history", result.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(result.BackupPath));
        Assert.Null(DatabaseIntegrity.FindProblem(DbPath));
        Assert.Equal(10, CountRows("issues"));

        // The repaired file opens normally and MediaDash can use it.
        var db = new MediaDashDb(DbPath);
        Assert.Equal(10, db.Issues.GetIssues(IssueType.AudioLanguage).Count);
    }

    [Fact]
    public void UnreadableFileIsReplacedWithAnEmptyDatabaseAndKeptAsABackup()
    {
        var garbage = Enumerable.Range(0, 8192).Select(i => (byte)(i * 31)).ToArray();
        File.WriteAllBytes(DbPath, garbage);

        var result = DatabaseIntegrity.CheckAndRepair(DbPath, () => new DateTime(2026, 11, 28, 9, 30, 0, DateTimeKind.Utc));

        Assert.Equal(DatabaseHealthState.Reset, result.State);
        Assert.True(result.NeedsAttention);
        Assert.EndsWith(".damaged-20261128-093000", result.BackupPath, StringComparison.Ordinal);
        Assert.Equal(garbage, File.ReadAllBytes(result.BackupPath!));
        Assert.False(File.Exists(DbPath));
        Assert.False(File.Exists(DbPath + ".rebuild"));

        // MediaDash then starts on a fresh database.
        var db = new MediaDashDb(DbPath);
        Assert.Empty(db.Issues.GetIssues(IssueType.AudioLanguage));
    }

    [Fact]
    public void StartupRecordsTheProblemUntilTheUserAcknowledgesIt()
    {
        File.WriteAllBytes(DbPath, Enumerable.Repeat((byte)0x5A, 4096).ToArray());

        // Constructing the database runs the check, repairs (resets) and saves the report.
        var db = new MediaDashDb(DbPath);
        var saved = db.GetState(DatabaseIntegrity.StateKey);
        Assert.NotNull(saved);
        Assert.Contains("\"State\":3", saved, StringComparison.Ordinal);

        // A later, healthy start still shows the unacknowledged report.
        var reopened = new MediaDashDb(DbPath);
        Assert.NotNull(reopened.GetState(DatabaseIntegrity.StateKey));
        var healthy = DatabaseIntegrity.CheckAndRepair(DbPath);
        Assert.Equal(DatabaseHealthState.Healthy, healthy.State);
        DatabaseIntegrity.Publish(reopened, healthy);
        Assert.NotNull(reopened.GetState(DatabaseIntegrity.StateKey));

        DatabaseIntegrity.Acknowledge(reopened);
        Assert.Null(reopened.GetState(DatabaseIntegrity.StateKey));
        Assert.Null(DatabaseIntegrity.Current);
    }

    private void CreateWithIssues(int count)
    {
        var db = new MediaDashDb(DbPath);
        db.Issues.ReplaceDetectedIssues(
            IssueType.AudioLanguage,
            Enumerable.Range(0, count).Select(i => new Issue
            {
                Type = IssueType.AudioLanguage,
                Path = Path.Combine(_dir.FullName, "file" + i.ToString(CultureInfo.InvariantCulture) + ".mkv"),
                DetailsJson = "{}",
                DetectedAtUtc = DateTime.UtcNow
            }).ToArray(),
            null);

        // Fold the WAL into the main file and close everything so the file on disk is complete.
        using (var connection = OpenRaw())
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode = DELETE;";
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
    }

    private long RootPage(string name)
    {
        using var connection = OpenRaw();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT rootpage FROM sqlite_master WHERE name = @name";
        cmd.Parameters.AddWithValue("@name", name);
        return (long)cmd.ExecuteScalar()!;
    }

    private void ZeroPage(long page)
    {
        long pageSize;
        using (var connection = OpenRaw())
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA page_size";
            pageSize = (long)cmd.ExecuteScalar()!;
        }

        SqliteConnection.ClearAllPools();
        using var file = new FileStream(DbPath, FileMode.Open, FileAccess.ReadWrite);
        file.Seek((page - 1) * pageSize, SeekOrigin.Begin);
        file.Write(new byte[pageSize]);
    }

    private long CountRows(string table)
    {
        using var connection = OpenRaw();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM " + table;
        var count = (long)cmd.ExecuteScalar()!;
        connection.Close();
        SqliteConnection.ClearAllPools();
        return count;
    }

    private SqliteConnection OpenRaw()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
}
