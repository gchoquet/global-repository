using Npgsql;

namespace Grepo.Core.Store;

/// <summary>Who holds the index lock, since when (for the health warning: a manual run waits while it is held).</summary>
public sealed record IndexLockHolder(string Holder, DateTime Since, int Pid);

public sealed partial class CatalogStore
{
    // One indexer at a time across processes (the watcher, a manual `grepo index`, `grepo code index`): a session-level
    // advisory lock held on its own connection. Readers (search, MCP) never take it and never wait.
    private const long IndexLockKey = 0x6772_6570_6F49_4458;          // "grepoIDX"
    private const string LockLabel = "grepo index lock: ";

    private sealed class IndexLock(NpgsqlConnection c) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var cmd = new NpgsqlCommand("select pg_advisory_unlock(@k)", c);
                cmd.Parameters.AddWithValue("k", IndexLockKey);
                await cmd.ExecuteScalarAsync();
            }
            finally { await c.DisposeAsync(); }
        }
    }

    /// <summary>
    /// Waits for the index lock (or returns null after <paramref name="wait"/>); dispose to release it. The holding
    /// connection is labelled with the process and the time, so the health check can say who holds it and since when.
    /// </summary>
    public async Task<IAsyncDisposable?> AcquireIndexLockAsync(TimeSpan wait, CancellationToken ct = default)
    {
        var c = await _ds.OpenConnectionAsync(ct);
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            await using (var cmd = new NpgsqlCommand("select pg_try_advisory_lock(@k)", c))
            {
                cmd.Parameters.AddWithValue("k", IndexLockKey);
                if ((bool)(await cmd.ExecuteScalarAsync(ct))!)
                {
                    var who = string.Join(' ', Environment.GetCommandLineArgs().Skip(1).Take(2));
                    await using (var label = new NpgsqlCommand("select set_config('application_name', @l, false)", c))
                    {
                        label.Parameters.AddWithValue("l", $"{LockLabel}{(who.Length > 0 ? who : "grepo")}|{DateTime.UtcNow:O}");
                        await label.ExecuteScalarAsync(ct);
                    }
                    return new IndexLock(c);
                }
            }
            if (DateTime.UtcNow >= until) { await c.DisposeAsync(); return null; }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    /// <summary>The current holder of the index lock, from the labelled connection; null when nobody holds it.</summary>
    public async Task<IndexLockHolder?> IndexLockHolderAsync(CancellationToken ct = default)
    {
        await using var c = await _ds.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(@"
select a.application_name, a.pid from pg_locks l join pg_stat_activity a on a.pid = l.pid
where l.locktype = 'advisory' and l.granted and a.application_name like @p limit 1", c);
        cmd.Parameters.AddWithValue("p", LockLabel + "%");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var label = r.GetString(0)[LockLabel.Length..];
        var bar = label.LastIndexOf('|');
        var since = bar > 0 && DateTime.TryParse(label[(bar + 1)..], null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.UtcNow;
        return new IndexLockHolder(bar > 0 ? label[..bar] : label, since, r.GetInt32(1));
    }
}
