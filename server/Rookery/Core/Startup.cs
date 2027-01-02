using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;

namespace Rookery;

/// <summary>The service: what a restart has to put right, then the webhook until SIGTERM.</summary>
public static class Startup
{
    private static readonly string Interrupted = "Agent error: Rookery restarted while this job was running, so the job stopped. "
        + "The tasks that finished are committed. Comment `approve` to continue at the next task, "
        + $"or mention @{Config.AgentUser} again to repeat the follow-up.";

    public static void Serve()
    {
        Repos.Sync();
        Recover();
        foreach (var warning in Warnings())
            Shell.Log(warning);
        using var app = Server.Listen(Config.Host, Config.Port);
        Shell.Log($"listening on {(Config.Host == "" ? "*" : Config.Host)}:{Config.Port} for "
            + $"{(Config.Repos.IsEmpty ? "no repos yet" : string.Join(", ", Config.Repos.Keys.Order(StringComparer.Ordinal)))} "
            + $"(bot user: {Config.Me}, UI at {Config.PublicUrl}/)");
        app.WaitForShutdown();
    }

    /// <summary>A job still "running" in the log died with the previous process.</summary>
    public static void Recover()
    {
        List<object?[]> dead;
        using (var con = Db.Open())
        {
            dead = con.Rows("UPDATE jobs SET status = 'interrupted', ended = $1 WHERE status = 'running' RETURNING repo, n, act", Db.Now);
            // once: people signed in before the users table existed, from their live (or unswept) sessions
            con.Exec("INSERT OR IGNORE INTO users SELECT login, MIN(expires) - $1, MAX(expires) - $1, COUNT(*) FROM sessions GROUP BY login", Auth.Ttl);
        }
        // its phase label outlived it: rookery:implementing takes no `approve`, so the issue would sit there for good.
        // rookery:error does, and resumes at the first unticked task
        foreach (var row in dead)
        {
            if (row is not [string repo, long n, "implement" or "follow-up"] || !Config.Repos.ContainsKey(repo))
                continue;
            try
            {
                var c = Config.Ctx(repo, (int)n);
                GitHub.Comment(c, Interrupted);
                GitHub.SetPhase(c, "rookery:error");
            }
            catch (Exception e)
            {
                Shell.Log($"{repo}#{n} interrupted, could not say so: {e.Message}");
            }
        }
        try
        {
            var plugins = Path.Combine(Config.Workspace, "plugins");   // and its plugin directory
            if (Directory.Exists(plugins))
                Repos.RmTree(plugins);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Shell.Log($"could not clear the old plugin directories: {e.Message}");
        }
    }

    /// <summary>Settings that will fail someone's jobs. An override whose key has left .env never falls back.</summary>
    public static List<string> Warnings()
    {
        var all = new List<string>();
        using var con = Db.Open();
        foreach (var row in con.Rows("SELECT key, value FROM settings WHERE key LIKE 'provider%'"))
        {
            var (key, name) = ((string)row[0]!, (string)row[1]!);
            if (!Providers.Ready(name))
            {
                all.Add($"{key} is {name}, which cannot run ({Config.Defaults.Providers.GetValueOrDefault(name)?.Key ?? "unknown provider"}): "
                    + "its jobs will fail until the key is back in .env or the admin page changes it");
            }
            else if (name == "claude" && key.Split(':', 2) is [_, var owner] && !Config.Own.Contains(owner.ToLowerInvariant()))
            {
                all.Add($"{key} is claude, but that owner is not in OWN: its jobs fail until the owner selects a key or the admin page changes it");
            }
        }
        foreach (var row in con.Rows("SELECT DISTINCT value FROM settings WHERE key LIKE 'harness%' OR key LIKE 'pick:%'"))
        {
            if (row[0] is string harness && !Providers.Installed(harness))
                all.Add($"the harness is {harness} for some owners, but the {harness} CLI is not installed for the agent's user: their jobs will fail");
        }
        if (Config.KeySecret == "" && con.Rows("SELECT COUNT(*) FROM keys")[0][0] is long and > 0 and var n)
            all.Add($"KEY_SECRET is not set: {n} owner keys cannot be read, and their owners' jobs will fail");
        if (Config.ClientId == "" || Config.ClientSecret == "")
            all.Add("CLIENT_ID/CLIENT_SECRET unset — the webhook works, sign-in to the UI will not");
        return all;
    }
}
