using System.Text.Json.Nodes;

namespace Rookery;

/// <summary>An approved plan to a draft PR: the task loop, the workflow's `after` steps, the review, the push.</summary>
public static class Implement
{
    // a PR body's plan: GitHub refuses a body over 65536 characters
    private const int PlanCap = 30_000;

    private static readonly string Task = Config.Prompt("task.md");
    private static readonly string Check = Config.Prompt("check.md");
    private static readonly string Write = Config.Prompt("write.md");
    private static readonly string ReviewPrompt = Config.Prompt("review.md");

    /// <summary>One fresh session per unticked task. Re-running resumes where it stopped.</summary>
    public static void Run(Ctx c)
    {
        GitHub.SetPhase(c, "rookery:implementing");
        var wt = Worktrees.Worktree(c);
        foreach (var m in Worktrees.Mates(c))   // `with` as of this job: a companion merged since the plan is mounted too
            Worktrees.Worktree(m, c);
        var (dir, name) = Plan.Dir(c, wt);
        if (Texts.ReadTasks(dir).Count == 0)   // before any claude call: the review and push would end in no PR
            throw new RookeryException("the plan has no tasks, so there is nothing to implement — reply to change it");
        var said = new Dictionary<int, (string Icon, string Reply)>();
        var unverified = new List<string>();
        var max = Config.Defaults.MaxTasks;
        for (var round = 0; ; round++)
        {
            var tasks = Texts.ReadTasks(dir);
            if (tasks.Count > max)
                throw new RookeryException($"{tasks.Count} tasks exceeds the {max}-task cap — split the issue or shorten the plan");
            var i = tasks.FindIndex(t => !t.Done);
            if (i < 0)
                break;
            if (round > max)   // every tick reduces the open count, so only a broken tick gets here
                throw new RookeryException("task loop did not converge");
            var (at, _, text) = tasks[i];
            Shell.Log($"#{c.N} task {i + 1}/{tasks.Count}: {text}");
            Db.Step(c.Repo, "task", ("i", i + 1), ("of", tasks.Count), ("text", text));
            var (status, reply) = Claude.Run(c, Prompt(Task, c, name, ("task", text)), key: $"task-{i}");
            if (status is not ("task-done" or "task-unverified"))
                throw new RookeryException($"task {i + 1} ({text}) reported {status}:\n\n{reply}");
            Texts.Tick(dir, at);
            Db.Step(c.Repo, "tick", ("i", i + 1), ("of", tasks.Count));
            // a verify-only task changes nothing in the worktree when the plans are outside it
            CommitAll(c, wt, $"#{c.N} task {i + 1}: {text}", empty: true, detail: ("i", i + 1));
            Shell.Log($"#{c.N} committed task {i + 1}");
            said[i] = (status == "task-done" ? "✅" : "⚠️", reply);
            if (status == "task-unverified")
                unverified.Add($"**Task {i + 1}.** {reply}");
        }
        // every task, not only this run's: a run that resumes after a failure or a restart still lists what the earlier
        // runs did (their replies died with them)
        var done = Texts.ReadTasks(dir).Select((t, i) => said.TryGetValue(i, out var s)
            ? Texts.Fold($"{s.Icon} {i + 1}. {Texts.Summary(t.Text)}", $"> {t.Text}\n\n{s.Reply}")
            : Texts.Fold($"✅ {i + 1}. {Texts.Summary(t.Text)}", $"> {t.Text}"));
        // a check this box cannot run is the human's to run, not a failed run
        string[] lead = unverified.Count > 0 ? ["## ⚠️ Not verified here\n\n" + string.Join("\n\n", unverified)] : [];
        Publish(c, wt, [.. lead, "## Tasks", .. done]);
    }

    /// <summary>Commits what the agent left in the home worktree and in each companion's: (repo, sha), logged as `commit`
    /// steps. A companion commits only when it changed, under the home's full name: `#12` there would be its own issue
    /// 12. The home commits when it changed, or empty (--allow-empty), or merge (the merge in progress), or when nothing
    /// else did: then git's "nothing to commit" fails the job.</summary>
    public static List<(string Repo, string Sha)> CommitAll(Ctx c, string wt, string subject, bool empty = false, bool merge = false,
        params (string Key, JsonNode? Value)[] detail)
    {
        subject = Texts.Public(subject);   // a task's text can name a path, and commits are pushed
        var made = new List<(string Repo, string Wt)>();
        foreach (var (mate, mateWt) in Worktrees.MateWts(c))
        {
            if (Shell.Sh(["git", "status", "--porcelain"], cwd: mateWt) == "")
                continue;
            Shell.Sh(["git", "add", "-A"], cwd: mateWt);
            Shell.Sh(["git", "commit", "-m", c.Repo + subject], cwd: mateWt);
            made.Add((mate.Repo, mateWt));
        }
        Shell.Sh(["git", "add", "-A"], cwd: wt);
        if (empty || merge || made.Count == 0 || Shell.Sh(["git", "status", "--porcelain"], cwd: wt) != "")
        {
            string[] args = merge ? ["--no-edit"] : empty ? ["--allow-empty", "-m", subject] : ["-m", subject];
            Shell.Sh(["git", "commit", .. args], cwd: wt);
            made.Insert(0, (c.Repo, wt));
        }
        var commits = made.Select(m => (m.Repo, Sha: Shell.Sh(["git", "rev-parse", "--short", "HEAD"], cwd: m.Wt))).ToList();
        foreach (var (repo, sha) in commits)   // where each commit went, in the run log
            Db.Step(c.Repo, "commit", [.. detail, ("sha", sha), .. Elsewhere(c, repo)]);
        return commits;
    }

    /// <summary>The run's tail, from the `after` steps on; a follow-up runs it too, so the two cannot drift: the checks,
    /// the review, the push, then the draft PR, or, when the branch already has an open one, this run's sections as a
    /// comment on it. done leads the PR text, reply the issue comment.</summary>
    public static void Publish(Ctx c, string wt, string[] done, string reply = "")
    {
        var steered = Shell.Active[c.Repo].Steered;
        var workflow = steered?.Workflow ?? Workflow.BuiltIn;
        var (sections, wanting) = AfterSteps(c, wt, workflow.After);

        var branch = $"feature/issue-{c.N}";
        NotBase(c, branch);
        GitHub.SetPhase(c, "rookery:reviewing");
        var (dir, name) = Plan.Dir(c, wt);
        var (verdict, review) = Plan.Frozen(dir, () => Claude.Run(c, Prompt(ReviewPrompt, c, name), key: "review", slot: "review", perJob: true));
        Plan.RevertAll(c, wt);   // read-only too; a write step on a later run would commit its edits
        var slot = workflow.Slots["review"];
        review = Review.Render(verdict, review, By([slot.Agent, .. slot.Skills]), Config.Defaults.ReviewVerdicts, "###", wt);

        // a companion with no commit for this issue gets no push and no PR
        var parts = Worktrees.MateWts(c).Where(m => Shell.Sh(["git", "rev-list", "-1", $"origin/{m.Mate.Base}..HEAD"], cwd: m.Wt) != "")
            .Select(m => (m.Mate, m.Wt, Branch: $"feature/{Worktrees.Tag(m.Mate, c)}")).ToList();
        Shell.Log($"#{c.N} pushing {branch}{string.Concat(parts.Select(p => $", {p.Mate.Repo} {p.Branch}"))} and opening draft PRs");
        foreach (var (m, mateWt, b) in parts.Append((c, wt, branch)))
        {
            NotBase(m, b);
            // an explicit https URL, so the push is the App's even when origin is ssh
            Shell.Sh(["git", "push", $"https://github.com/{m.Repo}.git", $"{b}:{b}"], cwd: mateWt, env: GitHub.Auth(m.Repo));
            // a push to a URL updates no remote-tracking ref; record it, so Unpushed() sees this work as safe on GitHub
            Shell.Sh(["git", "update-ref", $"refs/remotes/origin/{b}", b], cwd: mateWt);
            Db.Step(c.Repo, "push", [("branch", b), .. Elsewhere(c, m.Repo)]);
        }
        var title = (string)Py.Loads(GitHub.Gh(c.Repo, ["issue", "view", $"{c.N}", "--json", "title"]))!["title"]!;
        // approve again after a run that opened the PR (a check flagged it): `gh pr create` refuses a second PR for the
        // branch, so this run's sections go on that PR as a comment
        var url = OpenPr(c.Repo, branch);
        List<string> links = [];
        List<(Ctx Mate, string Wt, string Url)> opened = [];
        foreach (var (m, mateWt, b) in parts)   // first, so the home's body can list them
        {
            var at = OpenPr(m.Repo, b);
            if (at != "")
            {
                GitHub.Gh(m.Repo, ["pr", "comment", at, "--body-file", "-"], input: Part(c, m, mateWt, url));
            }
            else
            {
                at = CreatePr(m, b, title, Part(c, m, mateWt, url));
                opened.Add((m, mateWt, at));
            }
            Db.Step(c.Repo, "pr", ("url", at), ("repo", m.Repo));
            links.Add($"`{m.Repo}`: {at}");
        }
        string[] with = links.Count > 0 ? ["## Companion PRs\n\nMerge these together with this one.\n\n" + string.Join("\n", links.Select(l => $"- {l}"))] : [];
        string Body(params string[] lead) => Warning(c, wt) + string.Join("\n\n", [.. lead, .. done, .. with, .. sections])
            + $"\n\n## 🤖 Reviewer agent\n\n{review}\n\nCloses #{c.N}"
            // the commit every steering input was read at; GitHub links owner/repo@sha
            + $"\n\n---\nworkflow: {c.Repo}@{steered?.Sha}"
            + (workflow.After.Any() ? $" · steps: {string.Join(", ", workflow.After.Select(s => s.Agent))}" : "");
        if (url != "")
        {
            GitHub.Gh(c.Repo, ["pr", "comment", url, "--body-file", "-"], input: Body());
        }
        else
        {
            // the plan leads the PR once, folded; a local_plans plan is on GitHub nowhere else
            var file = Path.Combine(dir, "plan.md");
            var plan = File.Exists(file) ? Py.Strip(Py.ReadText(file)) : "";
            if (Py.Len(plan) > PlanCap)
                plan = Py.Head(plan, PlanCap) + $"\n\n_…cut at {PlanCap} characters._";
            url = CreatePr(c, branch, title, plan == "" ? Body() : Body(Texts.Fold("📋 Plan", plan)));
            foreach (var (m, mateWt, at) in opened)   // opened before the home's PR existed: now they can name it
            {
                // REST, never `gh pr edit` (see Unlabel())
                GitHub.Api("PATCH", $"/repos/{m.Repo}/pulls/{at.Split('/')[^1]}", GitHub.Token(m.Repo),
                    new JsonObject { ["body"] = Part(c, m, mateWt, url) });
            }
        }
        // The review and the checks are advisory: the PR opens either way, so the work is always on GitHub rather than
        // stranded in a local worktree. A bad verdict only flags.
        Db.Step(c.Repo, "pr", ("url", url));
        if (verdict != "review-ok")
            wanting.Add("the reviewer");
        var said = (reply != "" ? $"{reply}\n\nUpdated: {url}" : $"Draft PR: {url}") + string.Concat(links.Select(l => $"\nAnd in {l}"));
        if (c.Pr is null)   // asked on the PR: its sections just went there, the reply first
        {
            GitHub.Comment(c, wanting.Count == 0 ? said
                : $"{said}\n\nChanges wanted by {string.Join(", ", wanting)} — see their sections on the PR.");
        }
        // the run finished: an advisory verdict is not a failure, so not rookery:error
        GitHub.SetPhase(c, wanting.Count > 0 ? "rookery:changes-wanted" : "rookery:done");
    }

    // The workflow's `after` steps, in order: their PR sections, and the check steps that want changes. A check may not
    // edit and re-runs every time; a write step's work is committed by the orchestrator, and a re-run skips it once that
    // commit is on the branch. Neither adds tasks, so the loop's bound holds.
    private static (List<string> Sections, List<string> Wanting) AfterSteps(Ctx c, string wt, IEnumerable<Slot> after)
    {
        List<string> sections = [], wanting = [];
        if (!after.Any())
            return (sections, wanting);
        var onBranch = Py.SplitLines(Shell.Sh(["git", "log", "--format=%s", $"origin/{c.Base}..HEAD"], cwd: wt));
        var (dir, plan) = Plan.Dir(c, wt);
        foreach (var s in after)
        {
            var (name, mode) = (s.Agent!, s.Mode!);
            var subject = $"#{c.N} step {name}";
            if (mode == "write" && onBranch.Contains(subject))
            {
                Shell.Log($"#{c.N} step {name} already committed — skipping");
                continue;
            }
            Db.Step(c.Repo, "step", ("agent", name), ("mode", mode));
            var (status, reply) = Plan.Frozen(dir, () =>   // neither mode adds tasks
                Claude.Run(c, Prompt(mode == "check" ? Check : Write, c, plan), key: $"step-{name}", step: s, perJob: true));
            // enforced, not asked: whatever a check leaves in the worktree is reverted, and flagged
            var reverted = mode == "check" ? Plan.RevertAll(c, wt) : [];
            if (reverted.Count > 0)
                Db.Step(c.Repo, "reverted", ("agent", name), ("paths", Py.List(reverted)));
            if (!Config.Defaults.Modes[mode].Contains(status))
                throw new RookeryException($"step {name} replied `STATUS: {status}`; a {mode} step replies {string.Join(" or ", Config.Defaults.Modes[mode])}.");
            if (status == "failed")
                throw new RookeryException($"step {name} reported failed:\n\n{reply}");
            if (mode == "check")
                reply = Review.Render(status, reply, By([name, .. s.Skills]), Config.Defaults.CheckVerdicts, "###", wt);
            if (reverted.Count > 0)
                reply += $"\n_Rookery reverted this check's edits to {string.Join(", ", reverted)}: a check is read-only._\n";
            if (mode == "write")
                CommitAll(c, wt, subject, empty: true, detail: ("step", name));
            else if (status == "changes-needed" || reverted.Count > 0)
                wanting.Add(name);
            // an icon and "agent", so a reader sees whose words these are, not a part of the PR
            sections.Add($"## 🤖 {char.ToUpperInvariant(name[0])}{name[1..]} agent · {mode}{string.Concat(s.Skills.Select(k => $" · rk:{k}"))}\n\n{reply}");
        }
        return (sections, wanting);
    }

    // What the task, review and step prompts call the work, its diff and where their words go. The local CLI says
    // "task #<n>", "<base>", "a branch to review and merge", "the run's report".
    private static string Prompt(string template, Ctx c, string plan, params (string, object)[] more) =>
        Py.Format(template, [("n", c.N), ("d", plan), ("base", c.Base), ("source", $"GitHub issue #{c.N}"), ("since", $"origin/{c.Base}"),
            ("handoff", "a draft pull request"), ("report", "the pull request body"), .. more]);

    private static string By(IEnumerable<string?> names) => string.Join(" · ", names.Select(n => $"rk:{n}"));

    // which repo a run-log step was about, when not the home
    private static (string, JsonNode?)[] Elsewhere(Ctx c, string repo) => repo == c.Repo ? [] : [("repo", repo)];

    private static void NotBase(Ctx c, string branch)
    {
        if (branch == c.Base)
            throw new InvalidOperationException($"never push to base: {branch}");
    }

    private static string OpenPr(string repo, string branch) =>
        GitHub.Gh(repo, ["pr", "view", branch, "--json", "state,url", "--jq", "select(.state == \"OPEN\") | .url"], check: false);

    private static string CreatePr(Ctx c, string branch, string title, string body) => GitHub.Gh(c.Repo,
        ["pr", "create", "--draft", "--base", c.Base, "--head", branch, "--title", title, "--body-file", "-"], input: body);

    // what steers the agent changes only by a human merging it (Pin()): say so where they merge
    private static string Warning(Ctx c, string wt) =>
        Shell.Sh(["git", "diff", "--name-only", $"origin/{c.Base}...HEAD", "--", .. Steering.Steers], cwd: wt) == "" ? "" : Steering.ConfigWarning;

    // a companion PR's text. Never `Closes #<n>`: in the companion, #<n> is its own issue n
    private static string Part(Ctx c, Ctx mate, string wt, string home) => Warning(mate, wt)
        + $"Part of {c.Repo}#{c.N}. Merge it together with {(home != "" ? home : $"the pull request for {c.Repo}#{c.N}")}.\n\n## Commits\n\n"
        + Shell.Sh(["git", "log", "--no-merges", "--reverse", "--format=- %s", $"origin/{mate.Base}..HEAD"], cwd: wt);
}
