using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>One advisory review of an open same-repo PR, on request: any PR of the repo, not only ours.</summary>
public static partial class PrReview
{
    private static readonly string Prompt = Config.Prompt("pr-review.md");
    private static readonly string[] Lockfiles = [":(exclude)*package-lock.json", ":(exclude)*.lock"];

    private static readonly Dictionary<string, string> WrongLabels = new()
    {
        [GitHub.Trigger] = $"`{GitHub.Trigger}` plans an issue. It does nothing on a pull request, so I removed it. "
            + $"To get a review of this pull request, add `{GitHub.ReviewLabel}` or mention `@{Config.AgentUser}`.",
        [GitHub.ReviewLabel] = $"`{GitHub.ReviewLabel}` reviews a pull request. It does nothing on an issue, so I removed it. "
            + $"To plan this issue, add `{GitHub.Trigger}`.",
    };

    [GeneratedRegex("^(?=diff --git )", RegexOptions.Multiline)]
    private static partial Regex FileStart { get; }

    public static void Run(Ctx c, JobSpec job)
    {
        // on the mention, or on the PR itself for a label or review request
        if (job.Comment is { } id)
            GitHub.Eyes(c, $"issues/comments/{id}");
        else if (job.Label is not null || job.Requested || job.Auto)
            GitHub.Eyes(c, $"issues/{c.N}");
        var pr = Py.Loads(GitHub.Gh(c.Repo, ["pr", "view", $"{c.N}", "--json", "title,body,baseRefName,isCrossRepository,state,headRefOid"]))!;
        if ((bool)pr["isCrossRepository"]!)
            throw new RookeryException("Rookery does not review pull requests from forks yet.");
        if ((string)pr["state"]! is var state && state != "OPEN")
            throw new RookeryException($"This pull request is {state.ToLowerInvariant()}; Rookery reviews open ones only.");
        var (head, into, asked) = ((string)pr["headRefOid"]!, (string)pr["baseRefName"]!, !string.IsNullOrEmpty(job.Note));
        if (!asked && ReviewedAt(c.Repo, c.N, head))   // a note is a new question
        {
            Db.Step(c.Repo, "skipped", ("head", head));
            // on our own draft PR a note is a follow-up
            var orNote = Webhook.IssueOf(c.Repo, c.N) is null ? $", or mention @{Config.AgentUser} with a note," : "";
            GitHub.Gh(c.Repo, ["pr", "comment", $"{c.N}", "--body-file", "-"],
                input: $"Already reviewed at `{head[..Math.Min(7, head.Length)]}`. Push a change{orNote} to review again.");
            return;
        }
        var slot = (Shell.Active[c.Repo].Steered?.Workflow ?? Workflow.BuiltIn).Slots["pr-review"];
        string verdict, review;
        try
        {
            var wt = Worktree(c, into);
            (verdict, var text) = Claude.Run(c, Py.Format(Prompt, ("what", $"pull request #{c.N} in {c.Repo}"), ("who", "Someone with write access"),
                ("title", (string)pr["title"]!), ("body", (string?)pr["body"] ?? ""),
                ("note", asked ? $"\nThe person who asked for this review wrote:\n\n{job.Note}\n" : ""), ("head", "the pull request's head"),
                ("since", $"origin/{into}"), ("posts", "posts"), ("wt", Path.GetFullPath(wt)), ("diff", Diff(wt, into))),
                key: "pr-review", slot: "pr-review", perJob: true, wt: wt);
            // before the worktree goes: it checks each `where`
            review = Review.Render(verdict, text, string.Join(" · ", slot.Skills.Prepend(slot.Agent!).Select(k => $"rk:{k}")), wt: wt);
        }
        finally
        {
            Drop(c);
        }
        GitHub.Gh(c.Repo, ["pr", "review", $"{c.N}", "--comment", "--body-file", "-"], input: review);
        Db.Step(c.Repo, "posted", ("verdict", verdict), ("head", head));
    }

    /// <summary>The PR's head, detached, at pr-&lt;n&gt;, with origin/&lt;into&gt; fetched for the diff. Never committed to, so
    /// removing it can never lose work, and Unpushed() has no say.</summary>
    public static string Worktree(Ctx c, string into)
    {
        Steering.Fetch(c.Repo, c.Path, $"+refs/pull/{c.N}/head:refs/remotes/origin/pr/{c.N}");
        Steering.Fetch(c.Repo, c.Path, into);
        var wt = Drop(c);
        Worktrees.Shared(Config.WtRoot(c.Repo));
        Shell.Sh(["git", "worktree", "add", "--detach", Path.GetFullPath(wt), $"origin/pr/{c.N}"], cwd: c.Path);
        Worktrees.Sealed(wt);
        return wt;
    }

    public static string Drop(Ctx c)
    {
        var wt = Path.Combine(Config.WtRoot(c.Repo), $"pr-{c.N}");
        if (Directory.Exists(wt))
            Shell.Sh(["git", "worktree", "remove", "--force", Path.GetFullPath(wt)], cwd: c.Path, check: false);
        if (Directory.Exists(wt))   // a leftover git no longer knows about
            Repos.RmTree(wt);
        Shell.Sh(["git", "worktree", "prune"], cwd: c.Path, check: false);
        return wt;
    }

    /// <summary>The PR's change, for its review prompt: the stat whole, then the diff without lockfiles, cut at the last file
    /// boundary before DiffCap, naming the files cut. Run here, not by the agent, so the operator's RTK hook (which drops
    /// hunk lines) never sees it.</summary>
    public static string Diff(string wt, string into)
    {
        var range = $"origin/{into}...HEAD";
        string Git(params string[] args) => Shell.Sh(["git", "diff", .. args], cwd: wt);
        var stat = Git("--stat", range);
        var files = FileStart.Split(Git([range, "--", ".", .. Lockfiles])).Skip(1);   // one chunk per file
        var names = Py.SplitLines(Git(["--name-only", range, "--", ".", .. Lockfiles]));   // in the same order
        var size = 0;
        var keep = files.TakeWhile(f => (size += Py.Len(f)) <= Config.DiffCap).ToList();
        var said = $"`git diff --stat {range}`:\n\n```\n{stat}\n```\n\n`git diff {range}`, lockfiles left out:\n\n"
            + $"```diff\n{Py.RStrip(string.Concat(keep))}\n```";
        return names.Count <= keep.Count ? said
            : said + $"\n\nThe diff above stops at {Config.DiffCap:N0} characters. These files are changed too and are not in it; read them "
                + "with Read:\n\n" + string.Join("\n", names.Skip(keep.Count).Select(n => $"- {n}"));
    }

    /// <summary>No run log, no claude call, no cap. Trigger can only be wrong on a PR, ReviewLabel only on an issue, and on a
    /// PR it is `gh pr …`, never `gh issue …` (it cannot resolve a PR number).</summary>
    public static void WrongLabel(JobSpec job)
    {
        var label = job.Label!;
        Shell.Log($"{job.Repo}#{job.N} {label} on the wrong kind of item: removing it");
        GitHub.Gh(job.Repo, [label == GitHub.Trigger ? "pr" : "issue", "comment", $"{job.N}", "--body-file", "-"], input: WrongLabels[label]);
        GitHub.Unlabel(job.Repo, job.N, label);
    }

    /// <summary>Whatever triggered the review, gone: a label or a request still there means queued or running. Never fails
    /// the job over it.</summary>
    public static void Cleanup(Ctx c, JobSpec job)
    {
        if (job.Label is not null)
            GitHub.Unlabel(c.Repo, c.N, GitHub.ReviewLabel);
        if (!job.Requested)
            return;
        try
        {
            // the review is the App's, not AgentUser's, so GitHub would show the request pending forever
            GitHub.Api("DELETE", $"/repos/{c.Repo}/pulls/{c.N}/requested_reviewers", GitHub.Token(c.Repo),
                new JsonObject { ["reviewers"] = new JsonArray(Config.AgentUser) });
        }
        catch (Exception e)
        {
            Shell.Log($"#{c.N} removing the review request failed: {e.Message}");
        }
    }

    // an earlier pr-review job on repo#n finished ok and posted at this head
    private static bool ReviewedAt(string repo, int n, string head)
    {
        using var con = Db.Open();
        return con.Rows("SELECT s.detail FROM jobs j JOIN steps s ON s.job = j.id WHERE j.repo = $1 AND j.n = $2 "
            + "AND j.act = 'pr-review' AND j.status = 'ok' AND s.what = 'posted'", repo, n)
            .Any(r => (string?)Py.Loads((string)r[0]!)?["head"] == head);
    }
}
