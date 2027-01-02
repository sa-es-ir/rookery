using System.Text.Json.Nodes;
using Rookery;
using static Assert;
using static Sandbox;

/// <summary>Whole jobs through Flows.Handle, on real git repos: plan, reply, implement, follow-up, PR review and notes, with
/// claude and GitHub answered here and a push going to the local origin.</summary>
internal static class FlowTests
{
    private const string Reviewed = """<review>{"summary": "Fine.", "findings": []}</review>""" + "\nSTATUS: review-ok";

    private static readonly List<string> Said = [];
    private static readonly List<string> Phases = [];
    private static readonly List<string> Pushed = [];
    private static readonly List<(string[] Argv, string Prompt, string Cwd)> Calls = [];
    private static readonly List<(string Repo, string[] Args, string? Input)> Ghs = [];
    private static readonly List<(string Method, string Path, JsonNode? Data)> Apis = [];
    private static readonly List<JobSpec> Submitted = [];
    private static readonly Dictionary<string, JsonObject> Prs = [];   // "owner/repo branch" or "owner/repo n"
    private static readonly HashSet<string> Labels = [];
    private static Func<string, string, string> answer = (_, _) => "";
    private static string comments = "";
    private static string up = "";

    public static void Run()
    {
        var saved = (GitHub.Gh, GitHub.Api, GitHub.Token, GitHub.Comment, GitHub.SetPhase, GitHub.LabelsOf, GitHub.CanWrite, Flows.Submit);
        var caps = (Config.RunCap, Config.UsdCap);
        (Config.RunCap, Config.UsdCap) = (999, 999);
        Fakes();

        New("plans");
        PlanDirs();
        New("retention");
        Retention();
        Sync();
        WrongLabel();
        New("steps");
        AfterSteps();
        HeldToMode();
        NoTasks();
        New("flows");
        TaskLoop();
        LocalPlans();
        PrWorktree();
        PrDiff();
        PrReviews();
        NoKey();
        Digests();
        Remembers();
        Cancels();
        New("follow");
        FollowUps();
        New("mates");
        Companions();
        New("bugs");
        OwnBugs();

        Shell.Sh = Real;
        (GitHub.Gh, GitHub.Api, GitHub.Token, GitHub.Comment, GitHub.SetPhase, GitHub.LabelsOf, GitHub.CanWrite, Flows.Submit) = saved;
        (Config.RunCap, Config.UsdCap) = caps;
        Config.Repos.Clear();
    }

    /// <summary>What no fake can show: the agent as its own user, through sudo. claude is run-as.sh's, which tries what the agent
    /// must not manage and writes how that went to tries.txt.</summary>
    public static void RunAs()
    {
        Shell.CheckUmask();
        Fakes();
        New("run-as");
        Remote("o/r", new() { ["app.txt"] = "a\n" });
        var plans = Path.Combine(Config.WtRoot("o/r"), "plans-1");
        Worktrees.Worktree(Config.Ctx("o/r", 1));
        Worktrees.Shared(plans);
        Put("- [ ] one\n- [ ] two\n", plans, "tasks.md");
        var said = Approve(1);
        Check(Phases[^1] == "rookery:done", "the run: " + said);
        Equal(Text(Subjects(Wt(1))), "#1 task 2: two | #1 task 1: one", "we commit what it wrote");
        Equal(Read(Wt(1), "tries.txt"), "held: the .git pointer\nheld: a hook in the clone\nheld: the clone's config\nheld: git add\nheld: a token in its env\n", "what it tried");
        Put("ours\n", Wt(1), "made", "by-agent.txt");   // throws unless what it makes stays ours to edit
        Check(Read(plans, "decisions.md") == "as rookery-run\n", "it writes the decisions beside the worktree");

        Flows.Handle(Submitted.Single());   // reads a 0600 transcript, and runs in a cwd of its own
        Equal(File.Exists(Config.MemoryFile("o/r")) ? Read(Config.MemoryFile("o/r")) : Text(Steps().Select(s => s.Detail.ToJsonString())), "- Learned.", "the notes");

        var slow = Path.Combine(Config.WtRoot("o/r"), "plans-2");
        Worktrees.Worktree(Config.Ctx("o/r", 2));
        Worktrees.Shared(slow);
        Put("- [ ] slow\n", slow, "tasks.md");
        var run = Task.Run(() => Approve(2));
        string Sleeping() => Real(["pgrep", "-u", Config.RunAs, "-x", "sleep"], check: false);
        for (var i = 0; i < 200 && Sleeping() == ""; i++)
            Thread.Sleep(50);
        Check(Sleeping() != "" && Shell.Cancel("o/r", Shell.Active["o/r"].Id, "bob"), "cancelled in mid-call");
        Check(run.Wait(20_000) && run.Result.Contains("Cancelled from the Rookery UI by @bob") && Sleeping() == "", "the whole tree is dead, as another user's");

        Flows.Handle(new("drop-worktree", "o/r", 1));
        Check(!Directory.Exists(Wt(1)) && !Directory.Exists(plans), "we can delete what it made");
    }

    private static void New(string workspace)
    {
        Config.Workspace = Directory.CreateDirectory(Path.Combine(Temp, "flow-" + workspace)).FullName;
        Config.Repos.Clear();
        Config.Repos["o/r"] = "main";
        Reset();
        Prs.Clear();
    }

    private static void Reset()
    {
        Said.Clear();
        Phases.Clear();
        Pushed.Clear();
        Calls.Clear();
        Ghs.Clear();
        Apis.Clear();
        Submitted.Clear();
    }

    private static void Fakes()
    {
        Shell.Sh = (args, cwd, check, env, input, track) =>
        {
            if (args is ["git", "push", var url, var refs])
            {
                Pushed.Add($"{url} {refs}");
                var repo = url["https://github.com/".Length..^".git".Length].Replace('/', '_');
                return Real(["git", "push", "-q", Path.Combine(Config.Workspace, repo + ".git"), refs], cwd: cwd);
            }
            if (!args.Contains("claude") || Config.RunAs != "")   // RunAs() has a claude of its own
                return Real(args, cwd, check, env, input, track);
            Calls.Add((args, input!, cwd!));
            return Result(answer(input!, cwd!), 0.01);
        };
        GitHub.Token = _ => "ghs_x";
        GitHub.Api = (method, path, _, data) =>
        {
            Apis.Add((method, path, data?.DeepClone()));
            return new JsonObject();
        };
        GitHub.Gh = (repo, args, _, input) =>
        {
            Ghs.Add((repo, args, input));
            switch (args)
            {
                case ["pr", "view", var which, ..]:
                    var pr = Prs.GetValueOrDefault($"{repo} {which}");
                    return !args.Contains("--jq") ? pr?.ToJsonString() ?? "" : pr is not null && S(pr["state"]) == "OPEN" ? S(pr["url"]) : "";
                case ["pr", "create", ..]:
                    var made = $"https://github.com/{repo}/pull/{Prs.Count + 1}";
                    Check(Prs.TryAdd($"{repo} {After(args, "--head")}", new() { ["state"] = "OPEN", ["url"] = made }), "gh refuses a second PR for a branch");
                    return made;
                case ["issue", "view", ..]:
                    return args.Contains("comments") ? comments : """{"title": "t"}""";
                default:
                    return "";
            }
        };
        GitHub.Comment = (c, body) => Said.Add((c.Pr is { } pr ? $"PR {pr}: " : "") + body);
        GitHub.SetPhase = (c, phase) =>
        {
            Phases.Add(phase);
            Db.Step(c.Repo, "phase", ("label", phase));
        };
        GitHub.LabelsOf = (_, _) => Labels;
        GitHub.CanWrite = (_, _) => true;
        Flows.Submit = Submitted.Add;
    }

    private static void Phase(string label)
    {
        Labels.Clear();
        Labels.Add(label);
    }

    /// <summary>A comment on the issue, as the job the webhook makes of it.</summary>
    private static void Say(int n, string body, string repo = "o/r", string? by = null, long? comment = null) =>
        Flows.Handle(new("continue", repo, n, Body: body, By: by, Comment: comment));

    private static string Approve(int n, string label = "rookery:awaiting-approval")
    {
        Reset();
        Phase(label);
        Say(n, "approve");
        return Said.LastOrDefault() ?? "";
    }

    private static string Wt(int n, string repo = "o/r") => Path.Combine(Config.WtRoot(repo), $"issue-{n}");

    private static string Read(params string[] path) => Py.ReadText(Path.Combine(path));

    private static void Put(string text, params string[] path)
    {
        var file = Path.Combine(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Py.WriteText(file, text);
    }

    /// <summary>Issue n's worktree with its plan committed in it, as a run with local_plans off left it.</summary>
    private static string Planned(int n, string tasks, string subject = "plan", params (string Path, string Text)[] files)
    {
        var wt = Worktrees.Worktree(Config.Ctx("o/r", n));
        Put(tasks, wt, Config.PlanDir(n), "tasks.md");
        Put("# Plan\n\nDo it.\n", wt, Config.PlanDir(n), "plan.md");
        foreach (var (path, text) in files)
            Put(text, wt, path);
        Git(wt, "add", "-A");
        Git(wt, "commit", "-qm", subject);
        return wt;
    }

    private static string[] Subjects(string wt) => [.. Py.SplitLines(Git(wt, "log", "--format=%s", "origin/main..HEAD"))];

    private static string Text(IEnumerable<string> items) => string.Join(" | ", items);

    private static List<(string What, JsonNode Detail)> Steps()   // the last job's
    {
        using var con = Db.Open();
        return [.. con.Rows("SELECT what, detail FROM steps WHERE job = (SELECT MAX(id) FROM jobs) ORDER BY rowid").Select(r => ((string)r[0]!, Py.Loads((string)r[1]!)!))];
    }

    private static string Statuses(string act)
    {
        using var con = Db.Open();
        return string.Join(' ', con.Rows("SELECT status FROM jobs WHERE act = $1 ORDER BY id", act).Select(r => r[0]));
    }

    // planning writes the plan and nothing else; where the plan is wins over where the setting says
    private static void PlanDirs()
    {
        Remote("o/r", new() { ["src.py"] = "original\n" });
        var repo = Config.CloneDir("o/r");
        Put("the plan\n", repo, "agent-plans", "7", "plan.md");
        Put("planner edited this\n", repo, "src.py");
        Put("junk\n", repo, "stray.txt");
        Ctx C(int n) => new("o/r", n, repo, "main");
        Equal(Text(Plan.Revert(C(7), repo, "agent-plans/7/").Order(StringComparer.Ordinal)), "src.py | stray.txt", "what was reverted");
        Equal(Read(repo, "agent-plans", "7", "plan.md"), "the plan\n", "a first-ever plan survives");
        Check(Read(repo, "src.py") == "original\n" && !File.Exists(Path.Combine(repo, "stray.txt")), "tracked edits and strays do not");

        var outside = Path.Combine(Config.WtRoot("o/r"), "plans-8");
        Check(Plan.Dir(C(8), repo) == (outside, Path.GetFullPath(outside)) && Directory.Exists(outside), "on by default: outside");
        Equal(Plan.Dir(C(7), repo).Name, "agent-plans/7", "issue 7's plan is in the worktree already");
        Directory.CreateDirectory(Path.Combine(repo, "agent-plans", "8"));
        Equal(Plan.Dir(C(8), repo).Dir, outside, "outside first: a stray agent-plans/8 moves nothing back");
        Setting("repo:o/r", """{"local_plans": false}""");
        Check(Plan.Dir(C(9), repo) == (Path.Combine(repo, "agent-plans/9"), "agent-plans/9"), "off: in the repo");
        Equal(Plan.Dir(C(8), repo).Dir, outside, "turned off mid-issue: the plan stays where it is");
        Setting("repo:o/r", null);
        Put("- [ ] one\n", outside, "tasks.md");
        Throws(() => Plan.Frozen<int>(outside, () =>
        {
            Put("- [x] one\n- [ ] more\n", outside, "tasks.md");
            throw new RookeryException("cap");
        }), "cap", "a review that fails");
        Equal(Read(outside, "tasks.md"), "- [ ] one\n", "still adds no tasks");
    }

    // never deletes unpushed commits
    private static void Retention()
    {
        Remote("o/r", []);
        var (clone, notes) = (Config.CloneDir("o/r"), Config.MemoryFile("o/r"));
        foreach (var n in new[] { 1, 2 })
            Worktrees.Worktree(Config.Ctx("o/r", n));
        Git(Wt(1), "commit", "-q", "--allow-empty", "-m", "work");
        Put("notes", notes);
        Setting("repo:o/r", "{}");
        Directory.CreateDirectory(Path.Combine(Config.WtRoot("o/r"), "plans-2"));

        Flows.Handle(new("offboard", "o/r"));
        Check(Directory.Exists(clone) && Directory.Exists(Wt(1)) && File.Exists(notes), "offboard refuses while a branch is unpushed, and keeps the notes");
        Flows.Handle(new("drop-worktree", "o/r", 1));
        Check(Directory.Exists(Wt(1)), "an unpushed worktree is kept");
        Flows.Handle(new("drop-worktree", "o/r", 2));
        Check(!Directory.Exists(Wt(2)) && !Directory.Exists(Path.Combine(Config.WtRoot("o/r"), "plans-2")), "a pushed one goes, with its plan");

        Git(Wt(1), "push", "-q", Path.Combine(Config.Workspace, "o_r.git"), "feature/issue-1:feature/issue-1");   // a URL, as Publish() does...
        Check(Repos.Unpushed(clone, "feature/issue-1"), "which updates no tracking ref");
        Git(Wt(1), "update-ref", "refs/remotes/origin/feature/issue-1", "feature/issue-1");   // ...then the ref
        Flows.Handle(new("offboard", "o/r"));
        Check(!Directory.Exists(clone) && !Directory.Exists(Config.WtRoot("o/r")) && !File.Exists(notes), "pushed work: the disk is freed, the notes go too");
        using var con = Db.Open();
        Equal(con.Rows("SELECT 1 FROM settings WHERE key = 'repo:o/r'").Count, 0, "and its settings");
    }

    // startup lists every repo of every installation: a cloned one is live with no call of its own, a new one is onboarded
    private static void Sync()
    {
        var api = GitHub.Api;
        GitHub.Api = (method, path, _, _) => method == "POST" ? new JsonObject { ["token"] = "ghs_i" }
            : path.StartsWith("/app/installations") ? new JsonArray(new JsonObject { ["id"] = 1 })
            : new JsonObject
            {
                ["repositories"] = new JsonArray([.. (path.EndsWith("page=1") ? Enumerable.Range(0, 100) : Enumerable.Range(100, 3))
                    .Select(i => new JsonObject { ["full_name"] = $"o/r{i}", ["default_branch"] = "dev" })]),
            };
        Directory.CreateDirectory(Config.CloneDir("o/r1"));
        Config.Repos.Clear();
        Submitted.Clear();
        Repos.Sync();
        Check(Config.Repos.Count == 103 && Config.Repos["o/r1"] == "dev" && Config.Repos["o/r0"] == "", "all pages; not live before its clone");
        Check(Submitted.Count == 102 && Submitted[0] == new JobSpec("onboard", "o/r0", Base: "dev") && Submitted.All(j => j.Repo != "o/r1"), "only the new ones");
        Config.Only = ["o/r5"];
        Submitted.Clear();
        Config.Repos.Clear();
        Repos.Sync();
        Check(Config.Repos.Keys.SequenceEqual(["o/r5"]) && Submitted is [{ Repo: "o/r5" }], "REPOS_ONLY: a local instance serves only these");
        Config.Only = [];
        GitHub.Api = api;
        Config.Repos["o/r"] = "main";
    }

    // the label goes by REST, never `gh pr edit`; a failure is logged, never raised
    private static void WrongLabel()
    {
        Reset();
        var api = GitHub.Api;
        GitHub.Api = (method, path, bearer, data) =>
        {
            api(method, path, bearer, data);
            throw new RookeryException("404");
        };
        Flows.Handle(new("wrong-label", "o/r", 12, Label: GitHub.Trigger));
        Flows.Handle(new("wrong-label", "o/r", 1, Label: GitHub.ReviewLabel));
        GitHub.Api = api;
        Equal(Text(Ghs.Select(g => string.Join(' ', g.Args))), "pr comment 12 --body-file - | issue comment 1 --body-file -", "a PR is never an issue to gh");
        Equal(Text(Apis.Select(a => $"{a.Method} {a.Path}")), "DELETE /repos/o/r/issues/12/labels/rookery%3Atrigger | DELETE /repos/o/r/issues/1/labels/rookery%3Apr-review", "removed");
        Check(Ghs[0].Input!.Contains("add `rookery:pr-review` or mention `@rookery-agent`"), "what to do instead");
    }

    // between the task loop and the review: a check may not edit, a write is committed
    private static void AfterSteps()
    {
        Remote("o/r", new()
        {
            ["app.txt"] = "x\n",
            [".rookery/workflow.json"] = """{"after": [{"agent": "sec", "mode": "check", "skills": ["verify"]}, {"agent": "docs", "mode": "write"}]}""",
            [".rookery/agents/sec.md"] = "---\nname: sec\n---\nLook.\n",
            [".rookery/agents/docs.md"] = "---\nname: docs\n---\nWrite.\n",
            [".rookery/skills/verify/SKILL.md"] = "---\nname: verify\n---\nv\n",
        });
        var wt = Planned(3, "- [x] one\n", "#3 task 1: one", ("CLAUDE.md", "Use spaces.\n"));   // the branch changes what steers the agent
        answer = (prompt, cwd) =>
        {
            if (prompt.StartsWith("Check the finished"))
            {
                Put("tampered\n", cwd, "CLAUDE.md");
                Put("x", cwd, "scratch.txt");
                return """<review>{"summary": "No holes.", "findings": []}</review>""" + "\nSTATUS: check-ok";
            }
            if (prompt.StartsWith("The tasks for"))
            {
                Put("docs\n", cwd, "docs.md");
                return "wrote docs\nSTATUS: step-done";
            }
            Put("x", cwd, "review.txt");   // the reviewer is read-only too
            return """<review>{"summary": "Fine.", "findings": [{"severity": "low", "title": "nit"}]}</review>""" + "\nSTATUS: review-ok";
        };
        var said = Approve(3);
        Equal(Text(Subjects(wt)), "#3 step docs | #3 task 1: one", "the write step's commit");
        Check(Read(wt, "CLAUDE.md") == "Use spaces.\n" && Git(wt, "status", "--porcelain") == "", "a check's and the reviewer's edits are reverted, nothing left for a later commit");
        Equal(Git(wt, "show", "--name-only", "--format=", "HEAD"), "docs.md", "only its own files");
        Equal(Text(Pushed), "https://github.com/o/r.git feature/issue-3:feature/issue-3", "pushed by URL");
        Check(!Repos.Unpushed(Config.CloneDir("o/r"), "feature/issue-3"), "and its tracking ref recorded");
        var (_, create, body) = Ghs.Single(g => g.Args is ["pr", "create", ..]);
        Check(create.Contains("--draft") && After(create, "--base") == "main", "a draft PR to base");
        Check(body!.StartsWith(Steering.ConfigWarning), "the branch touches CLAUDE.md");
        Check(body.Contains("## 🤖 Sec agent · check · rk:verify\n\n### 🟢 Looks good\n\n✅ **No findings**\n\nNo holes.\n\n<sub>rk:sec · rk:verify</sub>\n\n_Rookery reverted"), "the check\n" + body);
        Check(body.Contains("## 🤖 Docs agent · write\n\nwrote docs"), "the write step");
        Check(body.IndexOf("Sec agent") < body.IndexOf("Docs agent") && body.IndexOf("Docs agent") < body.IndexOf("## 🤖 Reviewer agent"), "in order");
        Check(body.Contains("## 🤖 Reviewer agent\n\n### 🟢 Looks good\n\n🔎 **1 finding** · ⚪ 1 low\n\nFine.\n\n| # |") && body.Contains("<sub>rk:reviewer</sub>"), "the review");
        Check(body.EndsWith(" · steps: sec, docs") && body.Contains("\n\nCloses #3\n\n---\nworkflow: o/r@"), "the end");
        Check(body.Contains("<details><summary>📋 Plan</summary>\n\n# Plan\n\nDo it.\n\n</details>"), "the plan leads the PR, folded");
        Check(body.Contains("## Tasks\n\n<details><summary>✅ 1. one</summary>\n\n> one\n\n</details>"), "a task an earlier run ticked is listed too");
        Check(Phases[^1] == "rookery:changes-wanted" && said.Contains("Changes wanted by sec"), "an edit in a check is flagged");

        // approve again: the committed write step is skipped, the check and the review run again
        var before = Calls.Select(c => c.Argv[^1]).ToList();
        said = Approve(3, "rookery:changes-wanted");
        Check(Calls.Count == 2 && Calls[0].Prompt.StartsWith("Check the") && Calls[1].Prompt.StartsWith("Review the"), "what runs again");
        Check(!Calls.Select(c => c.Argv[^1]).Intersect(before).Any(), "never in an earlier job's session");
        var (_, on, sections) = Ghs.Single(g => g.Args is ["pr", "comment", ..]);
        Check(on[2] == "https://github.com/o/r/pull/1" && sections!.Contains("Sec agent"), "its sections go on the open PR");
        Check(!sections!.Contains("📋 Plan"), "the plan is in the PR body once, not in every comment");
        Check(Submitted is [{ Kind: "memory", Repo: "o/r", Job: > 0 }], "a finished job teaches the repo's notes");
    }

    // STATUS is held to the step's mode
    private static void HeldToMode()
    {
        Planned(4, "- [x] one\n");
        foreach (var (check, write, want) in new[] { ("step-done", "", "step sec replied `STATUS: step-done`"), ("check-ok", "check-ok", "step docs replied"), ("check-ok", "failed", "step docs reported failed") })
        {
            answer = (prompt, _) => prompt.StartsWith("Check the") ? """<review>{"summary": "s", "findings": []}</review>""" + $"\nSTATUS: {check}" : $"x\nSTATUS: {write}";
            Check(Approve(4).Contains(want) && Phases[^1] == "rookery:error" && Pushed.Count == 0, $"{want}: {Said[^1]}");
        }
    }

    // a plan with no tasks has nothing to approve: it asks instead, and implement refuses before any call
    private static void NoTasks()
    {
        Reset();
        answer = (_, cwd) =>
        {
            Put("Nothing to do: misfiled.\n", Config.WtRoot("o/r"), "plans-5", "tasks.md");
            Put("x", cwd, "stray.txt");
            return "Misfiled.\n\nReply `approve` to implement.\nSTATUS: plan-ready";
        };
        Flows.Handle(new("start", "o/r", 5, "t", "b"));
        Check(Phases[^1] == "rookery:awaiting-input" && !Said[^1].Contains("`approve`") && Said[^1].Contains("no tasks"), "it asks: " + Said[^1]);
        Check(!File.Exists(Path.Combine(Wt(5), "stray.txt")), "planning changes no code");
        Check(After(Calls[0].Argv, "--agent") == "rk:planmaker" && Calls[0].Argv.Contains("--session-id"), "the planner, in a new session");
        Check(Approve(5).Contains("no tasks") && Calls.Count == 0, "implement refuses");
        Reset();
        Phase("rookery:awaiting-input");
        Say(5, "use sqlite");
        Check(Calls is [var reply] && reply.Argv.Contains("--resume") && reply.Prompt.Contains("use sqlite"), "a reply goes on in the plan's session");
        Reset();
        Phase("rookery:implementing");
        Say(5, "approve");
        Check(Calls.Count == 0 && Said.Count == 0 && Submitted.Count == 0, "no phase takes a comment while it runs");
    }

    // each job's steps are in the run log, so "failed at task 2 of 3" is readable
    private static void TaskLoop()
    {
        up = Remote("o/r", new() { ["app.txt"] = "a\n" });
        var wt = Planned(5, "- [ ] one\n- [ ] two\n- [ ] three\n");
        answer = (_, cwd) =>
        {
            Put("code", cwd, $"{Calls.Count}.txt");
            return Calls.Count == 1 ? "did it\nSTATUS: task-done" : "could not\nSTATUS: failed";
        };
        var said = Approve(5);
        var steps = Steps();
        Equal(string.Join(' ', steps.Select(s => s.What)), "base phase task claude tick commit task claude error phase", "the steps");
        Check(steps[6].Detail.ToJsonString() == """{"i":2,"of":3,"text":"two"}""", "the task it failed at, and of how many");
        Check(S(steps[8].Detail["message"]).Contains("task 2 (two) reported failed") && steps[8].Detail["frame"] is null, "logged, and no bug of ours");
        Check(said.Contains("task 2 (two) reported failed") && Phases[^1] == "rookery:error" && Pushed.Count == 0, "and commented");
        Check(Read(wt, "agent-plans", "5", "tasks.md") == "- [x] one\n- [ ] two\n- [ ] three\n" && Subjects(wt)[0] == "#5 task 1: one", "what was done is committed");
        Check(Shell.Active.IsEmpty, "a finished job is no longer active");
        // approve after an error resumes at the first unticked task
        answer = (prompt, _) => prompt.StartsWith("Review the") ? Reviewed : "ok\nSTATUS: task-done";
        said = Approve(5, "rookery:error");
        Equal(Text(Subjects(wt)), "#5 task 3: three | #5 task 2: two | #5 task 1: one | plan", "a commit per task");
        Check(Calls.Count == 3 && Phases[^1] == "rookery:done" && said.StartsWith("Draft PR: https://github.com/o/r/pull/"), "then the PR: " + said);
        // past the cap: no call at all
        Planned(9, string.Concat(Enumerable.Range(0, 16).Select(i => $"- [ ] t{i}\n")));
        Check(Approve(9).Contains("16 tasks exceeds the 15-task cap") && Calls.Count == 0, "MAX_TASKS");
    }

    // local_plans: tasks.md is read and ticked beside the worktree, and only the code is committed
    private static void LocalPlans()
    {
        var outside = Path.Combine(Config.WtRoot("o/r"), "plans-6");
        Put("- [ ] one\n- [ ] two\n", outside, "tasks.md");
        answer = (prompt, cwd) =>
        {
            if (prompt.StartsWith("Review the"))
                return Reviewed;
            Check(prompt.Contains($"{Path.GetFullPath(outside)}/decisions.md"), "where the decisions go");
            if (Calls.Count == 2)   // a verify task the box cannot run: no edits, not a failure
                return "Build ok; tests need Windows.\nSTATUS: task-unverified";
            Put("code", cwd, "task-0.txt");
            return "did it\nSTATUS: task-done";
        };
        Approve(6);
        var body = Ghs.Single(g => g.Args is ["pr", "create", ..]).Input!;
        Check(body.StartsWith("## ⚠️ Not verified here\n\n**Task 2.** Build ok; tests need Windows.\n\n## Tasks\n\n") && body.Contains("⚠️ 2. two"), "first in the PR\n" + body);
        Equal(Read(outside, "tasks.md"), "- [x] one\n- [x] two\n", "ticked there");
        Equal(Text(Py.SplitLines(Git(Wt(6), "log", "--format=%s", "--name-only", "origin/main..HEAD")).Where(l => l != "")), "#6 task 2: two | #6 task 1: one | task-0.txt", "an empty commit still marks a task");
        Check(Phases[^1] == "rookery:done", "not an error");
    }

    private static void PullRequest(int n, Dictionary<string, string?> files)
    {
        Git(up, "checkout", "-q", "-b", $"pr{n}", "origin/main");
        foreach (var (name, text) in files)
            Put(text!, up, name);
        Git(up, "add", "-A");
        Git(up, "commit", "-qm", $"pr {n}");
        Git(up, "push", "-q", "origin", $"HEAD:refs/pull/{n}/head");
        Git(up, "checkout", "-q", "main");
    }

    // a PR's head, detached, beside the issue worktrees, with its base fetched for the diff
    private static void PrWorktree()
    {
        PullRequest(7, new() { ["feat.txt"] = "x\n" });
        var c = Config.Ctx("o/r", 7);
        var wt = PrReview.Worktree(c, "main");
        Check(wt == Path.Combine(Config.WtRoot("o/r"), "pr-7") && Git(wt, "diff", "--name-only", "origin/main...HEAD") == "feat.txt", "where");
        Equal(Git(wt, "rev-parse", "--abbrev-ref", "HEAD"), "HEAD", "detached: nothing to commit to");
        Put("x", wt, "junk.txt");
        Check(PrReview.Worktree(c, "main") == wt && !File.Exists(Path.Combine(wt, "junk.txt")), "a leftover is replaced");
        PrReview.Drop(c);
        Check(!Directory.Exists(wt) && !Git(c.Path, "worktree", "list").Contains("pr-7"), "gone");
    }

    // the diff whole, minus lockfiles, cut at a file boundary past DiffCap
    private static void PrDiff()
    {
        PullRequest(17, new() { ["a.txt"] = "a\n", ["b.txt"] = new string('b', 300) + "\n", ["c.txt"] = "c\n", ["package-lock.json"] = "{}\n", ["web/yarn.lock"] = "x\n" });
        var c = Config.Ctx("o/r", 17);
        var wt = PrReview.Worktree(c, "main");
        var diff = PrReview.Diff(wt, "main");
        Check(diff.Contains("package-lock.json |") && !diff.Contains("+{}") && !diff.Contains("+x"), "the stat names lockfiles, the diff skips them");
        Check(diff.Contains("+a\n") && diff.Contains("+c\n") && !diff.Contains("read them with Read"), "whole");
        var cap = Config.DiffCap;
        Config.DiffCap = 400;
        diff = PrReview.Diff(wt, "main");
        Config.DiffCap = cap;
        Check(diff.Contains("+a\n") && !diff.Contains("+bbb") && !diff.Contains("+c\n"), "cut whole files, at the first that does not fit");
        Check(diff.EndsWith("read them with Read:\n\n- b.txt\n- c.txt"), "and names them: " + diff[^100..]);
        PrReview.Drop(c);
    }

    // one comment-type review; a failure is a PR comment, never a phase label on the PR
    private static void PrReviews()
    {
        PullRequest(8, new() { ["app.txt"] = "b\n" });
        var pr = Prs["o/r 8"] = new() { ["title"] = "Fix", ["body"] = null, ["baseRefName"] = "main", ["isCrossRepository"] = false, ["state"] = "OPEN", ["headRefOid"] = "abc1234def" };
        var wt = Path.Combine(Config.WtRoot("o/r"), "pr-8");
        answer = (_, _) => """<review>{"summary": "Breaks x.", "findings": [{"severity": "high", "title": "bug", "where": "app.txt:1"}, {"severity": "low", "title": "typo", "where": "nope.txt:1"}]}</review>""" + "\nSTATUS: changes-needed";
        var job = new JobSpec("pr-review", "o/r", 8, "Fix", Note: "look at the migration", Comment: 55, Label: GitHub.ReviewLabel, Requested: true, By: "bob");
        Reset();
        Flows.Handle(job);
        var (argv, prompt, cwd) = Calls.Single();
        Check(cwd == wt && !Directory.Exists(wt) && !Directory.Exists(Wt(8)), "in the PR's worktree, gone after; never an issue's");
        Check(prompt.Contains($"This worktree, {Path.GetFullPath(wt)}, is") && prompt.Contains("`git diff origin/main...HEAD`") && prompt.Contains("+b\n"), "no first turn spent finding the change");
        Check(prompt.Contains("look at the migration") && After(argv, "--agent") == "rk:pr-reviewer", "the note, and who");
        var posted = Ghs.Single(g => g.Args is ["pr", "review", "8", "--comment", "--body-file", "-"]).Input!;
        Check(posted.StartsWith("## 🔴 Changes needed\n\n🔎 **2 findings** · 🔴 1 high · ⚪ 1 low\n\nBreaks x.\n\n| #") && posted.Contains("❔") && posted.EndsWith("<sub>rk:pr-reviewer</sub>\n"), "the review\n" + posted);
        Equal(Text(Apis.Select(a => $"{a.Method} {a.Path} {a.Data?.ToJsonString()}")), """POST /repos/o/r/issues/comments/55/reactions {"content":"eyes"} | DELETE /repos/o/r/issues/8/labels/rookery%3Apr-review  | """
            + """DELETE /repos/o/r/pulls/8/requested_reviewers {"reviewers":["rookery-agent"]}""", "👀, then the triggers gone");
        Check(Phases.Count == 0 && Said.Count == 0 && Submitted is [{ Kind: "memory" }], "no phase, no issue comment, a memory job");

        // the same head again, with no note: no claude call, one comment, the trigger still cleaned up
        Reset();
        Flows.Handle(job with { Note = "", Comment = null, Requested = false });
        Check(Calls.Count == 0 && Ghs[^1].Input!.StartsWith("Already reviewed at `abc1234`.") && Apis[^1].Method == "DELETE", "nothing new to look at");
        var skipped = Submitted.Single();
        Flows.Handle(job with { Note = "and the tests?" });
        pr["headRefOid"] = "fff0000";
        Flows.Handle(job with { Note = "" });
        Equal(Calls.Count, 2, "a note, or a new head, reviews again");
        Reset();
        Flows.Handle(skipped);
        Check(Calls.Count == 0 && Statuses("memory") == "", "a skipped review has nothing to remember: no memory run at all");

        pr["isCrossRepository"] = true;
        Flows.Handle(job with { Comment = null, Requested = false });
        Check(Calls.Count == 0 && Ghs[^1].Args is ["pr", "comment", "8", ..] && Ghs[^1].Input!.Contains("from forks"), "a fork is refused before anything runs");
        Equal(Apis[0].Path, "/repos/o/r/issues/8/reactions", "no comment: 👀 on the PR");
        (pr["isCrossRepository"], pr["state"]) = (false, "MERGED");
        Flows.Handle(job with { Note = "again" });
        Check(Ghs[^1].Input!.Contains("This pull request is merged;"), "nor a closed one");
        Check(Phases.Count == 0 && Said.Count == 0 && Ghs.All(g => g.Args[0] == "pr"), "never a phase label or gh issue on a PR");
        Equal(Statuses("pr-review"), "ok ok ok ok failed failed", "the run log");
    }

    // an owner with nothing to run on fails at Pin()'s first line: no fetch, no claude call, the keys link
    private static void NoKey()
    {
        Reset();
        Config.Repos["acme/r"] = "main";   // no clone: a fetch would fail in its own way
        Flows.Handle(new("start", "acme/r", 4, "t", ""));
        Check(Said.Single() is var said && said.StartsWith($"Agent error: no API key for **acme**. Add a key at {Config.PublicUrl}/portal.html#keys and select it.") && !said.Contains("```"), "the link works: " + Said[0]);
        Check(Said[0].Contains("add `rookery:trigger` again") && Phases.SequenceEqual(["rookery:error"]), "how to go on");
        Reset();
        Flows.Handle(new("pr-review", "acme/r", 8, Label: GitHub.ReviewLabel));
        Check(Ghs.Single() is var (_, args, input) && args is ["pr", "comment", "8", ..] && input!.Contains("portal.html#keys") && input.Contains("add `rookery:pr-review` again"), "on the PR");
        Check(Said.Count == 0 && Phases.Count == 0 && Calls.Count == 0, "no phase label there");
        Config.Repos.TryRemove("acme/r", out _);
    }

    // a job's transcripts read back, keeping calls and errors, never contents
    private static void Digests()
    {
        static string Line(string kind, params JsonObject[] content) =>
            new JsonObject { ["type"] = kind, ["message"] = new JsonObject { ["content"] = new JsonArray([.. content]) } }.ToJsonString();
        static JsonObject Said(string text) => new() { ["type"] = "text", ["text"] = text };
        static JsonObject Use(string tool, string key, string value) => new() { ["type"] = "tool_use", ["name"] = tool, ["input"] = new JsonObject { [key] = value } };
        var home = Config.ClaudeHome;
        Config.ClaudeHome = Path.Combine(Config.Workspace, "claude-home");
        var transcript = Path.Combine(Config.ClaudeHome, "projects", "-ws-o-r", "sid-1.jsonl");
        Put(string.Join("\n",
            Line("user", Said("the task prompt")),
            Line("assistant", Said("Let me look."), Use("Read", "file_path", "src/app.py")),
            Line("user", new JsonObject { ["type"] = "tool_result", ["content"] = "SECRET FILE CONTENTS", ["is_error"] = false }),
            Line("assistant", Use("Bash", "command", "npm test \\\n  " + string.Concat(Enumerable.Repeat("-x ", 100)))),
            Line("user", new JsonObject { ["type"] = "tool_result", ["is_error"] = true, ["content"] = new JsonArray(Said(string.Join("\n", Enumerable.Range(0, 8).Select(i => $"err {i}")))) }),
            "not json",
            Line("assistant", Said("Done.\nSTATUS: task-done" + new string('z', 4000)))), transcript);
        var c = Config.Ctx("o/r", 30);
        Db.Begin(c, "implement");
        Db.Step("o/r", "claude", ("key", "task-0"), ("status", "task-done"), ("usd", 0.1), ("sid", "sid-1"));
        Db.Step("o/r", "claude", ("key", "task-1"), ("status", "failed"), ("usd", 0.1), ("sid", "gone"));   // no transcript: skipped
        Db.Step("o/r", "claude", ("key", "old"), ("status", "task-done"), ("usd", 0.1));                     // logged before sid was
        learned = Shell.Active["o/r"].Id;
        Db.Finish("o/r", "failed");
        var digest = Notes.Digest(learned);
        Check(digest.StartsWith("## task-0 (STATUS: task-done)\n- Read: src/app.py\n- Bash: npm test \\ -x -x"), "the calls\n" + digest);
        Check(!digest.Contains("SECRET") && !digest.Contains("the task prompt") && !digest.Contains("Let me look"), "no file contents, no prompt");
        Check(digest.Contains("    ! err 4") && !digest.Contains("err 5"), "a failed call's first 5 lines");
        Check(digest.Contains("\nReply:\nDone.") && Py.SplitLines(digest).Max(l => l.Length) <= 3006, "the last reply, cut");
        Check(!digest.Contains("task-1") && !digest.Contains("## old"), "only what has a transcript");
        var cap = Config.DigestCap;
        Config.DigestCap = 500;
        Check(Notes.Digest(learned) is var cut && cut.StartsWith("(earlier calls cut)") && cut.Length < 600, "the tail, where a failure is");
        Config.DigestCap = cap;
        // Copilot's own log: same digest, from its events
        static string Event(string type, string data) => $$"""{"type":"{{type}}","data":{{data}}}""";
        Put(string.Join("\n",
            Event("tool.execution_start", """{"toolName":"view","arguments":{"path":"a.py"}}"""),
            Event("tool.execution_complete", """{"success":true,"result":{"content":"SECRET"}}"""),
            Event("tool.execution_start", """{"toolName":"bash","arguments":{"command":"npm test"}}"""),
            Event("tool.execution_complete", """{"success":true,"shellExecution":{"exitCode":3},"result":{"content":"1 failing"}}"""),
            Event("tool.execution_complete", """{"success":false,"error":{"message":"no such path"},"result":{"content":"x"}}"""),
            Event("assistant.message", """{"content":"Done."}"""), Event("assistant.message", """{"content":""}""")), Config.CopilotHome("o/r"), "session-state", "sid-2", "events.jsonl");
        Db.Begin(c, "implement");
        Db.Step("o/r", "claude", ("key", "task-0"), ("status", "task-done"), ("harness", "copilot"), ("sid", "sid-2"));
        var onCopilot = Shell.Active["o/r"].Id;
        Db.Finish("o/r", "ok");
        Equal(Notes.Digest(onCopilot), "## task-0 (STATUS: task-done)\n- view: a.py\n- bash: npm test\n    ! 1 failing\n    ! no such path\nReply:\nDone.", "copilot's digest");
        // OpenCode's: what its script kept
        Put(string.Join("\n",
            """{"type":"tool_use","part":{"tool":"read","state":{"status":"completed","input":{"path":"a.py"},"output":"SECRET"}}}""",
            """{"type":"tool_use","part":{"tool":"shell","state":{"status":"completed","input":{"command":"npm test"},"output":"1 failing","metadata":{"metadata":{"exit":3}}}}}""",
            """{"type":"tool_use","part":{"tool":"shell","state":{"status":"error","input":{"command":"gh pr"},"error":"Permission denied: shell"}}}""",
            """{"type":"text","part":{"text":"Done."}}"""), Config.OpenCodeHome("o/r"), "sessions", "sid-3.jsonl");
        Db.Begin(c, "implement");
        Db.Step("o/r", "claude", ("key", "task-0"), ("status", "task-done"), ("harness", "opencode"), ("sid", "sid-3"));
        var onOpenCode = Shell.Active["o/r"].Id;
        Db.Finish("o/r", "ok");
        Equal(Notes.Digest(onOpenCode), "## task-0 (STATUS: task-done)\n- read: a.py\n- shell: npm test\n    ! 1 failing\n- shell: gh pr\n    ! Permission denied: shell\nReply:\nDone.", "opencode's digest");
        // with RUN_AS, a 0700 project dir hides the transcript from us: found and read as RUN_AS
        var (sh, ran) = (Shell.Sh, new List<string[]>());
        Config.RunAs = "runner";
        Shell.Sh = (args, _, _, _, _, _) =>
        {
            ran.Add(args);
            return args.Contains("sid-1.jsonl") ? File.ReadAllText(transcript) : "";
        };
        Check(Notes.Digest(learned) == digest && ran.Count == 2 && ran.All(a => a is ["sudo", "-n", "-u", "runner", "find", ..]), "the same digest");
        (Shell.Sh, Config.RunAs, Config.ClaudeHome) = (sh, "", home);
        Config.ClaudeHome = Path.Combine(Config.Workspace, "claude-home");   // Remembers() reads it too
    }

    private static long learned;

    // the notes are written by us, from a checked reply; the call has no tools and an empty cwd, and never comments or labels
    private static void Remembers()
    {
        static string Tagged(string notes, string status = "memory-updated") => $"<notes>{notes}</notes>\nSTATUS: {status}";
        Reset();
        var replies = new Queue<string>();
        answer = (_, cwd) =>
        {
            Check(!Directory.EnumerateFileSystemEntries(cwd).Any(), "an empty cwd: nothing to read or edit");
            return replies.Dequeue();
        };
        var (job, file) = (new JobSpec("memory", "o/r", 30, Job: learned), Config.MemoryFile("o/r"));
        void Remember(string why, string want, params string[] said)
        {
            foreach (var s in said)
                replies.Enqueue(s);
            Flows.Handle(job);
            Check(replies.Count == 0, why + ": calls");
            Equal(Read(file), want, why);
        }
        const string First = "- Tests: `npm test`, needs `-x`.";
        Remember("written", First, Tagged($"\n{First}\n"));
        var (argv, prompt, _) = Calls[0];
        Check(After(argv, "--model") == "haiku" && After(argv, "--max-turns") == "1" && After(argv, "--tools") == "", "a small call");
        Check(!argv.Any(a => a.StartsWith("--plugin-dir") || a.StartsWith("--append-system-prompt") || a == "--agent") && argv.Contains("Bash(rtk proxy:*)"), "nothing steers it");
        Check(prompt.Contains("npm test") && prompt.Contains("<current-notes>\n\n</current-notes>") && prompt.Contains("At most 8000\ncharacters"), "its prompt");
        Remember("no marker", First, "no marker at all", "still none");   // the re-ask
        Remember("no tags", First, "STATUS: memory-updated");
        Remember("another status", First, Tagged("x", "plan-ready"));
        var over = new string('x', 8001);
        Remember("a rewrite that changes nothing", First, Tagged(over), Tagged("short", "memory-unchanged"));
        Remember("a rewrite with no tags", First, Tagged(over), "STATUS: memory-updated");
        Remember("one rewrite", "- Rewritten.", Tagged(over), Tagged("\n- Rewritten.\n"));
        Check(Calls[^1].Prompt.Contains("8,001") && Calls[^1].Prompt.Contains("<current-notes>\n" + over), "it sees the long notes");
        var long1 = new string('z', 7990);
        Remember("still too long: cut at a line break, never failed", long1, Tagged(over), Tagged(long1 + "\n" + new string('w', 20)));
        Remember("unchanged writes nothing", long1, Tagged("stale", "memory-unchanged"));
        Check(Calls[^1].Prompt.Contains(long1), "the next call sees the current notes");
        Equal(Statuses("memory"), "ok failed failed failed failed failed ok ok ok", "the run log");
        Check(Said.Count == 0 && Phases.Count == 0 && Ghs.Count == 0 && Submitted.Count == 0, "a side channel");
        using var con = Db.Open();
        var steps = con.Rows("SELECT detail FROM steps WHERE what = 'remembered' ORDER BY rowid").Select(r => Py.Loads((string)r[0]!)!).ToList();
        Check(steps.Select(s => (int)s["chars"]!).SequenceEqual([First.Length, 12, 7990]) && steps.All(s => (long)s["source"]! == learned), "what each wrote");
    }

    // kills the running claude, refuses any next call, ends like any failure
    private static void Cancels()
    {
        Planned(16, "- [ ] slow\n- [ ] next\n");
        answer = (_, _) => Real(Child.Args("sleep"), track: "o/r");   // stands in for claude
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var run = Task.Run(() => Approve(16));
        while (Shell.Active.GetValueOrDefault("o/r")?.Proc is null || Calls.Count == 0)
        {
            Thread.Sleep(10);
            if (clock.Elapsed.TotalSeconds > 20)
                break;
        }
        while (!Shell.Active.TryGetValue("o/r", out var active) || !Shell.Cancel("o/r", active.Id, "bob"))
            Thread.Sleep(10);
        Check(run.Wait(20_000), "killed, not waited out");
        Equal(Text(Said), "Agent error:\n\n```\nCancelled from the Rookery UI by @bob.\n```", "what happened, not the kill's noise");
        Check(Calls.Count == 1 && Phases[^1] == "rookery:error" && Statuses("implement").EndsWith(" cancelled"), "no next call");
        Equal(Submitted.Count, 0, "a cancelled job teaches the notes nothing");
        Db.Begin(Config.Ctx("o/r", 16), "implement");   // cancelled between tasks: nothing to kill
        Check(Shell.Cancel("o/r", Shell.Active["o/r"].Id, "bob"), "but taken");
        Throws(() => Db.CheckCaps("o/r"), "Cancelled", "and the next claude call never starts");
        Db.Finish("o/r", "cancelled");
    }

    /// <summary>feature/issue-n on GitHub as Implement left it, from before main moved, with its open PR.</summary>
    private static string Branch(int n, string from, string file = "app.txt", string mergeable = "CONFLICTING")
    {
        Git(up, "checkout", "-q", "-b", $"feature/issue-{n}", from);
        Put("- [x] one\n", up, "agent-plans", $"{n}", "tasks.md");
        Put($"branch {n}\n", up, file);
        Git(up, "add", "-A");
        Git(up, "commit", "-qm", $"#{n} task 1: one");
        Git(up, "push", "-q", "origin", $"feature/issue-{n}");
        Git(up, "checkout", "-q", "main");
        Prs[$"o/r feature/issue-{n}"] = new() { ["state"] = "OPEN", ["url"] = $"https://github.com/o/r/pull/{n}", ["mergeable"] = mergeable, ["mergeStateStatus"] = "DRAFT" };
        return Wt(n);
    }

    private static void Follow(int n, string body, Func<string, string>? reply = null)
    {
        Reset();
        answer = (prompt, cwd) => prompt.StartsWith("Review the") ? Reviewed : reply!(cwd);
        Say(n, body);
    }

    // a mention once the draft PR is open: an answer, or a change pushed and reviewed
    private static void FollowUps()
    {
        up = Remote("o/r", new() { ["app.txt"] = "a\n" });
        var old = Git(up, "rev-parse", "HEAD");
        Merge(up, new() { ["app.txt"] = "main\n" });

        Phase("rookery:done");
        Follow(20, "thanks, looks good");
        Check(Said.Count == 0 && Calls.Count == 0 && Submitted.Count == 0, "ordinary talk on a done issue: nothing");
        Reset();
        Say(20, "@rookery-agent", comment: 7);
        Check(Apis is [(_, "/repos/o/r/issues/comments/7/reactions", _)] && Said.Single().StartsWith("Mention `@rookery-agent` with what to change") && Calls.Count == 0, "no note: how to ask");
        Phase("rookery:changes-wanted");
        Follow(20, "@rookery-agent why sqlite?");
        Check(Said.Single().StartsWith("This issue has no open pull request") && Calls.Count == 0, "no open PR: say so");

        // a conflict with base: the orchestrator merges, the agent resolves, one merge commit, pushed, reviewed
        string Resolve(string cwd)
        {
            var asked = Calls[^1].Prompt;
            Check(asked.Contains("- app.txt") && asked.Contains("in progress"), "the conflicted files are named");
            Check(Read(cwd, "app.txt").Contains("<<<<<<< "), "and the markers are there");
            Put("main and branch\n", cwd, "app.txt");
            return "Merged main; kept both lines.\nSTATUS: changed";
        }
        var wt = Branch(21, old);
        Follow(21, "@rookery-agent pull the latest from main branch and resolve the conflicts", Resolve);
        var log = Git(wt, "log", "-1", "--format=%s %p").Split(' ');
        Check(string.Join(' ', log[..3]) == "#21 merge main" && log.Length == 5, "one merge commit, carrying the resolution: " + Text(Said));
        Check(Read(wt, "app.txt") == "main and branch\n" && Git(wt, "status", "--porcelain") == "", "clean");
        Equal(Git(wt, "merge-base", "origin/main", "HEAD"), Git(up, "rev-parse", "main"), "base is in");
        Check(Pushed.Count == 1 && Calls.Count == 2 && Calls[0].Cwd == wt, "pushed after the review");
        Check(Said[^1].StartsWith("Merged main; kept both lines.\n\nUpdated: https://github.com/o/r/pull/21"), Said[^1]);
        Equal(Text(Phases), "rookery:reviewing | rookery:done", "phases");
        var on = Ghs.Single(g => g.Args is ["pr", "comment", ..]).Input!;
        Check(on.StartsWith("## 🤖 Follow-up\n\n> pull the latest") && on.Contains("## 🤖 Reviewer agent"), "on the open PR");

        // a marker left in, or an answer with conflicts open: it fails, and nothing half-merged stays
        foreach (var (n, reply, want) in new[] { (22, "done\nSTATUS: changed", "markers are still in app.txt"), (23, "it is fine\nSTATUS: answered", "answered` with merge conflicts") })
        {
            wt = Branch(n, old);
            Follow(n, "@rookery-agent resolve the conflicts", _ => reply);
            Check(Phases.SequenceEqual(["rookery:error"]) && Said[^1].Contains("Agent error") && Said[^1].Contains(want), want + ": " + Said[^1]);
            Check(Git(wt, "status", "--porcelain") == "" && Git(wt, "rev-parse", "HEAD") == Git(wt, "rev-parse", $"origin/feature/issue-{n}") && Pushed.Count == 0, "nothing published");
        }
        Phase("rookery:error");   // a failed follow-up can be asked again
        Follow(22, "@rookery-agent try again: resolve the conflicts", Resolve);
        Check(Pushed.Count == 1 && Phases[^1] == "rookery:done", "again: " + Text(Said));
        Phase("rookery:changes-wanted");

        // a question: an answer on the issue, any edit reverted, no merge, no push, the phase unchanged
        wt = Branch(24, old, mergeable: "MERGEABLE");
        Follow(24, "@rookery-agent why sqlite?", cwd =>
        {
            Check(!Calls[^1].Prompt.Contains("Rookery merged") && !Calls[^1].Prompt.Contains("in progress"), "no merge");
            Put("oops\n", cwd, "app.txt");
            return "Because the tests use it.\nSTATUS: answered";
        });
        Equal(Text(Said), "Because the tests use it.\n\n_Rookery reverted the edits to app.txt: an answer changes nothing._", "the answer");
        Check(Phases.Count == 0 && Pushed.Count == 0 && Calls.Count == 1 && Read(wt, "app.txt") == "branch 24\n", "and nothing else");
        // someone pushed to the PR since: the worktree moves up to it, never resets it
        Git(up, "checkout", "-q", "feature/issue-24");
        Put("x\n", up, "x.txt");
        Git(up, "add", "-A");
        Git(up, "commit", "-qm", "a person's fix");
        Git(up, "push", "-q", "origin", "feature/issue-24");
        Git(up, "checkout", "-q", "main");
        Follow(24, "@rookery-agent and now?", _ => "Still fine.\nSTATUS: answered");
        Check(Git(wt, "log", "-1", "--format=%s") == "a person's fix" && Said.SequenceEqual(["Still fine."]) && Pushed.Count == 0, "at the PR's head");
        // a change asked for in words: one follow-up commit, pushed
        Follow(24, "@rookery-agent set x to y\nand nothing else", cwd =>
        {
            Put("y\n", cwd, "x.txt");
            Put("- [x] one\n- [ ] more\n", cwd, "agent-plans", "24", "tasks.md");
            return "Set x to y.\nSTATUS: changed";
        });
        Check(Git(wt, "log", "-1", "--format=%s") == "#24 follow-up: set x to y" && Pushed.Count == 1, "committed");
        Equal(Read(wt, "agent-plans", "24", "tasks.md"), "- [x] one\n", "a follow-up adds no tasks");
        // both moved: never forced
        Git(wt, "commit", "-q", "--allow-empty", "-m", "only here");
        Git(up, "checkout", "-q", "feature/issue-24");
        Git(up, "pull", "-q", "--ff-only", "origin", "feature/issue-24");
        Git(up, "commit", "-q", "--allow-empty", "-m", "only there");
        Git(up, "push", "-q", "origin", "feature/issue-24");
        Git(up, "checkout", "-q", "main");
        Follow(24, "@rookery-agent and now?");
        Check(Said[^1].Contains("have both moved, and Rookery never force-pushes") && Calls.Count == 0 && Pushed.Count == 0, Said[^1]);

        // a clean base merge, then an answer: HEAD moved, so it is pushed and reviewed
        wt = Branch(25, old, "other.txt", "MERGEABLE");
        Follow(25, "@rookery-agent is main in?", _ => Calls[^1].Prompt.Contains("It merged cleanly") ? "Main is in now.\nSTATUS: answered" : "no");
        Check(Git(wt, "log", "-1", "--format=%s") == "#25 merge main" && Pushed.Count == 1 && Calls.Count == 2 && Phases[^1] == "rookery:done", "published");
        Check(Statuses("follow-up").StartsWith("ok ok ok failed failed ok"), "a job of its own in the run log: " + Statuses("follow-up"));

        // asked on the PR itself, #30 of issue 26: the same, answered there; the phase stays the issue's
        wt = Branch(26, old, "other.txt", "MERGEABLE");
        Prs["o/r 30"] = Prs["o/r feature/issue-26"];
        void OnPr(string body, Func<string, string>? reply = null)
        {
            Reset();
            answer = (prompt, cwd) => prompt.StartsWith("Review the") ? Reviewed : reply!(cwd);
            Flows.Handle(new("continue", "o/r", 26, Body: body, Pr: 30, Comment: 8));
        }
        OnPr("@rookery-agent why?", _ => "Because.\nSTATUS: answered");
        Check(Said.SequenceEqual(["PR 30: Because."]) && Phases.Count == 0 && Calls.Single().Prompt.Contains("commented on the pull request:"), "an answer: " + Text(Said));
        Equal(Apis[0].Path, "/repos/o/r/issues/comments/8/reactions", "👀 on the mention");
        OnPr("@rookery-agent set it to z", cwd =>
        {
            Put("z\n", cwd, "other.txt");
            return "Set to z.\nSTATUS: changed";
        });
        Check(Pushed.Count == 1 && Git(wt, "log", "-1", "--format=%s") == "#26 follow-up: set it to z" && Text(Phases) == "rookery:reviewing | rookery:done", "a change, on issue 26's branch");
        Check(Said.Count == 0 && Ghs.Single(g => g.Args is ["pr", "comment", ..]).Input!.StartsWith("## 🤖 Follow-up\n\n> set it to z\n\nSet to z."), "told once, on the PR: " + Text(Said));
        OnPr("@rookery-agent drop the cache", _ => "no\nSTATUS: failed");
        Check(Said.Single().StartsWith("PR 30: Agent error") && Phases.SequenceEqual(["rookery:error"]), "a failure: " + Text(Said));
        // never an approval, never a reply to a plan: under any phase
        foreach (var label in new[] { "rookery:awaiting-approval", "rookery:awaiting-input" })
        {
            Phase(label);
            OnPr("approve\n@rookery-agent");
            Check(Calls.Count == 0 && Phases.Count == 0 && Said.Single().StartsWith("PR 30: A follow-up starts only when issue #26 has"), $"{label}: {Text(Said)}");
        }
        Phase("rookery:changes-wanted");
        OnPr("approve\n@rookery-agent", _ => "Nothing to do.\nSTATUS: answered");
        Check(Calls.Count == 1 && Statuses("implement") == "", "a note, not an approval: " + Text(Said));
        Prs["o/r 30"] = new() { ["state"] = "MERGED" };
        OnPr("@rookery-agent and now?");
        Check(Said.Single().StartsWith("PR 30: This pull request is not open") && Calls.Count == 0, "merged since");
    }

    // one issue, two repos: the home's labels, comments and session; a branch, commits and a PR in each
    private static void Companions()
    {
        Remote("o/front", new() { ["app.txt"] = "front\n", ["CLAUDE.md"] = "Frontend rule.\n" });
        Remote("o/back", new()
        {
            ["app.txt"] = "back\n",
            [".rookery/workflow.json"] = """{"with": ["o/front"], "after": [{"agent": "scope-checker", "mode": "check"}]}""",
        });
        foreach (var repo in new[] { "o/back", "o/front", "o/shop", "o/admin" })
            Config.Repos[repo] = "main";
        string Front(int n) => Path.Combine(Config.WtRoot("o/front"), $"back-issue-{n}");
        var plans = Path.Combine(Config.WtRoot("o/back"), "plans-12");

        // planning: the companion mounted, the notice before the plan call, nothing written in the companion
        comments = "earlier\n<!-- rookery:with o/admin -->";
        answer = (_, cwd) =>
        {
            Equal(Said.Count, 1, "the notice went out before the plan call");
            Put("planner was here\n", Front(12), "app.txt");
            Put("x", cwd, "stray.txt");
            Put("- [ ] change both\n- [ ] backend only\n", plans, "tasks.md");
            Put("# Plan\n", plans, "plan.md");
            return "Plan.\nSTATUS: plan-ready";
        };
        Flows.Handle(new("start", "o/back", 12, "Add discount", "Show it on o/front and o/shop. o/admin too."));
        Equal(Git(Front(12), "rev-parse", "--abbrev-ref", "HEAD"), "feature/back-issue-12", "the companion has its own issue 12");
        Check(Read(Front(12), "app.txt") == "front\n" && Git(Front(12), "status", "--porcelain") == "" && !File.Exists(Path.Combine(Wt(12, "o/back"), "stray.txt")), "planning changes no code");
        Check(Said.Count == 2 && Said[0].StartsWith("This issue names `o/shop`, but Rookery can change only `o/back`"), "the notice: " + Text(Said));
        Check(Said[0].Contains("""`"with": ["o/front", "o/shop"]`""") && !Said[0].Contains("installations/new") && Said[0].EndsWith("<!-- rookery:with o/shop -->"), "what to do");
        Check(Calls[0].Prompt.Contains("The issue also names `o/shop`, `o/admin`. Rookery cannot change them"), "both, noticed or not");
        Check(Phases[^1] == "rookery:awaiting-approval", "then it waits");
        Reset();
        comments = "";
        Db.Begin(Config.Ctx("o/back", 12), "plan");
        Config.Repos.TryRemove("o/shop", out _);   // the same owner, no App on it: installing it is the first step
        Plan.Notice(Config.Ctx("o/back", 12), ["o/shop"]);
        Check(Said.Single().Contains("install the Rookery App on `o/shop` (https://github.com/apps/rookery-gha/installations/new), then add it"), Said[0]);
        Db.Finish("o/back", "ok");

        // approve needs write access on both
        Reset();
        Phase("rookery:awaiting-approval");
        GitHub.CanWrite = (repo, user) => user == "bob" || repo == "o/back";
        Say(12, "approve", "o/back", "carol");
        Check(Calls.Count == 0 && Phases.Count == 0, "a home-only writer cannot approve; the phase stays");
        Equal(Text(Said), "`approve` needs write access on `o/front` too: this issue can change that repo (`with` in `.rookery/workflow.json`). "
            + "Ask someone with write access on every one of them.", "why");

        // a commit per repo that changed, the companion's under the home's full name
        answer = (prompt, cwd) =>
        {
            var front = Front(int.Parse(cwd.Split('-')[^1]));
            if (prompt.StartsWith("Review the"))
                return Reviewed;
            if (prompt.StartsWith("Check the"))
            {
                Put("a check edited this\n", front, "app.txt");
                return """<review>{"summary": "In scope.", "findings": []}</review>""" + "\nSTATUS: check-ok";
            }
            Put($"back change {Calls.Count}\n", cwd, "app.txt");
            if (prompt.Contains("change both"))
                Put("front changed\n", front, "app.txt");
            return "Did it.\nSTATUS: task-done";
        };
        Reset();
        Say(12, "approve", "o/back", "bob");
        Equal(Text(Subjects(Wt(12, "o/back"))), "#12 task 2: backend only | #12 task 1: change both", "the home's: " + Text(Said));
        Equal(Text(Subjects(Front(12))), "o/back#12 task 1: change both", "the companion commits only what changed in it");
        Equal(Read(Front(12), "app.txt"), "front changed\n", "the check's edit there is reverted");
        Check(Calls.Count == 4 && Calls.All(c => c.Argv.Contains($"--add-dir={Path.GetFullPath(Front(12))}")), "mounted for every call");
        Equal(Text(Pushed), "https://github.com/o/front.git feature/back-issue-12:feature/back-issue-12 | https://github.com/o/back.git feature/issue-12:feature/issue-12", "the companion first");
        Check(!Repos.Unpushed(Config.CloneDir("o/front"), "feature/back-issue-12"), "its tracking ref is recorded");
        var created = Ghs.Where(g => g.Args is ["pr", "create", ..]).ToList();
        var (part, whole) = (created[0].Input!, created[1].Input!);
        Check(created[0].Repo == "o/front" && created[0].Args.Contains("--draft") && After(created[0].Args, "--head") == "feature/back-issue-12", "a draft there");
        Check(part.StartsWith("Part of o/back#12. Merge it together with the pull request for o/back#12.") && !part.Contains("Closes") && part.Contains("- o/back#12 task 1: change both"), "its text\n" + part);
        Check(whole.Contains("## Companion PRs\n\nMerge these together with this one.\n\n- `o/front`: https://github.com/o/front/pull/1") && whole.Contains("o/front:app.txt") && whole.Contains("Closes #12"), "the home's\n" + whole);
        Check(Apis is [("PATCH", "/repos/o/front/pulls/1", var patch)] && S(patch!["body"]) == part.Replace("the pull request for o/back#12", "https://github.com/o/back/pull/2"), "then it names the home's PR, by REST");
        Check(Said[^1].StartsWith("Draft PR: https://github.com/o/back/pull/2\nAnd in `o/front`: https://github.com/o/front/pull/1") && Phases[^1] == "rookery:changes-wanted", Said[^1]);
        Equal(string.Join(' ', Steps().Where(s => s.What is "commit" or "push" or "pr").Select(s => $"{s.What}:{s.Detail["repo"]}")),
            "commit: commit:o/front commit: push:o/front push: pr:o/front pr:", "which repo each step was about");

        // a companion with nothing for this issue: no push, no PR, no section
        Put("- [ ] backend only\n", Config.WtRoot("o/back"), "plans-13", "tasks.md");
        Reset();
        Say(13, "approve", "o/back", "bob");
        Check(Directory.Exists(Front(13)) && Pushed.SequenceEqual(["https://github.com/o/back.git feature/issue-13:feature/issue-13"]), "only the home: " + Text(Said));
        Check(Ghs.Single(g => g.Args is ["pr", "create", ..]) is ("o/back", _, var alone) && !alone!.Contains("Companion PRs"), "its PR alone");

        // a follow-up brings each companion to its branch's head; one never pushed starts from base
        Db.Begin(Config.Ctx("o/back", 12), "follow-up");
        Steering.Pin(Config.Ctx("o/back", 12));
        var head = Git(Front(12), "rev-parse", "HEAD");
        foreach (var (n, want) in new[] { (12, head), (14, Git(Config.CloneDir("o/front"), "rev-parse", "origin/main")) })
        {
            var home = Config.Ctx("o/back", n);
            Check(FollowUp.AtHead(Worktrees.Mates(home)[0], home) == Front(n) && Git(Front(n), "rev-parse", "HEAD") == want, $"issue {n}: never reset");
        }
        Db.Finish("o/back", "ok");

        // the home's PR closed takes the companions' worktrees too, each behind its own unpushed check
        Put("local only\n", Front(13), "app.txt");
        Git(Front(13), "commit", "-qam", "never pushed");
        Repos.DropWorktree("o/back", 13);
        Check(!Directory.Exists(Wt(13, "o/back")) && Directory.Exists(Front(13)), "unpushed work in a companion is kept");
        Repos.DropWorktree("o/back", 12);
        Check(!Directory.Exists(Wt(12, "o/back")) && !Directory.Exists(Front(12)) && !Directory.Exists(plans), "the rest goes");
        GitHub.CanWrite = (_, _) => true;
    }

    // orchestrator bugs, filed once on BUG_REPO with only our frames
    private static void OwnBugs()
    {
        static Exception Caught(Action act)
        {
            try
            {
                act();
            }
            catch (Exception e)
            {
                return e;
            }
            throw new("it did not throw");
        }
        var bug = Caught(() => Config.Ctx("o/secret", 1));
        Check(bug is KeyNotFoundException && Bugs.IsBug(bug) && Bugs.IsBug(new System.Text.Json.JsonException()), "a bug");
        Check(!Bugs.IsBug(new RookeryException("x")) && !Bugs.IsBug(new NoKeyException("o", "w")), "a deliberate failure is none");
        Equal(Bugs.Origin(bug), "Config.cs:Ctx", "no line: lines move between deploys");
        Equal(Bugs.Origin(Caught(() => int.Parse("x"))), "?", "none of our frames");

        var (now, state, filed) = (1000.0, "OPEN", new List<(string Repo, string[] Args, string? Input)>());
        var gh = GitHub.Gh;
        GitHub.Gh = (repo, args, _, input) =>
        {
            filed.Add((repo, args, input));
            return args[1] == "create" ? "https://github.com/me/rookery/issues/41" : args[1] == "view" ? state : "";
        };
        Bugs.Clock = () => now;
        string Report(Exception e, long job)
        {
            filed.Clear();
            Bugs.Report(e, "start", job);
            return string.Join(' ', filed.Select(f => f.Args[1]));
        }
        Equal(Report(bug, 7), "", "BUG_REPO unset: off");
        Config.BugRepo = "me/rookery";
        Equal(Report(bug, 7), "create", "filed");
        var (to, how, text) = filed[0];
        Check(to == "me/rookery" && After(how, "--title") == "Bug: KeyNotFoundException in Ctx" && After(how, "--label") == GitHub.Trigger, "with its plan waiting");
        Check(text!.Contains(" in Ctx") && text.Contains("Job #7 · `start`") && text.Contains("<!-- rookery:bug "), text!);
        Check(!text!.Contains("secret") && !text.Contains(Home) && !text.Contains('\\'), "never the message or a path");
        Equal(Report(bug, 8), "view", "a repeat within the hour: no comment, no issue");
        now += 3601;
        Check(Report(bug, 9) == "view comment" && filed[1].Input!.Contains("job #9"), "later: a comment");
        state = "CLOSED";
        Equal(Report(bug, 10), "view create", "a closed issue's bug back: a regression, a fresh issue");
        var fake = GitHub.Gh;
        GitHub.Gh = (_, _, _, _) => throw new IOException("down");
        Report(Caught(() => Py.Loads("{")), 13);   // never throws, and nothing counted
        GitHub.Gh = fake;
        Equal(Report(new InvalidOperationException(), 11), "create", "the third today");
        Equal(Report(new NullReferenceException(), 12), "", "then only the log");

        // through a job: reported after the tenant's comment; a deliberate failure never is
        New("bugs-handled");
        filed.Clear();
        GitHub.LabelsOf = (_, _) => throw new KeyNotFoundException("sha");
        Say(3, "approve");
        Check(Said.Single().Contains("sha") && filed is [(_, ["issue", "create", ..], _)], "both");
        GitHub.LabelsOf = (_, _) => Labels;
        Remote("o/r", new() { [".rookery/workflow.json"] = "[" });
        Approve(4);
        Check(Said.Single().Contains(".rookery/workflow.json") && filed.Count == 1, "a bad workflow is the repo's own");
        Check(Steps().Single(s => s.What == "error").Detail is var deliberate && S(deliberate["type"]) == "RookeryException" && deliberate["frame"] is null, "no frame");
        var steer = Steering.Steer;
        Steering.Steer = (_, _, _, _, _) => throw new KeyNotFoundException("sha");
        Approve(4);
        Steering.Steer = steer;
        var error = Steps().Single(s => s.What == "error").Detail;
        Check(S(error["type"]) == "KeyNotFoundException" && S(error["trace"]).Contains(" at ") && S(error["frame"]) == "Steering.cs:Pin", "the run log's error: " + error);
        Config.BugRepo = "";
        Bugs.Clock = () => Db.Now;
        GitHub.Gh = gh;
    }
}
