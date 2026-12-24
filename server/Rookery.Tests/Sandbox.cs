using System.Text.Json.Nodes;
using Rookery;

/// <summary>Real git repos to run a job on, and what a job left in the run log.</summary>
internal static class Sandbox
{
    public static ShCall Real { get; } = Shell.Sh;

    public static string Git(string cwd, params string[] args) => Real(["git", .. args], cwd: cwd);

    /// <summary>A bare origin, a maintainer's clone that merges to main (returned), and Rookery's clone.</summary>
    public static string Remote(string repo, Dictionary<string, string?> files)
    {
        var name = repo.Replace('/', '_');
        var (origin, maintainer) = (Path.Combine(Config.Workspace, name + ".git"), Path.Combine(Config.Workspace, name + "-up"));
        Directory.CreateDirectory(Path.Combine(Config.Workspace, "repos"));
        Git(Config.Workspace, "init", "-q", "--bare", "-b", "main", origin);
        Git(Config.Workspace, "clone", "-q", origin, maintainer);
        Git(maintainer, "config", "user.email", "t@t");
        Git(maintainer, "config", "user.name", "t");
        Merge(maintainer, files);
        Git(Config.Workspace, "clone", "-q", origin, Config.CloneDir(repo));
        Git(Config.CloneDir(repo), "config", "user.email", "t@t");
        Git(Config.CloneDir(repo), "config", "user.name", "t");
        return maintainer;
    }

    public static void Merge(string maintainer, Dictionary<string, string?> files)
    {
        foreach (var (name, text) in files)
        {
            var file = Path.Combine(maintainer, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (text is null)
                File.Delete(file);
            else
                Py.WriteText(file, text);
        }
        Git(maintainer, "add", "-A");
        Git(maintainer, "commit", "-q", "--allow-empty", "-m", "x");
        Git(maintainer, "push", "-q", "origin", "HEAD:main");
    }

    public static string Result(string text, double usd = 0) => new JsonObject { ["result"] = text, ["total_cost_usd"] = usd }.ToJsonString();

    public static string After(string[] argv, string flag) => argv[Array.IndexOf(argv, flag) + 1];

    public static JsonNode Logged(long job, string what)
    {
        using var con = Db.Open();
        return Py.Loads((string)con.Rows("SELECT detail FROM steps WHERE job = $1 AND what = $2 ORDER BY rowid DESC", job, what)[0][0]!)!;
    }

    public static void Setting(string key, string? value)
    {
        using var con = Db.Open();
        con.Exec("DELETE FROM settings WHERE key = $1", key);
        if (value is not null)
            con.Exec("INSERT INTO settings VALUES ($1, $2)", key, value);
    }
}
