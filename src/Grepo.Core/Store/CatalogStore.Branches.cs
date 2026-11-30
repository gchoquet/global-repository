using Grepo.Core.Code;
using Npgsql;

namespace Grepo.Core.Store;

/// <summary>Branch report over the catalogued git repositories (roadmap phase 5b): read-only, computed on request.</summary>
public sealed partial class CatalogStore
{
    private const string BranchesSchemaSql = @"
create table if not exists branch_report(id int primary key check (id = 1), body jsonb not null, computed_at timestamptz not null);";

    /// <summary>
    /// The stored report (computed by the watcher's change check, about 40 s over every repository: four git processes
    /// each), or a fresh one when none is stored, it is older than <paramref name="maxAge"/>, or one repository is asked.
    /// </summary>
    public async Task<(IReadOnlyList<RepoBranches> Repos, DateTime ComputedAt)> StoredBranchesAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        await using (var c = await _ds.OpenConnectionAsync(ct))
        await using (var cmd = new NpgsqlCommand("select body::text, computed_at from branch_report where id = 1", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            if (await r.ReadAsync(ct) && DateTime.UtcNow - r.GetDateTime(1).ToUniversalTime() < maxAge)
                return (System.Text.Json.JsonSerializer.Deserialize<List<RepoBranches>>(r.GetString(0), WebJson) ?? new(), r.GetDateTime(1));
        return (await RefreshBranchesAsync(ct), DateTime.UtcNow);
    }

    /// <summary>Computes the report over every repository and stores it (the watcher's change check calls this).</summary>
    public async Task<IReadOnlyList<RepoBranches>> RefreshBranchesAsync(CancellationToken ct = default)
    {
        var all = await BranchesAsync(null, onlyActions: true, ct);
        await using var c = await _ds.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(@"insert into branch_report(id, body, computed_at) values (1, @b::jsonb, now())
on conflict (id) do update set body = excluded.body, computed_at = excluded.computed_at", c);
        cmd.Parameters.AddWithValue("b", System.Text.Json.JsonSerializer.Serialize(all, WebJson));
        await cmd.ExecuteNonQueryAsync(ct);
        return all;
    }

    /// <summary>
    /// Every git repository partition (or one), each with its branches and recommended actions, computed now. With
    /// <paramref name="onlyActions"/>, repositories and branches with nothing to do are left out.
    /// </summary>
    public async Task<IReadOnlyList<RepoBranches>> BranchesAsync(string? repo = null, bool onlyActions = true, CancellationToken ct = default)
    {
        var repos = new List<string>();
        await using (var c = await _ds.OpenConnectionAsync(ct))
        await using (var cmd = new NpgsqlCommand("select path from code_repo where kind = 'git' order by path", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) repos.Add(r.GetString(0));
        if (repo != null)
        {
            var want = Path.GetFullPath(repo).TrimEnd(Path.DirectorySeparatorChar);
            repos = repos.Where(p => p.Equals(want, StringComparison.OrdinalIgnoreCase)).ToList();
            if (repos.Count == 0) throw new ArgumentException($"not a catalogued git repository: {repo}");
        }
        var results = new RepoBranches[repos.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, repos.Count), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            (i, _) => { results[i] = BranchReport.For(repos[i]); return ValueTask.CompletedTask; });
        if (!onlyActions) return results;
        return results
            .Select(r => r with { Branches = r.Branches.Where(b => b.Severity != "ok").ToList() })
            .Where(r => r.Err != null || r.RepoActions.Count > 0 || r.Branches.Count > 0)
            .OrderBy(r => r.Branches.Any(b => b.Severity == "risk") || r.RepoActions.Any(a => a.StartsWith("risk", StringComparison.Ordinal)) ? 0 : 1)
            .ThenBy(r => r.Repo, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
