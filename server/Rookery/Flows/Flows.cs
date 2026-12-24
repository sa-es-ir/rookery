namespace Rookery;

/// <summary>One unit of work for a repo's queue. By null: a dry run, the operator's own. Job: whose digest a memory job reads.
/// Pr: the PR of issue N where a follow-up was asked for.</summary>
public record JobSpec(string Kind, string Repo, int N = 0, string? Title = null, string? Body = null, string? Note = null, long? Comment = null,
    string? Label = null, bool Requested = false, bool Auto = false, string? By = null, string? Base = null, long Job = 0, int? Pr = null);

/// <summary>Which flow a job is, and what its failure says.</summary>
public static class Flows
{
    // an owner with nothing to run on: not in a code block, so the link works
    private const string NoKey = "Agent error: {why} for **{owner}**. Add a key at {url}/portal.html#keys and select it. ";

    private const string NoKeyIssue = NoKey + $"Then remove the `rookery:error` and `{GitHub.Trigger}` labels and add `{GitHub.Trigger}` again. "
        + "If you approved the plan before this error, comment `approve` again.";

    private static readonly string NoKeyPr = NoKey + $"Then add `{GitHub.ReviewLabel}` again, or mention `@{Config.AgentUser}` again.";

    /// <summary>Onto the repo's own queue; a dry run and the tests keep the jobs instead.</summary>
    public static Action<JobSpec> Submit { get; set; } = Queues.Submit;

    public static void Handle(JobSpec job)
    {
        switch (job.Kind)
        {
            case "onboard":
                Repos.Onboard(job.Repo, job.Base);
                break;
            case "offboard":
                Repos.Offboard(job.Repo);
                break;
            case "drop-worktree":
                Repos.DropWorktree(job.Repo, job.N);
                break;
            case "memory":
                Notes.Remember(job);
                break;
            case "wrong-label":
                PrReview.WrongLabel(job);
                break;
            default:
                Flow(job);
                break;
        }
    }

    private static void Flow(JobSpec job)
    {
        var c = Config.Ctx(job.Repo, job.N) with { Pr = job.Pr };
        Shell.Log($"{c.Repo}#{c.N} job: {job.Kind}");
        long? learn = null;
        try
        {
            if (job.Kind == "start")
            {
                Db.Begin(c, "plan", job.Title);
                Steering.Pin(c);
                Plan.Run(c, job.Title, job.Body ?? "", resume: false);
            }
            else if (job.Kind == "pr-review")
            {
                Db.Begin(c, "pr-review", job.Title);
                Steering.Pin(c);
                PrReview.Run(c, job);
            }
            else
            {
                Continue(c, job);
            }
            learn = Shell.Active.GetValueOrDefault(c.Repo)?.Id;
            Db.Finish(c.Repo, "ok");
        }
        catch (Exception e)
        {
            learn = Fail(c, job, e);
        }
        finally
        {
            if (job.Kind == "pr-review")
                PrReview.Cleanup(c, job);
        }
        if (learn is { } id && Config.Memory)
            Submit(new("memory", c.Repo, c.N, Job: id));   // on the repo's own queue: two writes of its notes never race
    }

    // A comment on an issue, or a mention on its PR, which only ever asks for a follow-up: never an approval, never a
    // reply to a plan. The phase is read here, when the job runs, not when the comment came in.
    private static void Continue(Ctx c, JobSpec job)
    {
        var phase = GitHub.LabelsOf(c.Repo, c.N);
        // approving again after an error resumes at the first unticked task; after changes-wanted every box is ticked, so
        // it re-runs the checks and the review
        if (job.Pr is null && Texts.Approves(job.Body) && phase.Overlaps(["rookery:awaiting-approval", "rookery:error", "rookery:changes-wanted"]))
        {
            Db.Begin(c, "implement");
            Steering.Pin(c);
            if (!Refused(c, job, "`approve`"))
                Implement.Run(c);
        }
        else if (job.Pr is null && phase.Overlaps(["rookery:awaiting-input", "rookery:awaiting-approval"]))
        {
            Db.Begin(c, "reply");
            Steering.Pin(c);
            Plan.Run(c, null, job.Body ?? "", resume: true);
        }
        // once the PR is open, only a mention means anything: ordinary talk costs nothing. rookery:error too, so a failed
        // follow-up can be asked again; FollowUp refuses without an open PR
        else if (Texts.Mention(job.Body) is { } note && phase.Overlaps(["rookery:changes-wanted", "rookery:done", "rookery:error"]))
        {
            Db.Begin(c, "follow-up");
            Steering.Pin(c);
            if (!Refused(c, job, "A follow-up"))
                FollowUp.Run(c, job.Comment, note);
        }
        else if (job.Pr is not null)   // asked by name: never silence
        {
            GitHub.Comment(c, $"A follow-up starts only when issue #{c.N} has the label `rookery:done`, `rookery:changes-wanted` or `rookery:error`. "
                + $"To get a review of this pull request, add `{GitHub.ReviewLabel}`.");
        }
    }

    // Says what went wrong where the developer looks, and ends the job. The job to learn from: a failure teaches too (its
    // traps); a cancel was a person's call, not the repo's.
    private static long? Fail(Ctx c, JobSpec job, Exception e)
    {
        Shell.Log($"#{c.N} FAILED: {e.Message}");
        var active = Shell.Active.GetValueOrDefault(c.Repo);
        var (id, by) = (active?.Id, active?.Cancel);
        // a killed claude fails with its own noise; say what actually happened
        var message = by is null ? e.Message : Shell.Cancelled(by).Message;
        var bug = by is null && Bugs.IsBug(e);
        // `frame` marks a bug of ours: /admin.html lists those. The trace stays in the run log
        Db.Step(c.Repo, "error", [("message", Py.Tail(message, 2000)), ("type", e.GetType().Name), ("trace", Py.Tail(e.ToString(), 4000)),
            .. bug ? [("frame", Bugs.Origin(e))] : Array.Empty<(string, System.Text.Json.Nodes.JsonNode?)>()]);
        var pr = job.Kind == "pr-review";
        var say = e is NoKeyException no && by is null
            ? Py.Format(pr || c.Pr is not null ? NoKeyPr : NoKeyIssue, ("why", no.Why), ("owner", no.Owner), ("url", Config.PublicUrl))
            : $"Agent error:\n\n```\n{message}\n```";
        try
        {
            if (pr)
            {
                // never SetPhase() on a PR: `gh issue` cannot see it, and a phase label there would let a later
                // `approve` comment run Implement on it
                GitHub.Gh(c.Repo, ["pr", "comment", $"{c.N}", "--body-file", "-"], input: say);
            }
            else
            {
                GitHub.Comment(c, say);
                GitHub.SetPhase(c, "rookery:error");
            }
        }
        finally
        {
            Db.Finish(c.Repo, by is null ? "failed" : "cancelled");
            if (bug)
                Bugs.Report(e, job.Kind, id);
        }
        return by is null ? id : null;
    }

    // Approve and follow-up write in every companion, so they need write access there too: a writer on the backend must not
    // let a backend-only person make Rookery branch in the frontend. Replies need only the home: planning writes nothing in
    // a companion. The phase stays.
    private static bool Refused(Ctx c, JobSpec job, string what)
    {
        if (job.By is null)
            return false;
        var no = Worktrees.Mates(c).Select(m => m.Repo).Where(r => !GitHub.CanWrite(r, job.By)).ToList();
        if (no.Count == 0)
            return false;
        Db.Step(c.Repo, "refused", ("by", job.By), ("repos", Py.List(no)));
        GitHub.Comment(c, $"{what} needs write access on {string.Join(", ", no.Select(r => $"`{r}`"))} too: this issue can change "
            + $"{(no.Count > 1 ? "those repos" : "that repo")} (`with` in `.rookery/workflow.json`). "
            + "Ask someone with write access on every one of them.");
        return true;
    }
}
