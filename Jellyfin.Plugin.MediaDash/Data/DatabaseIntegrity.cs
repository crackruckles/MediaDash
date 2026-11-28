using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.MediaDash.Api;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.MediaDash.Data;

/// <summary>
/// Startup integrity check and repair for mediadash.db. Runs before the schema is created or migrated:
/// <list type="number">
///   <item>SQLite's <c>quick_check</c>. A pass (or a database that does not exist yet) ends here.</item>
///   <item>On damage, copy the database and its -wal/-shm files aside first, so nothing is ever lost
///   by the repair itself.</item>
///   <item>Rebuild the indexes (<c>REINDEX</c>). Damaged indexes are the most common case and lose nothing.</item>
///   <item>Otherwise copy every readable row into a freshly created database and swap it in. Tables
///   that are only caches are rebuilt by the next scan; losing rows from any other table is reported.</item>
///   <item>If even that fails, move the damaged file aside and let MediaDash start with an empty database.</item>
/// </list>
/// The outcome is shown on the Errors tab, and in a popup when it affects the user.
/// </summary>
internal static class DatabaseIntegrity
{
    internal const string StateKey = "DatabaseHealthReport";

    // SQLite primary result codes for a damaged file.
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    // Tables MediaDash refills on its own (probe results, hashes, TVDb lookups, the Errors log).
    // Losing them costs a slower next scan, nothing else.
    private static readonly HashSet<string> RebuildableTables = new(StringComparer.Ordinal)
    {
        "probe_cache",
        "decode_cache",
        "audio_decode_cache",
        "format_probe_cache",
        "file_hashes",
        "interleave_cache",
        "tvdb_lookups",
        "tvdb_episode_guides",
        "media_identities",
        "diagnostics"
    };

    private static readonly object Sync = new();
    private static DatabaseHealth? _current;

    private enum CopyResult
    {
        Copied,
        Partial,
        Lost
    }

    /// <summary>Gets the result the dashboard should show, or null when there is nothing to tell the user.</summary>
    internal static DatabaseHealth? Current
    {
        get
        {
            lock (Sync)
            {
                return _current;
            }
        }
    }

    /// <summary>Checks the database at <paramref name="dbPath"/> and repairs it when it can.</summary>
    /// <param name="dbPath">Full path of mediadash.db.</param>
    /// <param name="utcNow">Clock (tests).</param>
    /// <returns>What was found and done.</returns>
    internal static DatabaseHealth CheckAndRepair(string dbPath, Func<DateTime>? utcNow = null)
    {
        var now = (utcNow ?? (() => DateTime.UtcNow))();
        if (!File.Exists(dbPath))
        {
            return Healthy(now);
        }

        var problem = FindProblem(dbPath);
        if (problem is null)
        {
            return Healthy(now);
        }

        // Nothing pooled may keep the damaged file open while it is copied or replaced.
        ClearPool(dbPath);

        string backup;
        try
        {
            backup = Backup(dbPath, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DatabaseHealth
            {
                State = DatabaseHealthState.Unrepairable,
                CheckedAtUtc = now,
                Message = "MediaDash's database is damaged (" + problem + "). MediaDash did not try to repair it because it could not make a backup copy first ("
                    + ex.Message + "). Free some disk space in '" + Path.GetDirectoryName(dbPath) + "' and restart Jellyfin. Until then the Issues list, history and undo may be missing or wrong, and scans may fail."
            };
        }

        if (TryReindex(dbPath) && FindProblem(dbPath) is null)
        {
            return new DatabaseHealth
            {
                State = DatabaseHealthState.Repaired,
                CheckedAtUtc = now,
                BackupPath = backup,
                Message = "MediaDash found damage in its database (" + problem + ") and repaired it by rebuilding its indexes. Nothing was lost. A copy of the damaged file was kept at '" + backup + "'."
            };
        }

        try
        {
            var (lost, partial) = Salvage(dbPath);
            var lostImportant = lost.Concat(partial).Where(t => !RebuildableTables.Contains(t)).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
            if (lostImportant.Count == 0)
            {
                return new DatabaseHealth
                {
                    State = DatabaseHealthState.Repaired,
                    CheckedAtUtc = now,
                    BackupPath = backup,
                    Message = "MediaDash found damage in its database (" + problem + ") and rebuilt it. Your issues, history and settings were recovered; some cached scan results may be re-checked on the next scan. A copy of the damaged file was kept at '" + backup + "'."
                };
            }

            return new DatabaseHealth
            {
                State = DatabaseHealthState.RepairedWithDataLoss,
                CheckedAtUtc = now,
                BackupPath = backup,
                LostTables = lostImportant,
                Message = "MediaDash found damage in its database (" + problem + ") and rebuilt it, but some saved records could not be recovered: "
                    + string.Join(", ", lostImportant.Select(Describe)) + ". "
                    + "Run a new scan to refresh the Issues list. Files already in the recycle bin may not be restorable from the History tab, and items you approved or dismissed may need approving or dismissing again. "
                    + "A copy of the damaged file was kept at '" + backup + "'."
            };
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            try
            {
                DeleteDatabaseFiles(dbPath);
                return new DatabaseHealth
                {
                    State = DatabaseHealthState.Reset,
                    CheckedAtUtc = now,
                    BackupPath = backup,
                    Message = "MediaDash's database was too badly damaged to repair (" + problem + "), so MediaDash started a new, empty one. "
                        + "Your Issues list, fix history, undo information and approvals are gone: run a new scan to find issues again. Files already in the recycle bin are still there and can be restored from the Recycle bin tab. "
                        + "The damaged file was kept at '" + backup + "'. Details: " + ex.Message
                };
            }
            catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException)
            {
                return new DatabaseHealth
                {
                    State = DatabaseHealthState.Unrepairable,
                    CheckedAtUtc = now,
                    BackupPath = backup,
                    Message = "MediaDash's database is damaged (" + problem + ") and could not be repaired or replaced (" + deleteError.Message + "). "
                        + "Scans, fixes, history and undo will not work properly. Stop Jellyfin, delete or rename mediadash.db, mediadash.db-wal and mediadash.db-shm in '" + Path.GetDirectoryName(dbPath) + "', and start Jellyfin again. "
                        + "A copy of the damaged file was kept at '" + backup + "'."
                };
            }
        }
    }

    /// <summary>
    /// Records the result once the database is usable: Errors-tab entry, and (for results the user
    /// must see) a saved report so the popup survives a restart until it is acknowledged. Never throws.
    /// </summary>
    /// <param name="db">The opened database.</param>
    /// <param name="result">The startup check result.</param>
    internal static void Publish(MediaDashDb db, DatabaseHealth result)
    {
        try
        {
            if (result.State != DatabaseHealthState.Healthy)
            {
                Diagnostics.Record("MediaDashDb.Integrity", result.Message);
            }

            DatabaseHealth? show = null;
            if (result.NeedsAttention)
            {
                db.SetState(StateKey, JsonSerializer.Serialize(result));
                show = result;
            }
            else if (db.GetState(StateKey) is { } saved)
            {
                // A report from an earlier start that nobody has acknowledged yet.
                show = TryRead(saved);
            }

            lock (Sync)
            {
                _current = show;
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or JsonException)
        {
            lock (Sync)
            {
                _current = result.NeedsAttention ? result : null;
            }
        }
    }

    /// <summary>Clears the popup once the user has read it.</summary>
    /// <param name="db">The database.</param>
    internal static void Acknowledge(MediaDashDb db)
    {
        lock (Sync)
        {
            _current = null;
        }

        db.SetState(StateKey, null);
    }

    /// <summary>
    /// Runs SQLite's quick integrity check.
    /// </summary>
    /// <param name="dbPath">Database file.</param>
    /// <returns>A short description of the damage, or null when the database is fine or could not be checked
    /// for a reason that is not damage (for example it is locked; the normal open reports that).</returns>
    internal static string? FindProblem(string dbPath)
    {
        try
        {
            using var connection = OpenUnpooled(dbPath);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check(5)";
            var messages = new List<string>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    messages.Add(reader.GetString(0));
                }
            }

            if (messages.Count == 1 && string.Equals(messages[0], "ok", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return messages.Count == 0 ? "integrity check returned nothing" : string.Join("; ", messages);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase)
        {
            return ex.Message;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static DatabaseHealth Healthy(DateTime now) => new() { State = DatabaseHealthState.Healthy, CheckedAtUtc = now };

    private static string Describe(string table) => table switch
    {
        "issues" => "the Issues list",
        "history" => "fix history (used to undo fixes)",
        "restored_paths" => "the list of files you restored",
        "restore_operations" => "restore progress records",
        "protection_rules" => "protected paths",
        "plugin_state" => "saved dashboard state",
        "media_move_operations" => "move and undo records",
        "media_masters" => "chosen series folders",
        _ => table
    };

    private static DatabaseHealth? TryRead(string json)
    {
        try
        {
            var report = JsonSerializer.Deserialize<DatabaseHealth>(json);
            return report is { NeedsAttention: true } ? report : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SqliteConnection OpenUnpooled(string dbPath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void ClearPool(string dbPath)
    {
        // Same connection string MediaDashDb uses, so its pool (if any) is the one cleared.
        using var pooled = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        SqliteConnection.ClearPool(pooled);
    }

    private static string Backup(string dbPath, DateTime now)
    {
        var backup = dbPath + ".damaged-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (var n = 2; File.Exists(backup); n++)
        {
            backup = dbPath + ".damaged-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + n.ToString(CultureInfo.InvariantCulture);
        }

        File.Copy(dbPath, backup);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            if (File.Exists(dbPath + suffix))
            {
                File.Copy(dbPath + suffix, backup + suffix);
            }
        }

        return backup;
    }

    private static bool TryReindex(string dbPath)
    {
        try
        {
            using var connection = OpenUnpooled(dbPath);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "REINDEX";
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    // Copies every readable row into a new database built from the current schema, then swaps it in.
    // Returns the tables that could not be read at all and those only partly read.
    private static (List<string> Lost, List<string> Partial) Salvage(string dbPath)
    {
        var rebuild = dbPath + ".rebuild";
        DeleteDatabaseFiles(rebuild);
        var lost = new List<string>();
        var partial = new List<string>();
        try
        {
            using (var fresh = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = rebuild, Pooling = false }.ToString()))
            {
                fresh.Open();
                MediaDashSchema.CreateTables(fresh);
                MediaDashSchema.Migrate(fresh);
                Execute(fresh, "PRAGMA journal_mode = DELETE");
                using (var attach = fresh.CreateCommand())
                {
                    attach.CommandText = "ATTACH DATABASE @path AS damaged";
                    attach.Parameters.AddWithValue("@path", dbPath);
                    attach.ExecuteNonQuery();
                }

                var damagedTables = ReadTableNames(fresh, "damaged")
                    ?? throw new InvalidOperationException("none of the damaged database's tables could be read");
                foreach (var table in ReadTableNames(fresh, "main") ?? [])
                {
                    if (!damagedTables.Contains(table))
                    {
                        continue;
                    }

                    switch (CopyTable(fresh, table))
                    {
                        case CopyResult.Lost:
                            lost.Add(table);
                            break;
                        case CopyResult.Partial:
                            partial.Add(table);
                            break;
                    }
                }

                // Keep the damaged file's schema version so MediaDashSchema.Migrate re-runs any one-time
                // data fixes the copied rows still need. Unreadable: keep the current version.
                var oldVersion = TryReadUserVersion(fresh);
                Execute(fresh, "DETACH DATABASE damaged");
                if (oldVersion is int version && version >= 0 && version < MediaDashSchema.Version)
                {
                    Execute(fresh, "PRAGMA user_version = " + version.ToString(CultureInfo.InvariantCulture));
                }
            }

            if (FindProblem(rebuild) is { } stillBad)
            {
                throw new InvalidOperationException("the rebuilt database failed its own check: " + stillBad);
            }

            DeleteDatabaseFiles(dbPath);
            File.Move(rebuild, dbPath);
            return (lost, partial);
        }
        catch
        {
            TryDeleteDatabaseFiles(rebuild);
            throw;
        }
    }

    // CA2100: table and column names below come from sqlite_master / pragma_table_info of MediaDash's
    // own schema and are quoted with Quote(); every row value is bound as a parameter. No user text
    // reaches these SQL strings.
#pragma warning disable CA2100
    private static CopyResult CopyTable(SqliteConnection connection, string table)
    {
        var columns = CommonColumns(connection, table);
        if (columns.Count == 0)
        {
            return CopyResult.Lost;
        }

        var quoted = string.Join(", ", columns.Select(Quote));
        try
        {
            using var tx = connection.BeginTransaction();
            using (var bulk = connection.CreateCommand())
            {
                bulk.Transaction = tx;
                bulk.CommandText = "INSERT OR IGNORE INTO main." + Quote(table) + " (" + quoted + ") SELECT " + quoted + " FROM damaged." + Quote(table);
                bulk.ExecuteNonQuery();
            }

            tx.Commit();
            return CopyResult.Copied;
        }
        catch (SqliteException)
        {
            // The table is damaged somewhere. Copy row by row up to the damage instead.
        }

        var copied = 0;
        var complete = false;
        try
        {
            using var tx = connection.BeginTransaction();
            using var read = connection.CreateCommand();
            read.Transaction = tx;
            read.CommandText = "SELECT " + quoted + " FROM damaged." + Quote(table);
            using var insert = connection.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR IGNORE INTO main." + Quote(table) + " (" + quoted + ") VALUES (" + string.Join(", ", columns.Select((_, i) => "@p" + i.ToString(CultureInfo.InvariantCulture))) + ")";
            var parameters = columns.Select((_, i) => insert.Parameters.AddWithValue("@p" + i.ToString(CultureInfo.InvariantCulture), DBNull.Value)).ToArray();
            try
            {
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    for (var i = 0; i < parameters.Length; i++)
                    {
                        parameters[i].Value = reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i);
                    }

                    insert.ExecuteNonQuery();
                    copied++;
                }

                complete = true;
            }
            catch (SqliteException)
            {
                // Reached the damaged part; keep what was read before it.
            }

            tx.Commit();
        }
        catch (SqliteException)
        {
            return CopyResult.Lost;
        }

        return complete ? CopyResult.Copied : copied > 0 ? CopyResult.Partial : CopyResult.Lost;
    }

    private static List<string> CommonColumns(SqliteConnection connection, string table)
    {
        var target = ReadColumns(connection, "main", table);
        var source = ReadColumns(connection, "damaged", table);
        if (source is null)
        {
            // Column list unreadable: assume the damaged table has the target's columns and let the copy try.
            return target?.ToList() ?? [];
        }

        return (target ?? []).Where(source.Contains).ToList();
    }

    private static HashSet<string>? ReadColumns(SqliteConnection connection, string schema, string table)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT name FROM pragma_table_info(@table, @schema)";
            cmd.Parameters.AddWithValue("@table", table);
            cmd.Parameters.AddWithValue("@schema", schema);
            var columns = new HashSet<string>(StringComparer.Ordinal);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                columns.Add(reader.GetString(0));
            }

            return columns;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static HashSet<string>? ReadTableNames(SqliteConnection connection, string schema)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT name FROM " + schema + ".sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
            var names = new HashSet<string>(StringComparer.Ordinal);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                names.Add(reader.GetString(0));
            }

            return names;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static int? TryReadUserVersion(SqliteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA damaged.user_version";
            return Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

#pragma warning restore CA2100

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static void DeleteDatabaseFiles(string dbPath)
    {
        foreach (var path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static void TryDeleteDatabaseFiles(string dbPath)
    {
        try
        {
            DeleteDatabaseFiles(dbPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine("MediaDash could not remove a partial rebuild: " + ex.Message);
        }
    }
}
