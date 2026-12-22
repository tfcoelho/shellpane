using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Shellpane.Core.Storage;

/// <summary>A row: column name → long, double, string or null.</summary>
public sealed class Row : Dictionary<string, object?>
{
    public string? Text(string column) => TryGetValue(column, out var v) ? v as string : null;
    public long? Int(string column) => TryGetValue(column, out var v) && v is long l ? l : null;
}

public sealed class DatabaseException : Exception
{
    public DatabaseException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// A small wrapper over SQLite. Every statement uses bound parameters, never string interpolation.
/// Serialised by a lock: one connection, used from any thread. The schema is the Mac app's, embedded from db/.
/// </summary>
public sealed class Database : IDisposable
{
    readonly SqliteConnection _connection;
    readonly object _lock = new();

    /// <summary>Opens (creating if needed) and migrates. Pass ":memory:" for tests.</summary>
    public Database(string path) : this(path, Migrations.All) { }

    internal Database(string path, IReadOnlyList<string> migrations)
    {
        Path = path;
        if (path != ":memory:")
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
        _connection = new SqliteConnection(builder.ToString());
        try
        {
            _connection.Open();
            Execute("PRAGMA foreign_keys = ON");
            if (path != ":memory:")
            {
                Query("PRAGMA journal_mode = WAL");
                // With WAL this can't corrupt the file; it only skips waiting for the disk after each small change
                // (a line in the activity log, a setting), which happens on the UI thread.
                Execute("PRAGMA synchronous = NORMAL");
            }
            Migrate(migrations);
        }
        catch (SqliteException e)
        {
            _connection.Dispose();
            throw new DatabaseException($"Database error {e.SqliteErrorCode}: {e.Message}", e);
        }
    }

    public string Path { get; }

    /// <summary>%APPDATA%\Shellpane\shellpane.sqlite, or $SHELLPANE_DATA_DIR for development and demos.</summary>
    public static string DefaultPath()
    {
        var dir = Environment.GetEnvironmentVariable("SHELLPANE_DATA_DIR");
        if (!string.IsNullOrEmpty(dir)) return System.IO.Path.Combine(dir, "shellpane.sqlite");
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return System.IO.Path.Combine(appData, "Shellpane", "shellpane.sqlite");
    }

    public void Dispose() => _connection.Dispose();

    public int SchemaVersion => (int)(Query("PRAGMA user_version").FirstOrDefault()?.Int("user_version") ?? 0);

    void Migrate(IReadOnlyList<string> migrations)
    {
        var current = SchemaVersion;
        if (current >= migrations.Count) return;
        Transaction(() =>
        {
            for (var i = current; i < migrations.Count; i++) ExecScript(migrations[i]);
            ExecScript($"PRAGMA user_version = {migrations.Count}");
        });
    }

    void ExecScript(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Transaction(Action body) => Transaction(() => { body(); return 0; });

    public T Transaction<T>(Func<T> body)
    {
        lock (_lock)
        {
            ExecScript("BEGIN IMMEDIATE");
            try
            {
                var result = body();
                ExecScript("COMMIT");
                return result;
            }
            catch
            {
                try { ExecScript("ROLLBACK"); } catch { }
                throw;
            }
        }
    }

    public void Execute(string sql, params object?[] parameters) => Query(sql, parameters);

    public List<Row> Query(string sql, params object?[] parameters)
    {
        lock (_lock)
        {
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = sql;
                for (var i = 0; i < parameters.Length; i++)
                {
                    var value = parameters[i] switch
                    {
                        null => DBNull.Value,
                        bool b => b ? 1L : 0L,
                        int n => (long)n,
                        var v => v,
                    };
                    cmd.Parameters.AddWithValue("$p" + (i + 1), value);
                }
                // Positional "?" placeholders, as in the Mac app's SQL, become $p1, $p2…
                cmd.CommandText = NumberPlaceholders(sql);
                using var reader = cmd.ExecuteReader();
                var rows = new List<Row>();
                while (reader.Read())
                {
                    var row = new Row();
                    for (var c = 0; c < reader.FieldCount; c++)
                        row[reader.GetName(c)] = reader.IsDBNull(c) ? null : reader.GetValue(c);
                    rows.Add(row);
                }
                return rows;
            }
            catch (SqliteException e)
            {
                throw new DatabaseException($"Database error {e.SqliteErrorCode}: {e.Message}", e);
            }
        }
    }

    /// <summary>Replaces each "?" outside string literals with $p1, $p2…</summary>
    internal static string NumberPlaceholders(string sql)
    {
        var sb = new System.Text.StringBuilder(sql.Length + 16);
        var n = 0;
        var inString = false;
        foreach (var c in sql)
        {
            if (c == '\'') inString = !inString;
            if (c == '?' && !inString) sb.Append("$p").Append(++n);
            else sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>The Mac app's db/schema.sql and db/migrations/*.sql, embedded at build time.</summary>
internal static class Migrations
{
    public static readonly IReadOnlyList<string> All = Load();

    static List<string> Load()
    {
        var asm = Assembly.GetExecutingAssembly();
        var list = new List<string>();
        for (var v = 1; ; v++)
        {
            using var stream = asm.GetManifestResourceStream($"migrations/v{v}.sql");
            if (stream == null) break;
            using var reader = new StreamReader(stream);
            list.Add(reader.ReadToEnd());
        }
        return list;
    }
}
