using System.Security.Cryptography;
using Grepo.Core.Content;
using Grepo.Core.Store;
using Microsoft.Data.Sqlite;

namespace Grepo.Core.Tests;

public class DbProfilerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grepo-db-" + Guid.NewGuid().ToString("N")[..8]);
    public DbProfilerTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Sqlite_tables_columns_keys_rows_and_the_file_is_not_touched()
    {
        var p = Path.Combine(_dir, "cutwise.db");
        using (var c = new SqliteConnection($"Data Source={p};Pooling=false"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"pragma journal_mode = wal;
create table project(id integer primary key, name text not null);
create table cut(id integer primary key, project_id integer references project(id), length_in real);
insert into project(name) values ('a'), ('b');
insert into cut(project_id, length_in) values (1, 12.5), (1, 3), (2, 7);
create view long_cuts as select * from cut where length_in > 5;";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        foreach (var side in new[] { "-wal", "-shm" }) if (File.Exists(p + side)) File.Delete(p + side);
        var before = SHA256.HashData(File.ReadAllBytes(p));

        var pr = DbProfiler.Sqlite(p);
        Assert.Null(pr.Err);
        var cut = pr.Sheets.Single(s => s.Name == "cut");
        Assert.Equal(3, cut.Rows);
        Assert.Equal(new[] { ("id", "integer", "pk"), ("project_id", "integer", "fk → project.id"), ("length_in", "real", null) },
            cut.Columns.Select(x => (x.Name, x.Type, x.Key)));
        Assert.Contains(pr.Sheets, s => s.Name == "long_cuts (view)");
        Assert.False(pr.Sheets.Single(s => s.Name == "project").Columns[1].Nullable);

        SqliteConnection.ClearAllPools();
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(p)));          // read-only and immutable: unchanged
        Assert.False(File.Exists(p + "-wal") || File.Exists(p + "-shm") || File.Exists(p + "-journal"));
    }

    [Fact]
    public void A_dot_db_that_is_not_sqlite_is_reported_not_opened()
    {
        var p = Path.Combine(_dir, "Thumbs.db");
        File.WriteAllBytes(p, new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        Assert.Equal("not a SQLite database", DbProfiler.Sqlite(p).Err);
    }

    [Fact]
    public async Task Postgres_tables_from_the_catalog_with_keys()
    {
        var schema = "t_" + Guid.NewGuid().ToString("N")[..12];
        await using var store = new CatalogStore(schema: schema);
        await Database.Schemas.WaitAsync();
        try { await store.EnsureSchemaAsync(); }
        finally { Database.Schemas.Release(); }
        await using (var c = new Npgsql.NpgsqlConnection(CatalogStore.DefaultConnection + ";Pooling=false"))
        {
            await c.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand($@"create table {schema}.station(id int primary key, name text not null);
create table {schema}.reading(id bigint primary key, station_id int references {schema}.station(id), psig double precision);", c);
            await cmd.ExecuteNonQueryAsync();
        }
        try
        {
            var pr = await DbProfiler.PostgresAsync(CatalogStore.DefaultConnection + ";Pooling=false");
            Assert.Null(pr.Err);
            var reading = pr.Sheets.Single(s => s.Name == schema + ".reading");
            Assert.True(reading.RowsEstimated);
            Assert.Equal(new[] { ("id", "bigint", "pk"), ("station_id", "integer", "fk → station.id"), ("psig", "double precision", null) },
                reading.Columns.Select(x => (x.Name, x.Type, x.Key)));
        }
        finally
        {
            await using var c = new Npgsql.NpgsqlConnection(CatalogStore.DefaultConnection + ";Pooling=false");
            await c.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand($"drop schema if exists {schema} cascade", c);
            await Database.Schemas.WaitAsync();
            try { await cmd.ExecuteNonQueryAsync(); }
            finally { Database.Schemas.Release(); }
        }
    }
}
