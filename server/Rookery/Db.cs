using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Rookery;

/// <summary>A repo's portal settings: a settings row, `repo:&lt;owner/repo&gt;`; what it leaves out is this.</summary>
/// <param name="LocalPlans">plan.md, tasks.md and decisions.md beside the worktree.</param>
/// <param name="ReviewPrs">Review every same-repo PR once, when it is opened.</param>
public record RepoSettings(bool LocalPlans = true, bool ReviewPrs = false);

/// <summary>rookery.db, shared with agent.py until that is gone: no schema change. The usage behind the caps, the
/// run log, and what the portal stores.</summary>
public static class Db
{
    // runs: one row per claude call, for the caps. jobs/steps: one job per plan/implement, its steps in order.
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS runs (repo TEXT, day TEXT, usd REAL);
        CREATE TABLE IF NOT EXISTS jobs (id INTEGER PRIMARY KEY, repo TEXT, n INTEGER, act TEXT,
            title TEXT, started REAL, ended REAL, status TEXT);
        CREATE TABLE IF NOT EXISTS steps (job INTEGER, at REAL, what TEXT, detail TEXT);
        CREATE TABLE IF NOT EXISTS sessions (id TEXT PRIMARY KEY, login TEXT, repos TEXT,
            csrf TEXT, expires REAL);
        CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT);
        CREATE TABLE IF NOT EXISTS users (login TEXT PRIMARY KEY, first REAL, last REAL, logins INTEGER);
        CREATE TABLE IF NOT EXISTS keys (id INTEGER PRIMARY KEY, owner TEXT, provider TEXT,
            label TEXT, secret TEXT, last4 TEXT, added REAL, by TEXT);
        """;

    /// <summary>time.time()</summary>
    public static double Now => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

    /// <summary>A fresh connection per call: per-repo workers write from several threads.</summary>
    public static SqliteConnection Open()
    {
        Directory.CreateDirectory(Config.Workspace);
        var con = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Config.Workspace, "rookery.db"),
            Pooling = false,
        }.ToString());
        con.Open();
        con.Exec(Schema);
        return con;
    }

    /// <summary>Runs sql, its $1, $2… bound to args. The number of rows changed.</summary>
    public static int Exec(this SqliteConnection con, string sql, params object?[] args)
    {
        using var command = Command(con, sql, args);
        return command.ExecuteNonQuery();
    }

    /// <summary>The rows, each value a long, double, string or null.</summary>
    public static List<object?[]> Rows(this SqliteConnection con, string sql, params object?[] args)
    {
        using var command = Command(con, sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
            rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i))]);
        return rows;
    }

    public static RepoSettings RepoSettings(string repo)
    {
        using var con = Open();
        return con.Rows("SELECT value FROM settings WHERE key = $1", $"repo:{repo}") is [[string json]]
            ? JsonSerializer.Deserialize<RepoSettings>(json, Config.Json)! : new();
    }

    public static void Record(string repo, double usd)
    {
        using var con = Open();
        con.Exec("INSERT INTO runs VALUES ($1, $2, $3)", repo, Today(), usd);
    }

    /// <summary>repo's claude calls and dollars so far today, UTC.</summary>
    public static (long Runs, double Usd) Usage(string repo)
    {
        using var con = Open();
        var row = con.Rows("SELECT COUNT(*), COALESCE(SUM(usd), 0.0) FROM runs WHERE repo = $1 AND day = $2", repo, Today())[0];
        return ((long)row[0]!, (double)row[1]!);
    }

    /// <summary>Before every claude call, so a running implementation stops after the task it is on: that task is
    /// committed, and `approve` later resumes at the next one.
    /// ponytail: checked before the call, so one call can overshoot USD_CAP by its own cost.</summary>
    public static void CheckCaps(string repo)
    {
        if (Shell.Active.GetValueOrDefault(repo)?.Cancel is { } by)
            throw Shell.Cancelled(by);
        if (File.Exists(Config.Paused))
            throw new RookeryException($"Rookery is paused by the operator ({Path.GetFileName(Config.Paused)} file). Nothing ran.");
        var (runs, usd) = Usage(repo);
        if (runs >= Config.RunCap || usd >= Config.UsdCap)
        {
            throw new RookeryException($"{repo} hit its daily cap: {runs}/{Config.RunCap} runs, ${usd:F2}/${Config.UsdCap:F2} "
                + "today. It resets at 00:00 UTC; comment again after that to continue.");
        }
    }

    /// <summary>Opens a row in the run log and makes the job c.Repo's running one.</summary>
    public static void Begin(Ctx c, string act, string? title = null)
    {
        using var con = Open();
        var id = con.Rows("INSERT INTO jobs (repo, n, act, title, started, status) VALUES ($1, $2, $3, $4, $5, 'running') RETURNING id",
            c.Repo, c.N, act, title, Now)[0][0];
        Shell.Active[c.Repo] = new Job((long)id!);
    }

    /// <summary>Appends to repo's running job; outside a job (a dry-run helper, a test) a no-op. The values are copied: a caller may log one
    /// twice.</summary>
    public static void Step(string repo, string what, params (string Key, JsonNode? Value)[] detail)
    {
        if (!Shell.Active.TryGetValue(repo, out var job))
            return;
        using var con = Open();
        con.Exec("INSERT INTO steps VALUES ($1, $2, $3, $4)", job.Id, Now, what,
            Py.Dumps(new JsonObject(detail.Select(d => KeyValuePair.Create(d.Key, d.Value?.DeepClone())))));
    }

    /// <summary>Ends repo's running job as ok, failed or cancelled.</summary>
    public static void Finish(string repo, string status)
    {
        if (!Shell.Active.TryRemove(repo, out var job))
            return;
        using var con = Open();
        con.Exec("UPDATE jobs SET ended = $1, status = $2 WHERE id = $3", Now, status, job.Id);
        try
        {
            if (Directory.Exists(job.Plugin))
                Directory.Delete(job.Plugin, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // never fails the job over cleanup; startup clears whatever this leaves
        }
    }

    public static string Today() => DateTime.UtcNow.ToString("yyyy-MM-dd");

    private static SqliteCommand Command(SqliteConnection con, string sql, object?[] args)
    {
        var command = con.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < args.Length; i++)
            command.Parameters.AddWithValue($"${i + 1}", args[i] ?? DBNull.Value);
        return command;
    }
}
