using System.Text;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Grepo.Core.Content;

/// <summary>
/// What a database holds, without its rows (spec 4p): tables with columns (type, nullable, primary and foreign keys) and
/// row counts, as <see cref="SheetProfile"/>s so spreadsheets and tables answer the same question. Read-only:
/// - SQLite files are opened read-only and immutable (no lock, no journal or WAL file written, nothing changed), after
///   their 16-byte header says SQLite (".db" is mostly Thumbs.db).
/// - A PostgreSQL database is read from its system catalog only (pg_class, pg_attribute, pg_constraint); row counts are
///   the planner's estimates, so no table is scanned. No credential is stored in the catalog: the connection uses the
///   caller's login and pgpass.
/// </summary>
public static class DbProfiler
{
    public const int Version = 1;
    public const int MaxTables = 500;
    public static readonly IReadOnlySet<string> SqliteExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".sqlite", ".sqlite3", ".db" };
    private static readonly byte[] SqliteMagic = Encoding.ASCII.GetBytes("SQLite format 3\0");

    public static DataProfile Sqlite(string path)
    {
        try
        {
            var head = new byte[16];
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (fs.ReadAtLeast(head, 16, throwOnEndOfStream: false) < 16 || !head.AsSpan().SequenceEqual(SqliteMagic))
                    return Fail("not a SQLite database");
            var uri = new Uri(path).AbsoluteUri + "?immutable=1";
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = uri, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            c.Open();
            var tables = new List<(string Name, bool View)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "select name, type = 'view' from sqlite_master where type in ('table','view') and name not like 'sqlite_%' order by name";
                using var r = cmd.ExecuteReader();
                while (r.Read()) tables.Add((r.GetString(0), r.GetBoolean(1)));
            }
            var sheets = new List<SheetProfile>();
            foreach (var (name, view) in tables.Take(MaxTables))
            {
                var q = "\"" + name.Replace("\"", "\"\"") + "\"";
                var fks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = $"pragma foreign_key_list({q})";
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) fks[r.GetString(3)] = $"fk → {r.GetString(2)}.{(r.IsDBNull(4) ? "?" : r.GetString(4))}";
                }
                var cols = new List<ColumnProfile>();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = $"pragma table_info({q})";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var col = r.GetString(1);
                        var key = r.GetInt32(5) > 0 ? "pk" : fks.GetValueOrDefault(col);
                        cols.Add(new ColumnProfile(col, r.IsDBNull(2) || r.GetString(2).Length == 0 ? "any" : r.GetString(2).ToLowerInvariant(),
                            null, 0, Key: key, Nullable: r.GetInt32(3) == 0 && key != "pk"));
                    }
                }
                long rows = 0;
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = $"select count(*) from {q}";
                    cmd.CommandTimeout = 60;
                    try { rows = (long)cmd.ExecuteScalar()!; } catch (SqliteException) { rows = -1; }
                }
                sheets.Add(new SheetProfile(view ? name + " (view)" : name, (int)Math.Min(rows, int.MaxValue), null, cols));
            }
            return new DataProfile(sheets, Array.Empty<string>(), sheets.Count == 0 ? "no tables" : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Fail("read: " + e.Message); }
        catch (SqliteException e) { return Fail("sqlite: " + e.SqliteErrorCode); }
    }

    /// <summary>Tables of one PostgreSQL database from its system catalog: no table is read, row counts are estimates.</summary>
    public static async Task<DataProfile> PostgresAsync(string connectionString, CancellationToken ct = default)
    {
        try
        {
            await using var c = new NpgsqlConnection(connectionString);
            await c.OpenAsync(ct);
            var tables = new Dictionary<uint, (string Schema, string Name, long Rows, List<ColumnProfile> Cols)>();
            await using (var cmd = new NpgsqlCommand(@"
select c.oid, n.nspname, c.relname, greatest(c.reltuples, 0)::bigint
from pg_class c join pg_namespace n on n.oid = c.relnamespace
where c.relkind in ('r', 'p', 'v', 'm') and n.nspname not in ('pg_catalog', 'information_schema') and n.nspname not like 'pg_toast%'
order by n.nspname, c.relname limit @n", c))
            {
                cmd.Parameters.AddWithValue("n", MaxTables);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) tables[r.GetFieldValue<uint>(0)] = (r.GetString(1), r.GetString(2), r.GetInt64(3), new List<ColumnProfile>());
            }
            await using (var cmd = new NpgsqlCommand(@"
select a.attrelid, a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull,
  (select case when k.contype = 'p' then 'pk' else 'fk → ' || f.relname || '.' || fa.attname end
   from pg_constraint k left join pg_class f on f.oid = k.confrelid
     left join pg_attribute fa on fa.attrelid = k.confrelid and fa.attnum = k.confkey[array_position(k.conkey, a.attnum)]
   where k.conrelid = a.attrelid and k.contype in ('p', 'f') and a.attnum = any(k.conkey) order by k.contype desc limit 1)
from pg_attribute a where a.attrelid = any(@ids) and a.attnum > 0 and not a.attisdropped order by a.attrelid, a.attnum", c))
            {
                cmd.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Oid) { Value = tables.Keys.ToArray() });
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    tables[r.GetFieldValue<uint>(0)].Cols.Add(new ColumnProfile(r.GetString(1), r.GetString(2), null, 0,
                        Key: r.IsDBNull(4) ? null : r.GetString(4), Nullable: !r.GetBoolean(3)));
            }
            var sheets = tables.Values.Select(t => new SheetProfile(t.Schema == "public" ? t.Name : t.Schema + "." + t.Name,
                (int)Math.Min(t.Rows, int.MaxValue), null, t.Cols, RowsEstimated: true)).ToList();
            return new DataProfile(sheets, Array.Empty<string>(), sheets.Count == 0 ? "no tables" : null);
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException) { return Fail("postgres: " + e.Message); }
    }

    private static DataProfile Fail(string err) => new(Array.Empty<SheetProfile>(), Array.Empty<string>(), err);
}
