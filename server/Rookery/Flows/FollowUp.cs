using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>A mention on the issue once its draft PR is open, or on that PR: an answer, or a change on feature/issue-&lt;n&gt; that goes
/// through the checks and the review again, as approving again does.</summary>
public static class FollowUp
{
    private const string NoPr = "This issue has no open pull request, so there is nothing to follow up on. Open a new issue for further work.";
    private const string PrClosed = "This pull request is not open, so there is nothing to follow up on. Open a new issue for further work.";

    private static readonly string Empty = $"Mention `@{Config.AgentUser}` with what to change or what to answer. For example: "
        + $"`@{Config.AgentUser} pull the latest from the base branch and resolve the conflicts`.";

    private static readonly string Prompt = Config.Prompt("follow-up.md");
    private static readonly string Merged = Config.Prompt("follow-merged.md");
    private static readonly string Conflicts = Config.Prompt("follow-conflicts.md");

    /// <summary>The worktree at its branch's head on GitHub, not the local branch: a person may have pushed to it since.
    /// Re-added there when missing, moved up --ff-only, never reset: Worktree()'s -B would reset it to base. A
    /// companion's branch is on GitHub only once a run committed there; until then it is Worktree()'s, from base.</summary>
    public static string AtHead(Ctx c, Ctx? home = null)
    {
        var tag = Worktrees.Tag(c, home);
        var (branch, wt) = ($"feature/{tag}", Path.Combine(Config.WtRoot(c.Repo), tag));
        bool Has(string reference) => Shell.Sh(["git", "rev-parse", "--verify", "--quiet", reference], cwd: c.Path, check: false) != "";
        Steering.Fetch(c.Repo, c.Path, branch, check: home is null);   // a companion's branch not on GitHub yet is no error
        if (home is not null && !Has($"refs/remotes/origin/{branch}"))
            return Worktrees.Worktree(c, home);
        if (!Directory.Exists(wt))
        {
            Worktrees.Shared(Config.WtRoot(c.Repo));
            Shell.Sh(["git", "worktree", "prune"], cwd: c.Path);
            var at = Path.GetFullPath(wt);
            string[] args = Has($"refs/heads/{branch}") ? [at, branch] : ["-b", branch, at, $"origin/{branch}"];
            Shell.Sh(["git", "worktree", "add", .. args], cwd: c.Path);
            Worktrees.Sealed(wt);
        }
        Shell.Sh(["git", "merge", "--abort"], cwd: wt, check: false);   // a cancelled follow-up's merge, else nothing
        try
        {
            Shell.Sh(["git", "merge", "--ff-only", $"origin/{branch}"], cwd: wt);
        }
        catch (RookeryException e)
        {
            throw new RookeryException($"{branch} here and on GitHub have both moved, and Rookery never force-pushes:\n\n{e.Message}");
        }
        return wt;
    }

    /// <summary>The agent says which it was (follow_verdicts); the worktree holds it to that. The orchestrator brings the
    /// PR's head and base in, checks the conflicts are gone, and commits.</summary>
    public static void Run(Ctx c, long? comment, string note)
    {
        if (comment is { } id)
            GitHub.Eyes(c, $"issues/comments/{id}");
        if (note == "")
        {
            GitHub.Comment(c, Empty);
            return;
        }
        var branch = $"feature/issue-{c.N}";
        var seen = GitHub.Gh(c.Repo, ["pr", "view", c.Pr is { } n ? $"{n}" : branch, "--json", "state,url,mergeable,mergeStateStatus"], check: false);
        var pr = Py.Loads(seen == "" ? "{}" : seen)!;
        if ((string?)pr["state"] != "OPEN")   // merged, closed or never opened; after a merge the worktree is gone too
        {
            GitHub.Comment(c, c.Pr is null ? NoPr : PrClosed);
            return;
        }
        var wt = AtHead(c);
        foreach (var m in Worktrees.Mates(c))
            AtHead(m, c);
        var (merge, conflicts) = MergeBase(c, wt, pr, note);
        var (dir, plan) = Plan.Dir(c, wt);
        string status, said;
        var where = c.Pr is null ? "issue" : "pull request";
        try
        {
            (status, said) = Plan.Frozen(dir, () => Claude.Run(c, Py.Format(Prompt,   // no tasks added, so every tick still reduces the open count
                ("source", $"GitHub issue #{c.N}"), ("handoff", $"its draft pull request\n{pr["url"]} is open"),
                ("who", $"Someone with write access commented on the {where}"), ("since", $"origin/{c.Base}"),
                ("posts", $"posts that text on the {where}"), ("d", plan), ("base", c.Base), ("note", note), ("merge", merge)),
                key: "follow-up", perJob: true, wt: wt));
            Hold(status, said, wt, conflicts);
        }
        catch
        {
            // nothing half-merged or half-done stays for the next follow-up to commit
            Shell.Sh(["git", "merge", "--abort"], cwd: wt, check: false);
            Plan.RevertAll(c, wt);
            throw;
        }
        if (status == "changed")
        {
            // the merge commit carries the resolution
            var merging = Shell.Sh(["git", "rev-parse", "--verify", "--quiet", "MERGE_HEAD"], cwd: wt, check: false) != "";
            var trees = Worktrees.MateWts(c).Select(m => m.Wt).Prepend(wt);
            if (merging || trees.Any(t => Shell.Sh(["git", "status", "--porcelain"], cwd: t) != ""))   // else no diff at all: an answer after all
                Implement.CommitAll(c, wt, $"#{c.N} follow-up: {Py.Head(string.Join(' ', Py.Split(Py.SplitLines(note)[0])), 60)}", merge: merging);
        }
        else if (Plan.RevertAll(c, wt) is { Count: > 0 } reverted)   // an answer changes nothing
        {
            Db.Step(c.Repo, "reverted", ("paths", Py.List(reverted)));
            said += $"\n\n_Rookery reverted the edits to {string.Join(", ", reverted)}: an answer changes nothing._";
        }
        // unpushed, not this run's: a commit an earlier failed follow-up left is published now
        if (Shell.Sh(["git", "rev-parse", "HEAD"], cwd: wt) == Shell.Sh(["git", "rev-parse", $"origin/{branch}"], cwd: wt)
            && !Worktrees.MateWts(c).Any(m => Repos.Unpushed(m.Wt, "HEAD")))
        {
            GitHub.Comment(c, said);
            return;
        }
        Implement.Publish(c, wt, [$"## 🤖 Follow-up\n\n> {note.Replace("\n", "\n> ")}\n\n{said}"], said);
    }

    // Base comes in only when the PR needs it, or the note names it: a question stays a question. What the prompt says
    // about it, and the conflicted files, whose merge is left in progress.
    // ponytail: GitHub's view, UNKNOWN for a while after a push to base; a local `git merge-tree --write-tree` if that bites.
    private static (string Merge, List<string> Conflicts) MergeBase(Ctx c, string wt, JsonNode pr, string note)
    {
        Steering.Fetch(c.Repo, c.Path, c.Base);
        if ((string?)pr["mergeable"] != "CONFLICTING" && (string?)pr["mergeStateStatus"] != "BEHIND"
            && !Regex.IsMatch(note, $@"(?<![\w/-]){Regex.Escape(c.Base)}(?![\w/-])", RegexOptions.IgnoreCase))
            return ("", []);
        var before = Shell.Sh(["git", "rev-parse", "HEAD"], cwd: wt);
        List<string> conflicts = [];
        try
        {
            Shell.Sh(["git", "merge", "--no-ff", "--no-edit", "-m", $"#{c.N} merge {c.Base}", $"origin/{c.Base}"], cwd: wt);
        }
        catch (RookeryException)
        {
            conflicts = Py.SplitLines(Shell.Sh(["git", "diff", "--name-only", "--diff-filter=U"], cwd: wt));
            if (conflicts.Count == 0)
                throw;
        }
        Db.Step(c.Repo, "merge", ("base", c.Base), ("conflicts", Py.List(conflicts)));
        if (conflicts.Count > 0)
            return (Py.Format(Conflicts, ("base", c.Base), ("files", string.Join("\n", conflicts.Select(f => $"- {f}")))), conflicts);
        return (Shell.Sh(["git", "rev-parse", "HEAD"], cwd: wt) != before ? Py.Format(Merged, ("base", c.Base)) : "", conflicts);
    }

    private static void Hold(string status, string said, string wt, List<string> conflicts)
    {
        var verdicts = Config.Defaults.FollowVerdicts;
        if (!verdicts.Contains(status))
            throw new RookeryException($"the follow-up replied `STATUS: {status}`; it replies {string.Join(", ", verdicts)}.");
        if (status == "failed")
            throw new RookeryException($"the follow-up reported failed:\n\n{said}");
        if (status == "answered" && conflicts.Count > 0)
            throw new RookeryException($"the follow-up replied `STATUS: answered` with merge conflicts still open in {string.Join(", ", conflicts)}.");
        // checked here, not asked: a marker left in would ship
        var left = conflicts.Where(f => Path.Combine(wt, f) is var file && File.Exists(file)
            && Texts.Conflict.IsMatch(Encoding.UTF8.GetString(File.ReadAllBytes(file)))).ToList();
        if (left.Count > 0)
            throw new RookeryException($"the follow-up replied `STATUS: changed`, but conflict markers are still in {string.Join(", ", left)}.");
    }
}
