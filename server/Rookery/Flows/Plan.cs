using System.Text.Json.Nodes;

namespace Rookery;

/// <summary>A new issue, or a reply on it, to a plan the developer approves; and what holds a run to that plan.</summary>
public static class Plan
{
    // the issue names a repo `with` does not list
    private const string NotListed = """
        This issue names `{repo}`, but Rookery can change only `{home}`: `.rookery/workflow.json` on `{base}` does not list it in `with`.

        **To change both repos:** {install}add it and merge, then reply on this issue.
        - In the portal: {url}/portal.html#workflow → pick `{name}` → drag `{short}` from the shelf onto **Repos** → open the pull request.
        - Or by hand on `{base}`: `.rookery/workflow.json` ⟶ `"with": {listed}`

        Your next reply re-plans with both repos. Approving the plan before that changes only `{name}`; the plan lists what `{short}` needs, for a person or for a later issue.
        <!-- rookery:with {repo} -->
        """;

    private const string NotInstalled = "install the Rookery App on `{repo}` (https://github.com/apps/{app}/installations/new), then ";

    private static readonly string First = Config.Prompt("plan.md");
    private static readonly string Reply = Config.Prompt("reply.md");
    private static readonly string NotMounted = Config.Prompt("not-mounted.md");

    /// <summary>Where the issue's plan.md, tasks.md and decisions.md live, and what the prompts call it: beside the
    /// worktree with local_plans on, else in it. Wherever they already are wins.</summary>
    public static (string Dir, string Name) Dir(Ctx c, string wt)
    {
        var (inside, outside) = (Path.Combine(wt, Config.PlanDir(c.N)), Path.Combine(Config.WtRoot(c.Repo), $"plans-{c.N}"));
        if (!Directory.Exists(outside) && (Directory.Exists(inside) || !Db.RepoSettings(c.Repo).LocalPlans))
            return (inside, Config.PlanDir(c.N));
        Worktrees.Shared(Config.WtRoot(c.Repo));
        Directory.CreateDirectory(outside);
        return (outside, Path.GetFullPath(outside));
    }

    /// <summary>Runs run with dir's tasks.md put back after it: beside the worktree, git cannot revert it.</summary>
    public static T Frozen<T>(string dir, Func<T> run)
    {
        var file = Path.Combine(dir, "tasks.md");
        var was = File.Exists(file) ? File.ReadAllBytes(file) : null;
        try
        {
            return run();
        }
        finally
        {
            if (was is not null)
                File.WriteAllBytes(file, was);
        }
    }

    /// <summary>Reverts every edit in wt outside keep (null: all of them), and names them. The prompts ask for it; this
    /// enforces it, so a long question-and-answer thread never piles up stray edits ahead of the task loop.</summary>
    public static List<string> Revert(Ctx c, string wt, string? keep = null)
    {
        var reverted = new List<string>();
        // -uall: plain --porcelain reports a first-ever plan as `?? agent-plans/`, which is not under keep and would go
        foreach (var raw in Py.SplitLines(Shell.Sh(["git", "status", "--porcelain", "-uall"], cwd: wt)))
        {
            // Sh() strips its output, so the first line has lost the space of a " M path" code: normalise, never index
            var line = Py.Strip(raw);
            var at = line.IndexOf(' ');
            var (code, path) = (line[..at], Py.Strip(line[at..]).Split(" -> ")[^1].Trim('"'));   // a rename reports both sides
            if (keep is not null && path.StartsWith(keep, StringComparison.Ordinal))
                continue;
            Shell.Log($"#{c.N} agent touched {path} — reverting");
            Shell.Sh(["git", .. code == "??" ? new[] { "clean", "-fdq" } : ["checkout"], "--", path], cwd: wt);
            reverted.Add(path);
        }
        return reverted;
    }

    /// <summary>Reverts the home's worktree and every companion's, whose paths read `repo:path`.</summary>
    public static List<string> RevertAll(Ctx c, string wt) =>
        [.. Revert(c, wt), .. Worktrees.MateWts(c).SelectMany(m => Revert(c, m.Wt).Select(p => $"{m.Mate.Repo}:{p}"))];

    public static void Run(Ctx c, string? title, string body, bool resume)
    {
        GitHub.SetPhase(c, "rookery:planning");
        var wt = Worktrees.Worktree(c);
        var mates = Worktrees.Mates(c);
        foreach (var m in mates)   // mounted for every issue: the planner decides whether the issue needs it
            Worktrees.Worktree(m, c);
        var name = Dir(c, wt).Name;
        var source = $"GitHub issue #{c.N}";   // the local CLI says "task #<n>" and "this machine"
        var prompt = resume ? Py.Format(Reply, ("source", source), ("body", body), ("d", name))
            : Py.Format(First, ("source", source), ("repo", c.Repo), ("title", title ?? ""), ("body", body), ("d", name),
                ("max", Config.Defaults.MaxTasks), ("box", "a Linux server"));
        if (Texts.Named(c.Repo, $"{title}\n{body}", mates.Select(m => m.Repo), Config.Repos.Keys) is { Count: > 0 } missing)
        {
            Notice(c, missing);
            var many = missing.Count > 1;
            prompt += "\n" + Py.Format(NotMounted, ("repos", string.Join(", ", missing.Select(r => $"`{r}`"))),
                ("them", many ? "them" : "it"), ("each", many ? "each of them" : "it"));
        }
        var (status, reply) = Claude.Run(c, prompt, resume: resume, slot: "plan");
        reply = Texts.Unasked(reply);
        // a plan beside the worktree: nothing in the worktree is the plan's
        Revert(c, wt, name == Config.PlanDir(c.N) ? name + "/" : null);
        foreach (var (_, mateWt) in Worktrees.MateWts(c))   // planning changes no companion
            Revert(c, mateWt);
        if (status == "plan-ready" && Texts.ReadTasks(Dir(c, wt).Dir).Count == 0)
        {
            // nothing to approve: an approve would open a PR with no commits, which gh refuses
            status = "questions";
            reply = Py.RStrip(reply.Replace("Reply `approve` to implement.", "")) + "\n\nThe plan has no tasks, so there is nothing to "
                + "approve. Reply to change the plan, or close the issue.";
        }
        GitHub.Comment(c, reply);
        GitHub.SetPhase(c, status == "questions" ? "rookery:awaiting-input" : "rookery:awaiting-approval");
    }

    /// <summary>NotListed on the issue, before the plan call, so it is there in seconds: once per repo per issue, since its
    /// hidden marker in an earlier comment is enough. No label, no claude call.</summary>
    // ponytail: any comment with the marker counts, not only the bot's; a copied marker only mutes a hint
    public static void Notice(Ctx c, List<string> repos)
    {
        var said = GitHub.Gh(c.Repo, ["issue", "view", $"{c.N}", "--json", "comments", "--jq", ".comments[].body"], check: false);
        var listed = Worktrees.Mates(c).Select(m => m.Repo).ToList();
        foreach (var r in repos.Where(r => !said.Contains($"<!-- rookery:with {r} -->")))
        {
            GitHub.Comment(c, Py.Format(NotListed, ("repo", r), ("home", c.Repo), ("base", c.Base), ("url", Config.PublicUrl),
                ("name", c.Repo.Split('/')[1]), ("short", r.Split('/')[1]),
                ("listed", Py.Dumps(new JsonArray([.. listed.Append(r).Select(x => (JsonNode)x)]))),
                ("install", Config.Repos.ContainsKey(r) ? "" : Py.Format(NotInstalled, ("repo", r), ("app", Config.Me.Replace("[bot]", ""))))));
            Db.Step(c.Repo, "named", ("repo", r));
        }
    }
}
