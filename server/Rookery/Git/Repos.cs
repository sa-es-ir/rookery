using System.Text.Json.Nodes;

namespace Rookery;

/// <summary>Which repos we serve, their clones, and when a clone or a worktree goes.</summary>
public static class Repos
{
    /// <summary>Rebuilds Config.Repos from every installation of the App: GitHub is the source of truth. Only the listing
    /// runs here, a few calls per installation: a repo already cloned is live at once, a new one is onboarded on its own
    /// queue, as an install event does, with its events queued behind it.</summary>
    public static void Sync()
    {
        // listed in parallel (a personal account is one installation each); Config.Repos is written here only
        var every = GitHub.ApiAll("/app/installations", GitHub.Jwt()).AsParallel().AsOrdered().WithDegreeOfParallelism(16).SelectMany(i =>
        {
            var token = (string)GitHub.Api("POST", $"/app/installations/{i["id"]}/access_tokens", GitHub.Jwt())["token"]!;
            return GitHub.ApiAll("/installation/repositories", token, "repositories");
        }).ToList();
        foreach (var r in every)
        {
            var (repo, into) = ((string)r["full_name"]!, (string)r["default_branch"]!);
            if (!Wanted(repo))
                continue;
            var cloned = Directory.Exists(Config.CloneDir(repo));
            Config.Repos[repo] = cloned ? into : "";   // "" until Onboard() has run: Steer() says "still cloning"
            if (!cloned)
                Flows.Submit(new("onboard", repo, Base: into));
        }
    }

    public static bool Wanted(string repo) =>
        !Config.Skip.Contains(repo) && (Config.Only.Count == 0 || Config.Only.Contains(repo));

    /// <summary>Makes repo live: clones it once, creates the labels, records its base branch.</summary>
    public static void Onboard(string repo, string? into = null)
    {
        into ??= (string)GitHub.Api("GET", $"/repos/{repo}", GitHub.Token(repo))["default_branch"]!;
        var path = Config.CloneDir(repo);
        if (!Directory.Exists(path))
        {
            Shell.Log($"{repo} cloning into {path}");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Shell.Sh(["git", "clone", "-q", $"https://github.com/{repo}.git", path], env: GitHub.Auth(repo));
        }
        foreach (var label in (string[])[.. GitHub.Phases, GitHub.Trigger, GitHub.ReviewLabel])
            GitHub.Gh(repo, ["label", "create", label, "--color", "5319e7"], check: false);
        Config.Repos[repo] = into;
        Shell.Log($"{repo} live, base {into}");
    }

    /// <summary>reference has commits on no remote-tracking ref: work that exists only here.</summary>
    public static bool Unpushed(string clone, string reference) =>
        Shell.Sh(["git", "rev-list", "-1", reference, "--not", "--remotes"], cwd: clone) != "";

    /// <summary>git makes object files read-only, and Windows will not delete those as they are.</summary>
    public static void RmTree(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(dir, "*", all))
                File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(dir, true);
    }

    /// <summary>The issue's PR is closed: its worktree has nothing left to do, nor have its companions'. Those are found on
    /// disk, in every repo of the owner, not from today's `with`: it may have changed since. Each is kept while it has
    /// unpushed commits.</summary>
    public static void DropWorktree(string repo, int n)
    {
        var home = new Ctx(repo, n, Config.CloneDir(repo), "");
        var owner = repo.Split('/')[0];
        foreach (var r in Config.Repos.Keys.Where(r => r != repo && r.Split('/')[0] == owner).Prepend(repo).ToList())
        {
            var tag = Worktrees.Tag(home, r == repo ? null : home);
            var (wt, clone, branch) = (Path.Combine(Config.WtRoot(r), tag), Config.CloneDir(r), $"feature/{tag}");
            if (!Directory.Exists(wt))
                continue;
            if (Unpushed(clone, branch))
            {
                Shell.Log($"{repo}#{n} {r} {branch} has unpushed commits — keeping {wt}");
                continue;
            }
            Shell.Sh(["git", "worktree", "remove", "--force", Path.GetFullPath(wt)], cwd: clone);
            var plans = Path.Combine(Config.WtRoot(repo), $"plans-{n}");
            if (r == repo && Directory.Exists(plans))   // a plan kept out of the repo goes with it
                RmTree(plans);
            Shell.Log($"{repo}#{n} removed worktree {wt}");
        }
    }

    /// <summary>repo left the installation: frees its clone and worktrees, unless that loses work.</summary>
    public static void Offboard(string repo)
    {
        var clone = Config.CloneDir(repo);
        if (!Directory.Exists(clone))
            return;
        var stuck = Py.SplitLines(Shell.Sh(["git", "worktree", "list", "--porcelain"], cwd: clone))
            .Where(l => l.StartsWith("branch ", StringComparison.Ordinal)).Select(l => l.Split(' ')[1]).Where(h => Unpushed(clone, h)).ToList();
        if (stuck.Count > 0)
        {
            Shell.Log($"{repo} NOT removed — unpushed commits on {string.Join(", ", stuck)}");
            return;
        }
        if (Directory.Exists(Config.WtRoot(repo)))
            RmTree(Config.WtRoot(repo));
        RmTree(clone);
        if (File.Exists(Config.MemoryFile(repo)))
            File.Delete(Config.MemoryFile(repo));
        foreach (var sessions in new[] { Config.CopilotHome(repo), Config.OpenCodeHome(repo) }.Where(Directory.Exists))
        {
            if (Config.RunAs != "")   // what is in it is that user's
                Shell.Sh([.. Shell.AsAgent("rm -rf \"$1\"/* \"$1\"/.[!.]*"), sessions]);
            RmTree(sessions);
        }
        using var con = Db.Open();
        con.Exec("DELETE FROM settings WHERE key = $1", $"repo:{repo}");
        Shell.Log($"{repo} removed {clone}, its worktrees, its notes and its settings");
    }
}
