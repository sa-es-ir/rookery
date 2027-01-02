using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Rookery;
using static Assert;
using static Sandbox;

/// <summary>What steers the agent, read from real git repos: Pin(), the owner's layer, companions, a config PR, and the
/// claude call each job makes with it.</summary>
internal static class SteeringTests
{
    private const string Verify = "---\nname: verify\n---\n";

    private static readonly List<string[]> Argv = [];
    private static readonly List<string> Prompts = [];
    private static readonly List<IReadOnlyDictionary<string, string>?> Envs = [];
    private static string up = "";
    private static Ctx c = new("", 0, "", "");

    public static void Run()
    {
        var token = GitHub.Token;
        GitHub.Token = _ => "ghs_x";
        Config.Workspace = Path.Combine(Temp, "claude");
        (Config.RunCap, Config.UsdCap) = (99, 99);
        Calls();
        Sessions();
        NoMarker();
        CallCaps();

        Config.Workspace = Path.Combine(Temp, "steering");
        Config.Repos["o/r"] = "main";
        up = Remote("o/r", new() { ["app.txt"] = "x\n" });
        c = new("o/r", 3, Config.CloneDir("o/r"), "main");
        Pinned();
        OnCopilot();
        OnOpenCode();
        Notes();
        AgentsMd();
        Slots();
        Refused();
        RepoAgents();
        OwnersLayer();
        ConfigPr();
        WorkflowView();
        Companions();
        Worktree();
        (Shell.Sh, GitHub.Token) = (Real, token);
        Config.Repos.Clear();
    }

    /// <summary>Every claude call answers reply; everything else is real.</summary>
    private static void Fake(Func<string> reply)
    {
        Argv.Clear();
        Prompts.Clear();
        Envs.Clear();
        Shell.Sh = (args, cwd, check, env, input, track) =>
        {
            if (!args.Contains("claude"))
                return Real(args, cwd, check, env, input, track);
            Argv.Add(args);
            Prompts.Add(input!);
            Envs.Add(env);
            return reply();
        };
    }

    private static string System(string[] argv) => argv.FirstOrDefault(a => a.StartsWith("--append-system-prompt=")) ?? "";

    private static bool Before(string text, params string[] parts)
    {
        var at = parts.Select(p => text.IndexOf(p, StringComparison.Ordinal)).ToList();
        return at[0] >= 0 && at.SequenceEqual(at.Order());
    }

    private static string Names(string dir) => string.Join(' ', Directory.EnumerateFileSystemEntries(dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));

    // the cap is checked before the call, and every call is recorded, failed ones too
    private static void Calls()
    {
        Ctx o = new("o/r", 9, Temp, "main");
        Fake(() => Result("done\nSTATUS: task-done", 0.4));
        Equal(Claude.Run(o, "p", "task-0", wt: Temp), ("task-done", "done"), "the marker, and the reply without it");
        var argv = Argv[0];
        Check(argv.Contains("--strict-mcp-config") && !argv.Contains("--mcp-config"), "no MCP: neither the target repo's .mcp.json nor the login's connectors");
        Equal(After(argv, "--setting-sources"), "user", "none of the target repo's settings");
        Check(!argv.Any(a => a.StartsWith("--plugin-dir") || a.StartsWith("--append-system-prompt")), "outside a job: none");
        Check(argv is ["claude", "-p", "--output-format", ..] && Prompts is ["p"], "on stdin: one argv entry is capped at 128 KB");
        var deny = argv.SkipWhile(a => a != "--disallowed-tools").Skip(1).TakeWhile(a => !a.StartsWith('-'));
        Check(deny.SequenceEqual(["Bash(git push:*)", "Bash(gh:*)", "Bash(rtk git push:*)", "Bash(rtk gh:*)", "Bash(rtk proxy:*)"]), "the five deny rules");
        Equal(After(argv, "--model"), "sonnet", "no agent, so the model is set here");

        Config.RunAs = "rookery-run";
        Claude.Run(o with { Repo = "o/runas" }, "p", "task-0", wt: Temp);
        Config.RunAs = "";
        Check(Argv[1] is ["sudo", "-n", "-H", "-u", "rookery-run", "--", "sh", "-c", _, "sh", "claude", "-p", ..] && !Argv[1].Contains("p"), "RUN_AS: the same argv, through sudo");
        Check(Argv[1].Skip(10).SkipLast(1).SequenceEqual(argv.SkipLast(1)), "and nothing else changes");

        // claude adds no env; another backend's goes in env, never argv
        Check(Envs[0] is null or { Count: 0 }, "claude: the env it always ran");
        Config.Keys["deepseek"] = "sk-test";
        Setting("provider:o", "deepseek");
        // read once per call: switched mid-call, the price is still deepseek's
        Fake(() =>
        {
            Setting("provider:o", "claude");
            return """{"result": "STATUS: task-done", "total_cost_usd": 99, "modelUsage": {"deepseek-flash": {"inputTokens": 1000000}}}""";
        });
        Claude.Run(o with { Repo = "o/prov" }, "p", "task-0", wt: Temp);
        Check(Envs[0]!["ANTHROPIC_API_KEY"] == "sk-test" && !Argv[0].Any(a => a.Contains("sk-test")), "the key goes in env only");
        Check(Math.Abs(Db.Usage("o/prov").Usd - 0.30) < 1e-9, "priced by the provider it ran on");
        Config.Keys["deepseek"] = "";
        Setting("provider:o", null);
    }

    // a task resumes its session on approve-again; the review and after steps start one per job
    private static void Sessions()
    {
        Ctx o = new("o/sid", 9, Temp, "main");
        string Sid(bool perJob)
        {
            Fake(() => Result("STATUS: task-done"));
            Claude.Run(o, "p", "review", perJob: perJob, wt: Temp);
            return After(Argv[0], "--session-id");
        }
        Db.Begin(o, "implement", "t");
        var (task, first) = (Sid(false), Sid(true));
        Equal(Sid(false), task, "tasks keep resuming");
        Db.Finish("o/sid", "ok");
        Db.Begin(o, "implement", "t");
        Check(Sid(true) != first && Sid(false) == task && first != task, "a new job is a new session");
        Db.Finish("o/sid", "ok");

        // an id already taken is resumed
        var calls = 0;
        Fake(() => ++calls == 1 ? throw new RookeryException("claude failed (1): Session ID x is already in use.") : Result("STATUS: task-done"));
        Claude.Run(o, "p", "task-1", wt: Temp);
        Check(After(Argv[1], "--resume") == After(Argv[0], "--session-id") && Prompts is ["p", "p"], "a crashed run's session is picked up");

        // an owner's own key: its id is logged beside the call's own key, the key itself never
        Config.KeySecret = "master-test";
        using (var con = Db.Open())
        {
            var id = con.Rows("INSERT INTO keys (owner, provider, label, secret, last4, added, by) VALUES ('own', 'anthropic', '', $1, 'y789', 0, 'own') RETURNING id",
                Providers.Seal("sk-own-key-789"))[0][0];
            con.Exec("INSERT INTO settings VALUES ('key:own', $1)", $"{id}");
        }
        Db.Begin(new("own/r", 1, Temp, "main"), "plan", "t");
        var job = Shell.Active["own/r"].Id;
        Fake(() => Result("STATUS: task-done"));
        Claude.Run(new("own/r", 1, Temp, "main"), "p", "review", wt: Temp);
        var step = Logged(job, "claude");
        Check(S(step["key"]) == "review" && step["key_id"] is not null && !step.ToJsonString().Contains("sk-own"), $"key_id: {step}");
        Equal(Envs[0]!["ANTHROPIC_API_KEY"], "sk-own-key-789", "and pays");
        Db.Finish("own/r", "ok");
        Config.KeySecret = "";
    }

    // a reply with no STATUS line is asked for the line once, in its session; the first reply stands
    private static void NoMarker()
    {
        Ctx o = new("o/marker", 9, Temp, "main");
        const string Review = "<review>{}</review>";
        var replies = new Queue<string>([Review, "STATUS: review-ok", Review, "sorry, no"]);
        Fake(() => Result(replies.Dequeue()));
        Equal(Claude.Run(o, "p", "review", wt: Temp), ("review-ok", Review), "the first reply is the reply");
        Check(Prompts[1] == Claude.NoMarker && After(Argv[0], "--session-id") == After(Argv[1], "--resume"), "the same session");
        Throws(() => Claude.Run(o, "p", "review", wt: Temp), $"no STATUS marker in agent reply:\n{Review}", "a second miss fails");
        Fake(() => Result(""));
        Throws(() => Claude.Run(o, "p", "review", wt: Temp), "no STATUS marker", "an empty reply fails");
        Equal(Argv.Count, 1, "and is not asked again");
    }

    private static void CallCaps()
    {
        Ctx o = new("o/caps", 9, Temp, "main");
        (Config.RunCap, Config.UsdCap) = (3, 1);
        Fake(() => Result("STATUS: task-done", 0.4));
        Claude.Run(o, "p", wt: Temp);
        Fake(() => throw new RookeryException("claude failed (1): overloaded"));
        Throws(() => Claude.Run(o, "p", "task-1", wt: Temp), "overloaded", "a failed call");
        Equal(Db.Usage("o/caps"), (2, 0.4), "counts as a run");
        Db.Record("o/caps", 0);
        Throws(() => Claude.Run(o, "p", "task-2", wt: Temp), "daily cap", "the next call never starts");
        Equal(Argv.Count, 1, "claude did not run over the cap");
        (Config.RunCap, Config.UsdCap) = (99, 99);
    }

    /// <summary>A job on c, pinned, that ends with it. What use returns.</summary>
    private static T InJob<T>(Ctx c, Func<Job, T> use)
    {
        Db.Begin(c, "plan", "t");
        try
        {
            Steering.Pin(c);
            return use(Shell.Active[c.Repo]);
        }
        finally
        {
            Db.Finish(c.Repo, "ok");
        }
    }

    private static string PinError(Ctx c, string maintainer, Dictionary<string, string?> files)
    {
        if (files.Count > 0)
            Merge(maintainer, files);
        try
        {
            return InJob(c, _ => "no error");
        }
        catch (RookeryException e)
        {
            return e.Message;
        }
    }

    // CLAUDE.md and skills come from a freshly fetched origin/<base>, never the worktree
    private static void Pinned()
    {
        Merge(up, new()
        {
            ["CLAUDE.md"] = "Use tabs.\n",
            [".claude/skills/verify/run.sh"] = "make test\n",
            [".claude/skills/verify/SKILL.md"] = "---\nname: verify\ndescription: >\n  run the checks\nallowed-tools:\n- Bash\n---\nRun the tests.\n",
        });
        Py.WriteText(Path.Combine(c.Path, "CLAUDE.md"), "from the worktree\n");
        var (plugin, id) = InJob(c, job =>
        {
            Equal(job.Steered!.ClaudeMd, "Use tabs.", "from base");
            Equal(Py.ReadText(Path.Combine(job.Plugin!, "skills", "verify", "run.sh")), "make test\n", "a skill's files");
            Equal(Py.ReadText(Path.Combine(job.Plugin!, ".claude-plugin", "plugin.json")), """{"name": "rk"}""", "the plugin");
            Fake(() => Result("STATUS: task-done"));
            Claude.Run(c, "p", "task-0", wt: Temp);
            Check(Argv[0].Contains($"--plugin-dir={job.Plugin}"), "the plugin is passed");
            Check(System(Argv[0]).EndsWith("\n\nUse tabs."), "CLAUDE.md is passed");
            Check(!Argv[0].Contains("--agent") && Argv[0].Contains("--model"), "no workflow.json: tasks run as no agent");
            Check(!System(Argv[0]).Contains(Claude.MemoryNote), "no notes yet: nothing said");
            return (job.Plugin!, job.Id);
        });
        Check(!Directory.Exists(plugin), "the plugin dir is gone after the job");
        Equal(Py.Dumps(Logged(id, "base")), $$"""{"branch": "main", "sha": "{{Git(up, "rev-parse", "HEAD")}}", "provider": "claude", "harness": "claude", "guide": "CLAUDE.md", "skills": ["verify"], "sources": {"verify": ".claude/skills"}, "agents": []}""", "the base step");
        Throws<NoKeyException>(() => InJob(new("acme/r", 1, "nowhere", "main"), _ => 0), "", "an owner with nothing to run on fails before any fetch");
    }

    // the same calls through Copilot: the key only in the env, no plugin name a repo could guess, no skill that is not ours
    private static void OnCopilot()
    {
        var (key, installed) = (Config.Keys["deepseek"], Providers.Installed);
        Providers.Installed = _ => true;
        Config.Keys["deepseek"] = "sk-cop";
        Setting("provider:o", "deepseek");
        Setting("harness", "copilot");
        Queue<string> replies = new();
        List<string[]> lists = [];
        void Answer(params string[] said)
        {
            Fake(() => "");
            lists.Clear();
            var sh = Shell.Sh;
            Shell.Sh = (args, cwd, check, env, input, track) =>
            {
                if (args.Length > 2 && args[2].Contains("copilot skill list"))
                {
                    lists.Add(args);
                    return """[{"name": "Verify"}, {"name": "evil"}, {"name": "pr-stack"}]""";
                }
                if (!args.Contains("copilot"))
                    return sh(args, cwd, check, env, input, track);
                Argv.Add(args);
                Prompts.Add(input!);
                Envs.Add(env);
                return replies.Dequeue();
            };
            foreach (var text in said)
            {
                replies.Enqueue(new JsonObject { ["type"] = "assistant.message", ["data"] = new JsonObject { ["content"] = text } }.ToJsonString()
                    + "\n" + """{"type":"session.usage_record","data":{"usage":{"model":"deepseek-flash","inputTokens":1000000,"outputTokens":0}}}""" + "\n\nexit 0");
            }
        }
        var slot = Config.Defaults.Workflow["plan"];
        InJob(c, job =>
        {
            Equal(job.Harness, "copilot", "pinned for the job");
            Setting("harness", null);   // a switch now is the next job's
            Answer("STATUS: plan-ready", "no marker", "STATUS: plan-ready");
            Claude.Run(c, "use `rk:verify`", "plan", step: slot, wt: Temp);
            var (argv, name) = (Argv[0], S(Py.Loads(Py.ReadText(Path.Combine(job.Plugin!, ".claude-plugin", "plugin.json")))!["name"]));
            Check(name.StartsWith("rk-") && name.Length == 19 && After(argv, "--agent") == $"{name}:planmaker", "a role under a name of this call's");
            Check(Before(Prompts[0], "Use tabs.", "\n\n---\n\n", $"use `{name}:verify`"), "what steers goes first, and names the skill as it is called now");
            Equal(Py.Dumps(Py.Loads(argv[5])!["disabledSkills"]), """["evil", "pr-stack"]""", "every other skill is off");
            Check(Py.Dumps(Py.Loads(argv[5])!["disableAllHooks"]) == "true" && !argv[5].Contains(@"\\") && argv[4] == lists[0][4] && lists[0][6] == Path.GetFullPath(Temp), "settings that parse, in the repo's own home");
            Check(!argv.Any(a => a.Contains("sk-cop") || a.StartsWith("--add-dir")) && argv.Contains("--deny-tool=shell(git push:*)"), "no key in argv, nothing trusted, no push");
            Equal(string.Join(' ', Envs[0]!.Select(e => $"{e.Key}={e.Value}")), "COPILOT_PROVIDER_TYPE=anthropic COPILOT_PROVIDER_BASE_URL=https://api.deepseek.com/anthropic "
                + "COPILOT_PROVIDER_API_KEY=sk-cop COPILOT_MODEL=deepseek-v4-pro", "the env");
            var step = Logged(job.Id, "claude");
            Check(S(step["harness"]) == "copilot" && step["usd"]!.GetValue<double>() == 0.3, "logged with our price");
            Claude.Run(c, "p", "plan", resume: true, step: slot, wt: Temp);
            Check(Prompts[2] == Claude.NoMarker && After(Argv[2], "--session-id") == After(argv, "--session-id"), "the re-ask is bare, in the same session");
            Check(After(Argv[1], "--agent") != After(argv, "--agent"), "and the name is new every call");
            return 0;
        });
        InJob(c, job =>
        {
            Check(job.Harness == "claude", "the next job has the switch");
            Answer("STATUS: plan-ready");
            Claude.Run(c, "p", "plan", resume: true, step: slot, wt: Temp);
            Check(Argv.Single().Contains("copilot"), "a conversation goes on where it started");
            Answer();
            Shell.Sh = Failing(Shell.Sh);
            Throws(() => Claude.Run(c, "p", "plan", resume: true, step: slot, wt: Temp), "copilot failed: no such model", "a failed call says why");
            return 0;
        });
        Setting("provider:o", null);
        (Config.Keys["deepseek"], Providers.Installed) = (key, installed);
        Shell.Sh = Real;

        static ShCall Failing(ShCall sh) => (args, cwd, check, env, input, track) => args.Contains("copilot")
            ? """{"type":"session.error","data":{"message":"no such model"}}""" + "\n\nexit 1" : sh(args, cwd, check, env, input, track);
    }

    // and through OpenCode
    private static void OnOpenCode()
    {
        var (key, installed) = (Config.Keys["deepseek"], Providers.Installed);
        Providers.Installed = _ => true;
        Config.Keys["deepseek"] = "sk-open";
        Setting("provider:o", "deepseek");
        Setting("harness", "opencode");
        void Answer(string output)
        {
            Fake(() => "");
            var sh = Shell.Sh;
            Shell.Sh = (args, cwd, check, env, input, track) =>
            {
                if (!args.Contains("opencode"))
                    return sh(args, cwd, check, env, input, track);
                Argv.Add(args);
                Prompts.Add(input!);
                Envs.Add(env);
                return output;
            };
        }
        const string Done = """{"type":"text","part":{"messageID":"m","text":"STATUS: plan-ready"}}""" + "\n" + """{"use":{"input_tokens":1000000,"output_tokens":0}}""" + "\n\nexit 0";
        var slot = Config.Defaults.Workflow["plan"];
        InJob(c, job =>
        {
            Answer(Done);
            Claude.Run(c, "use `rk:verify`", "plan", step: slot, wt: Temp);
            var argv = Argv[0];
            var (config, role) = (Py.Loads(argv[6])!, argv[8]);
            Check(argv[4] == Config.OpenCodeHome("o/r") && argv[7] == Path.GetFullPath(Path.Combine(job.Plugin!, "skills")), "the repo's own home, the job's skills");
            Check(role.Contains("You turn a GitHub issue into a plan") && !role.Contains("`rk:") && After(argv, "--agent") == "rk-role", "our planmaker, under a name no built-in role has");
            Check(Before(Prompts[0], "Use tabs.", "\n\n---\n\n", "use `verify`"), "what steers goes first, and names the skill as it is called there");
            Check(config["permissions"]!.AsArray() is var rules && Py.Dumps(rules[0]) == """{"action": "*", "resource": "*", "effect": "deny"}""" && Py.Dumps(rules).Contains("*git push*"), "closed but for a list, and no push");
            Equal(S(config["providers"]!["rk"]!["models"]!["model"]!["modelID"]), "deepseek-v4-pro", "the role's model");
            Check(!argv.Any(a => a.Contains("sk-open")), "no key in argv");
            Equal(string.Join(' ', Envs[0]!.Select(e => $"{e.Key}={e.Value}")), "ANTHROPIC_BASE_URL=https://api.deepseek.com/anthropic ANTHROPIC_API_KEY=sk-open", "the env");
            Check(Logged(job.Id, "claude") is var step && S(step["harness"]) == "opencode" && step["usd"]!.GetValue<double>() == 1.32, "logged with our price");
            Claude.Run(c, "p", "plan", resume: true, step: slot, wt: Temp);
            Equal(After(Argv[1], "--session"), After(argv, "--session"), "the same session");
            Claude.Run(c, "p", "memory", step: Config.Defaults.MemorySlot, wt: Temp);
            Equal(Py.Loads(Argv[2][6])!["permissions"]!.AsArray().Count, 1, "the memory call: closed, and nothing else");
            Answer("""{"type":"error","error":{"message":"no such model"}}""" + "\n\nexit 1");
            Throws(() => Claude.Run(c, "p", "plan", step: slot, wt: Temp), "opencode failed: no such model", "a failed call says why");
            Providers.Installed = h => h != "opencode";
            Throws(() => Claude.Run(c, "p", "plan", step: slot, wt: Temp), "opencode, is not installed", "taken off the server: never another one in its place");
            return 0;
        });
        Setting("provider:o", null);
        Setting("harness", null);
        (Config.Keys["deepseek"], Providers.Installed) = (key, installed);
        Shell.Sh = Real;
    }

    private static (string System, JsonNode Base) StepRule() => InJob(c, job =>
    {
        Fake(() => Result("STATUS: task-done"));
        Claude.Run(c, "p", "task-0", step: Config.Defaults.Workflow["task"] with { Instructions = "Step rule." }, wt: Temp);
        return (System(Argv[0]), Logged(job.Id, "base"));
    });

    // read once by Pin(), logged, appended after CLAUDE.md for every call in the job
    private static void Notes()
    {
        var file = Config.MemoryFile("o/r");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Py.WriteText(file, "- build: make");
        var (system, step) = StepRule();
        Check(Before(system, "Use tabs.", Claude.MemoryNote + "- build: make", "Step rule."), "CLAUDE.md, notes, instructions");
        Equal(S(step["memory"]), "13, " + Convert.ToHexStringLower(SHA256.HashData("- build: make"u8))[..12], "the log names the notes");
        Config.Memory = false;
        (system, step) = StepRule();
        Check(!system.Contains(Claude.MemoryNote) && step["memory"] is null, "MEMORY=0: not read");
        Config.Memory = true;
        Py.WriteText(file, new string('n', (64 * 1024) - 5));
        (system, step) = StepRule();
        Check(!system.Contains(Claude.MemoryNote) && S(step["memory"]) == "left out: over the 64 KB limit", "over 64 KB: left out, never fatal");
        File.Delete(file);
    }

    private static void AgentsMd()
    {
        Merge(up, new() { ["CLAUDE.md"] = null, ["AGENTS.md"] = "Use spaces.\n" });
        var (system, step) = StepRule();
        Check(system.Contains("Contents of AGENTS.md (the repo's own instructions") && system.Contains("Use spaces.") && S(step["guide"]) == "AGENTS.md", "when CLAUDE.md is absent");
        Merge(up, new() { ["CLAUDE.md"] = "Use tabs.\n" });
        (system, step) = StepRule();
        Check(system.Contains("Contents of CLAUDE.md") && !system.Contains("Use spaces.") && S(step["guide"]) == "CLAUDE.md", "both: CLAUDE.md wins");
        Merge(up, new() { ["AGENTS.md"] = null });
    }

    // slots name skills and add instructions; agents are plugin agents
    private static void Slots()
    {
        Merge(up, new()
        {
            [".rookery/workflow.json"] = """{"plan": {"skills": ["repo-recon"], "instructions": "One migration per task."}, "task": {"skills": ["verify", "systematic-debugging"]}}""",
            [".rookery/skills/verify/SKILL.md"] = Verify + "from .rookery\n",
            [".claude/skills/repo-recon/SKILL.md"] = "---\nname: repo-recon\n---\nthe repo's own\n",
        });
        InJob(c, job =>
        {
            var skills = Path.Combine(job.Plugin!, "skills");
            Check(Py.ReadText(Path.Combine(skills, "verify", "SKILL.md")).EndsWith("from .rookery\n"), ".rookery beats .claude");
            Check(!File.Exists(Path.Combine(skills, "verify", "run.sh")), "the winner's files only, never a merge of two skills");
            Check(Py.ReadText(Path.Combine(skills, "repo-recon", "SKILL.md")).EndsWith("the repo's own\n"), "repo beats catalog");
            Check(File.Exists(Path.Combine(skills, "systematic-debugging", "find-polluter.sh")), "an enabled catalog skill, files and all");
            Equal(Names(skills), "repo-recon systematic-debugging verify", "a catalog skill nobody enabled stays out");
            Equal(Names(Path.Combine(job.Plugin!, "agents")), "planmaker.md pr-reviewer.md reviewer.md scope-checker.md", "the built-in agents");
            Equal(Names(job.Plugin!), ".claude-plugin agents skills", "no hooks, no MCP");
            Equal(job.Steered!.Workflow.Slots["pr-review"], Config.Defaults.Workflow["pr-review"], "a slot the repo leaves out is the built-in's");
            Fake(() => Result("STATUS: plan-ready"));
            Claude.Run(c, "p", "plan", slot: "plan", wt: Temp);
            var plan = Logged(job.Id, "claude");
            Claude.Run(c, "p", "task-0", wt: Temp);
            var task = Logged(job.Id, "claude");
            Check(After(Argv[0], "--agent") == "rk:planmaker" && !Argv[0].Contains("--model"), "a plugin agent, on its own model");
            string Offer(string names) => Py.Format(Claude.OfferSkills, ("names", names));
            Equal(Prompts[0], "p\n\nUse the `rk:repo-recon` skill.\n\n" + Offer("`rk:verify`"), "an enabled skill is named, or it never fires; the others are offered");
            Check(System(Argv[0]).Contains("Use tabs.") && System(Argv[0]).EndsWith("One migration per task."), "instructions follow the persona");
            Check(Prompts[1].EndsWith("Use the `rk:systematic-debugging` skill.\n\n" + Offer("`rk:repo-recon`")), "never the catalog's, never twice");
            Check(!string.Concat(Argv[1]).Contains("One migration"), "a slot's instructions are its own");
            Equal(Py.Dumps(Logged(job.Id, "base")["sources"]!), """{"verify": ".rookery/skills", "repo-recon": ".claude/skills", "systematic-debugging": "catalog"}""", "which source won");
            Check(S(plan["agent"]) == "planmaker" && S(plan["model"]) == "opus" && S(plan["sid"]) == After(Argv[0], "--session-id"), "the plan's step");
            Check(task["agent"] is null && S(task["model"]) == "sonnet" && Py.Dumps(task["skills"]!) == """["verify", "systematic-debugging"]""", "the task's step");
            return 0;
        });
    }

    // a bad input fails the job at its start, never a fallback
    private static void Refused()
    {
        string With(string workflow) => PinError(c, up, new() { [".rookery/workflow.json"] = workflow });
        void Fails(string got, string want, string why) => Check(got.Contains(want), $"{why}\n  got  {got}\n  want {want}");
        Fails(With("{"), "not valid JSON", "an invalid file");
        Fails(With("""{"after": [{"agent": "ghost", "mode": "check"}]}"""), ".rookery/workflow.json on main: `after[0]` names the agent `ghost`, and there is no agent by that name.", "a step's agent");
        Fails(With("""{"after": [{"agent": "reviewer", "mode": "check", "skills": ["nope"]}]}"""), "`after[0]` names the skill `nope`", "a step's skill");
        Fails(With("""{"task": {"skills": ["test-drivn-development"]}}"""), "no skill by that name", "a typo");
        Fails(With("""{"review": {"agent": "ghost"}}"""), "no agent by that name", "--agent would ignore it silently");
        Fails(With("""{"pr-review": {"agent": "ghost"}}"""), "`pr-review` names the agent `ghost`", "every slot");
        Fails(With($$"""{"plan": {"instructions": "{{new string('x', 64 * 1024)}}"} }"""), "CLAUDE.md plus the `plan` instructions in .rookery/workflow.json on main is 64 KB", "too long together");
        Merge(up, new() { [".rookery/workflow.json"] = "{}" });
        Fails(PinError(c, up, new() { ["CLAUDE.md"] = new string('x', (64 * 1024) + 1) }), "CLAUDE.md on main is 64 KB; Rookery passes it", "an oversized CLAUDE.md");
        Fails(PinError(c, up, new() { ["CLAUDE.md"] = "ok\n", [".rookery/skills/verify/SKILL.md"] = "---\nname: verify\nhooks:\n  PreToolUse: []\n---\n" }),
            ".rookery/skills/verify on main: frontmatter `hooks`", "a skill's hooks");
        Fails(PinError(c, up, new() { [".rookery/skills/verify/SKILL.md"] = Verify, [".claude/skills/Bad_Name/SKILL.md"] = "---\nname: x\n---\n" }), "must match `[a-z0-9]", "a skill's name");
        Merge(up, new() { [".claude/skills/Bad_Name/SKILL.md"] = null });
        Check(!Directory.EnumerateDirectories(Path.Combine(Config.Workspace, "plugins"), "job-*", SearchOption.AllDirectories).Any(), "a failed job's plugin dir is gone too");

        // a link out of the plugin is refused, not followed: 120000 is a symlink's mode
        var target = Real(["git", "hash-object", "-w", "--stdin"], cwd: up, input: "../../../../../../etc");
        Git(up, "update-index", "--add", "--cacheinfo", $"120000,{target},.claude/skills/evil/out");
        Git(up, "commit", "-qm", "link");
        Git(up, "push", "-q", "origin", "HEAD:main");
        Throws<IOException>(() => InJob(c, _ => 0), "", "a link out of the plugin");
        Git(up, "rm", "-q", "--cached", ".claude/skills/evil/out");

        // nor one that only looks inside: a/up is skills/, so a/up/../.. is two above it
        foreach (var (path, to) in new[] { ("a/up", "../.."), ("out", "a/up/../..") })
            Git(up, "update-index", "--add", "--cacheinfo", $"120000,{Real(["git", "hash-object", "-w", "--stdin"], cwd: up, input: to)},.claude/skills/evil/{path}");
        Git(up, "commit", "-qm", "links");
        Git(up, "push", "-q", "origin", "HEAD:main");
        Throws<IOException>(() => InJob(c, _ => 0), "", "a link out through a link");
        Git(up, "rm", "-q", "--cached", ".claude/skills/evil/out", ".claude/skills/evil/a/up");
    }

    // .rookery/agents on base: added to the plugin, or replacing a built-in role by name
    private static void RepoAgents()
    {
        Check(PinError(c, up, new() { [".rookery/agents/sec.md"] = "---\nname: sec\nhooks:\n  Stop: []\n---\n" }).Contains("`hooks`"), "held to the same allowlist");
        Check(PinError(c, up, new() { [".rookery/agents/sec.md"] = "---\nname: other\n---\n" }).Contains("filename"), "its name is its file's");
        Merge(up, new()
        {
            [".rookery/agents/sec.md"] = "---\nname: sec\nmodel: haiku\n---\nfind holes\n",
            [".rookery/agents/docs.md"] = "---\nname: docs\n---\nwrite docs\n",
            [".rookery/agents/reviewer.md"] = "---\nname: reviewer\nmodel: sonnet\n---\nthe repo's reviewer\n",
            [".rookery/agents/notes.txt"] = "not an agent\n",
            [".rookery/agents/sub/x.md"] = "---\nname: x\n---\n",
            [".rookery/workflow.json"] = """{"after": [{"agent": "sec", "mode": "check", "skills": ["verify"], "instructions": "OWASP only."}, {"agent": "docs", "mode": "write"}]}""",
        });
        InJob(c, job =>
        {
            var agents = Path.Combine(job.Plugin!, "agents");
            Equal(Names(agents), "docs.md planmaker.md pr-reviewer.md reviewer.md scope-checker.md sec.md", "top-level *.md only");
            Check(Py.ReadText(Path.Combine(agents, "reviewer.md")).EndsWith("the repo's reviewer\n"), "a built-in role, replaced");
            Check(job.Steered!.Agents["reviewer"]["model"] == "sonnet" && job.Steered.AgentSources["planmaker"] == "built-in", "which one won");
            Fake(() => Result("STATUS: check-ok"));
            Equal(Claude.Run(c, "p", "step-sec", step: job.Steered.Workflow.After[0], wt: Temp), ("check-ok", ""), "an after step");
            Check(After(Argv[0], "--agent") == "rk:sec" && System(Argv[0]).EndsWith("OWASP only."), "its agent and instructions");
            Equal(Prompts[0], "p\n\nUse the `rk:verify` skill.\n\n" + Py.Format(Claude.OfferSkills, ("names", "`rk:repo-recon`")), "its skills");
            Equal(Py.Dumps(Logged(job.Id, "base")["agents"]!), """["docs", "reviewer", "sec"]""", "the repo's agents are logged");
            return 0;
        });
    }

    // <owner>/.rookery: the owner's defaults, under the repo's own config and over the built-in
    private static void OwnersLayer()
    {
        Config.Repos["o/.rookery"] = "";
        Check(PinError(c, up, []).Contains("still cloning o/.rookery"), "never a run without the owner's defaults");
        Config.Repos["o/.rookery"] = "main";
        var owner = Remote("o/.rookery", new()
        {
            ["workflow.json"] = """{"plan": {"instructions": "Org rule."}, "review": {"agent": "auditor"}, "after": [{"agent": "auditor", "mode": "check"}]}""",
            ["agents/auditor.md"] = "---\nname: auditor\nmodel: haiku\n---\naudit\n",
            ["agents/sec.md"] = "---\nname: sec\n---\nthe owner's sec\n",
            ["skills/house-style/SKILL.md"] = "---\nname: house-style\n---\nours\n",
            ["skills/verify/SKILL.md"] = Verify + "the owner's verify\n",
        });
        InJob(c, job =>
        {
            var s = job.Steered!;
            Check(s.Workflow.Slots["plan"].Instructions == "Org rule." && s.Workflow.Slots["review"].Agent == "auditor", "a slot the repo leaves out comes from the owner");
            Check(s.Workflow.After.Select(a => a.Agent).SequenceEqual(["sec", "docs"]), "the repo's own `after` replaces the owner's");
            Check(s.AgentSources["auditor"] == "o/.rookery" && s.AgentSources["sec"] == ".rookery/agents", "agents' sources");
            Check(Py.ReadText(Path.Combine(job.Plugin!, "agents", "sec.md")).EndsWith("find holes\n"), "repo beats owner");
            Check(s.Sources["house-style"] == "o/.rookery" && s.Sources["verify"] == ".rookery/skills", "skills' sources");
            Equal(S(Logged(job.Id, "base")["org"]), "o/.rookery@" + Git(owner, "rev-parse", "HEAD"), "the owner's sha is logged too");
            return 0;
        });
        Check(PinError(c, owner, new() { ["workflow.json"] = """{"plan": {"agent": "ghost"}}""" }).StartsWith("workflow.json in o/.rookery: `plan` names the agent `ghost`"),
            "read fresh, and the error names the owner's file");
        Check(PinError(c, owner, new() { ["agents/auditor.md"] = "---\nname: auditor\nhooks: {}\n---\n", ["workflow.json"] = "{}" })
            .StartsWith("agents/auditor.md in o/.rookery: frontmatter `hooks`"), "and the owner's agent");
        Config.Repos.TryRemove("o/.rookery", out _);
    }

    // the portal changes config only through a PR: a commit built off to the side, checked by Steer()
    private static void ConfigPr()
    {
        Check(Steering.ConfigDir("o/r") == ".rookery/" && Steering.ConfigDir("o/.rookery") == "", "where config lives");
        var files = Steering.ConfigFiles("o/r");
        Equal(string.Join(' ', files.Keys), "workflow.json agents/docs.md agents/reviewer.md agents/sec.md", "the config files");
        Equal(files["agents/sec.md"], "---\nname: sec\nmodel: haiku\n---\nfind holes\n", "byte for byte, not stripped");
        var (gh, pushed, prs) = (GitHub.Gh, new List<string>(), new List<(string[] Args, string? Body)>());
        Shell.Sh = (args, cwd, check, env, input, track) =>
        {
            if (args is not ["git", "push", ..])
                return Real(args, cwd, check, env, input, track);
            Check(args[2] == "https://github.com/o/r.git" && env!.ContainsKey("GH_TOKEN"), "to the URL, with the App's token");
            pushed.Add(args[^1]);
            return "";
        };
        GitHub.Gh = (_, args, _, input) =>
        {
            prs.Add((args, input));
            return "https://github.com/o/r/pull/9";
        };
        (string, string) Clone() => (Git(c.Path, "status", "--porcelain"), Git(c.Path, "rev-parse", "HEAD"));
        var before = Clone();
        void Fails(string file, string? text, string want) => Throws(() => Steering.Propose("o/r", new() { [file] = text }, "alice"), want, $"{file} is refused");
        Fails("CLAUDE.md", "x", "only workflow.json and agents/<name>.md under .rookery/ can change here");
        Fails("agents/../../x.md", "x", "only workflow.json");
        Fails("agents/docs.md", null, "no agent by that name");
        Fails("agents/qa.md", "---\nname: qa\nhooks: {}\n---\n", "`hooks`");
        Fails("agents/sec.md", files["agents/sec.md"], "that is already what main has");
        Check(pushed.Count == 0 && prs.Count == 0, "nothing that fails the check leaves the box");
        var url = Steering.Propose("o/r", new()
        {
            ["agents/qa.md"] = "---\nname: qa\n---\nTest it.\n",
            ["agents/docs.md"] = null,
            ["workflow.json"] = """{"after": [{"agent": "qa", "mode": "check"}]}""",
        }, "alice");
        Check(url == "https://github.com/o/r/pull/9" && pushed.Count == 1 && prs.Count == 1, "one push, one PR");
        var (commit, branch) = (pushed[0].Split(":refs/heads/")[0], pushed[0].Split(":refs/heads/")[1]);
        Check(branch.StartsWith("rookery/config-") && branch.Length == 23, branch);
        Equal(Encoding.UTF8.GetString(Shell.Raw(["git", "cat-file", "blob", $"{commit}:.rookery/agents/qa.md"], c.Path).Output), "---\nname: qa\n---\nTest it.\n", "the file, byte for byte");
        Check(!Git(c.Path, "ls-tree", "--name-only", $"{commit}:.rookery/agents").Contains("docs.md"), "a null deletes");
        Equal(Git(c.Path, "rev-parse", $"{commit}^"), Git(up, "rev-parse", "HEAD"), "on a fresh base");
        Equal(Clone(), before, "the clone is untouched");
        var (pr, body) = prs[0];
        Check(pr is ["pr", "create", ..] && !pr.Contains("--draft") && After(pr, "--head") == branch && After(pr, "--base") == "main", string.Join(' ', pr));
        Check(body!.StartsWith(Steering.ConfigWarning) && body.Contains("@alice") && body.EndsWith("\n- sets `.rookery/agents/qa.md`\n- deletes `.rookery/agents/docs.md`\n- sets `.rookery/workflow.json`"), body);
        (Shell.Sh, GitHub.Gh) = (Real, gh);
    }

    // what Pin() runs at job start, into a throwaway dir; the routes around it are in WebTests
    private static void WorkflowView()
    {
        string[] sees = ["o/r", "o/front", "o/admin", "o/.rookery", "x/web"];
        Check(Web.Workflow(["o/x"], "o/r") is null, "an unseen repo's personas stay its tenant's");
        Config.Repos["o/new"] = "";
        Check(S(Web.Workflow(["o/new"], "o/new")!["error"]).Contains("still cloning"), "not cloned yet");
        Config.Repos.TryRemove("o/new", out _);
        var builtIn = Rookery.Workflow.BuiltIn;
        var workflow = builtIn with
        {
            Slots = new(builtIn.Slots) { ["task"] = builtIn.Slots["task"] with { Skills = ["tdd"] } },
            After = [new("sec", [], "", "check")],
            With = ["o/front"],
        };
        var owners = builtIn with { Slots = new(builtIn.Slots) { ["review"] = builtIn.Slots["review"] with { Instructions = "Owner's." } }, With = ["o/owners"] };
        var (steer, dir) = (Steering.Steer, "");
        Steering.Steer = (_, _, _, plug, _) =>
        {
            dir = plug;
            return new("abc", "é", "", workflow, new()
            {
                ["planmaker"] = new() { ["model"] = "opus" },
                ["reviewer"] = [],
                ["pr-reviewer"] = [],
                ["sec"] = new() { ["model"] = "haiku", ["description"] = "holes" },
            }, new() { ["planmaker"] = "built-in", ["reviewer"] = "built-in", ["pr-reviewer"] = "built-in", ["sec"] = ".rookery/agents" },
                new() { ["tdd"] = "catalog" }, new() { ["tdd"] = "red, green" }, ("o/.rookery", "def"), owners, ["sec (o/front)"], []);
        };
        var w = Web.Workflow(sees, "o/r")!;
        string At(string key) => Py.Dumps(w[key]);
        Check(At("with") == """["o/front"]""" && At("max_with") == "3" && At("skipped") == """["sec (o/front)"]""", "companions");
        Equal(At("repos"), """["o/admin"]""", "the shelf: not home, not listed, not another owner's");
        Check(At("sha") == "\"abc\"" && At("claude_md") == "2" && At("guide") == "\"CLAUDE.md\"" && w["error"] is null, "what it read");
        Equal(string.Join(' ', w["slots"]!.AsObject().Select(s => $"{s.Key}:{s.Value!["agent"]}:{s.Value["model"]}:{s.Value["from"]}")),
            "plan:planmaker:opus:built-in task::sonnet:repo review:reviewer::repo pr-review:pr-reviewer::built-in", "the repo's review is the built-in's, but over the owner's");
        Equal(At("org"), """{"repo": "o/.rookery", "sha": "def"}""", "the owner's");
        Equal(At("skills"), """{"tdd": {"source": "catalog", "description": "red, green"}}""", "skills");
        Equal(At("after"), """[{"agent": "sec", "mode": "check", "skills": [], "instructions": "", "model": "haiku", "from": "repo"}]""", "after");
        Equal(Py.Dumps(w["agents"]!["sec"]), """{"description": "holes", "source": ".rookery/agents", "model": "haiku"}""", "agents");
        Check(S(w["under"]!["review"]!["instructions"]) == "Owner's." && Py.Dumps(w["under"]!["after"]) == "[]" && !w["under"]!.AsObject().ContainsKey("with"),
            "the layer under the repo's file, never the owner's `with`");
        Check(S(w["config"]!["dir"]) == ".rookery/" && w["config"]!["files"]!.AsObject().Count == 4, "what the editor starts from");
        Check(S(w["install"]).EndsWith("/installations/new") && !Directory.Exists(dir), "the throwaway plugin dir is gone");
        Steering.Steer = (_, _, _, _, _) => throw new RookeryException("`task` names the skill `x`");
        w = Web.Workflow(sees, "o/r")!;
        Check(S(w["error"]) == "`task` names the skill `x`" && w["config"]!["files"]!.AsObject().Count == 4, "the next job's error; a broken config can still be edited");
        Steering.Steer = steer;
    }

    // the home lists companions in `with`
    private static void Companions()
    {
        var (back, front) = (Remote("o/back", []), Remote("o/front", []));
        foreach (var repo in new[] { "o/back", "o/front", "o/shop", "x/web" })
            Config.Repos[repo] = "main";
        Ctx home = new("o/back", 12, Config.CloneDir("o/back"), "main");
        void Fails(string with, string want) =>
            Check(PinError(home, back, new() { [".rookery/workflow.json"] = $$"""{"with": {{with}} }""" }) is var got && got.Contains(want), $"with {with}\n  got  {got}\n  want {want}");
        Fails("""["x/web"]""", ".rookery/workflow.json on main: `with` names x/web, which has another owner. A companion is another repo of the same owner");
        Fails("""["o/back"]""", "is the repo itself");
        Fails("""["o/nope"]""", "not a repo Rookery is installed on");
        Fails("""["o/.rookery"]""", "not a repo Rookery is installed on");
        foreach (var bad in new[] { """["o/a", "o/b", "o/c", "o/d"]""", "\"o/front\"", """["o/front", "o/front"]""", """["front"]""", "[1]" })
            Fails(bad, "`with` is a list of at most 3 different repos");
        Config.Repos["o/front"] = "";
        Fails("""["o/front"]""", "still cloning o/front");
        Config.Repos["o/front"] = "main";

        // a companion's skills and agents join the plugin; a name the home already has stays the home's
        Merge(front, new()
        {
            ["CLAUDE.md"] = "Frontend rule.\n",
            [".rookery/agents/stylist.md"] = "---\nname: stylist\nmodel: haiku\n---\ncss\n",
            [".rookery/agents/reviewer.md"] = "---\nname: reviewer\n---\nthe frontend's reviewer\n",
            [".rookery/skills/ui-kit/SKILL.md"] = "---\nname: ui-kit\n---\nfront ui\n",
            [".claude/skills/ui-kit/SKILL.md"] = "---\nname: ui-kit\n---\nits own second source\n",
            [".claude/skills/verify/SKILL.md"] = Verify + "front verify\n",
            [".rookery/agents/bad.md"] = "---\nname: bad\nhooks: {}\n---\n",
        });
        Fails("""["o/front"]""", "agents/bad.md in o/front: frontmatter `hooks`");
        Merge(front, new() { [".rookery/agents/bad.md"] = null });
        Merge(back, new()
        {
            ["CLAUDE.md"] = "Backend rule.\n",
            [".claude/skills/verify/SKILL.md"] = Verify + "back verify\n",
            [".rookery/workflow.json"] = """{"with": ["o/front"], "after": [{"agent": "stylist", "mode": "check"}]}""",
        });
        InJob(home, job =>
        {
            var s = job.Steered!;
            string Text(params string[] path) => Py.ReadText(Path.Combine([job.Plugin!, .. path]));
            Check(s.AgentSources["stylist"] == "with:o/front" && s.AgentSources["reviewer"] == "built-in", "a home step may name a companion's agent");
            Equal(Text("agents", "reviewer.md"), Py.ReadText(Path.Combine(Config.Here, "agents", "reviewer.md")), "a companion never replaces a role");
            Check(s.Sources["ui-kit"] == "with:o/front" && s.Sources["verify"] == ".claude/skills", "skills' sources");
            Check(Text("skills", "ui-kit", "SKILL.md").EndsWith("front ui\n") && Text("skills", "verify", "SKILL.md").EndsWith("back verify\n"), "first wins");
            Equal(string.Join(", ", s.Skipped), "reviewer (o/front), verify (o/front)", "what it lost; its own second source is no loss");
            var step = Logged(job.Id, "base");
            Check(S(step["with"]![0]) == "o/front@" + Git(front, "rev-parse", "HEAD") && step["skipped"]!.AsArray().Count == 2, "logged");
            var mate = new Ctx("o/front", 12, Config.CloneDir("o/front"), "main");
            Check(Worktrees.Mates(home) is [var only] && only == mate, "its Ctx, with the home's issue number");

            // every issue call mounts the companions' worktrees; a PR review is of one repo
            Check(Worktrees.MateWts(home).Count == 0, "no worktree yet");
            var (wt, own) = (Path.GetFullPath(Worktrees.Worktree(mate, home)), Worktrees.Worktree(home));
            Equal(Git(wt, "rev-parse", "--abbrev-ref", "HEAD"), "feature/back-issue-12", "never feature/issue-12: the companion has its own issue 12");
            Equal(Path.GetFileName(own), "issue-12", "the home's own");
            var plans = Directory.CreateDirectory(Path.Combine(Config.WtRoot("o/back"), "plans-12")).FullName;
            Fake(() => Result("STATUS: plan-ready"));
            Claude.Run(home, "p", "plan", slot: "plan");
            Claude.Run(home, "p", "task-0");
            Claude.Run(home, "p", "pr-review", slot: "pr-review", wt: own);
            Check(Prompts[0].Contains($"- `o/front` at `{wt}`, base `main`. Its change is `git -C {wt} diff origin/main...HEAD`.") && Prompts[0].Contains(Claude.WithPlan), "the plan names it");
            Check(Prompts[1].Contains($"`{wt}`") && !Prompts[1].Contains(Claude.WithPlan), "so does a task");
            Check(Argv[0].Where(a => a.StartsWith("--add-dir=")).SequenceEqual([$"--add-dir={plans}", $"--add-dir={wt}"]), "the plan's directory and the companion's");
            Check(Before(System(Argv[0]), "Backend rule.", "Contents of CLAUDE.md in o/front", "Frontend rule."), "the home's rules first");
            Check(!Prompts[2].Contains(wt) && !Argv[2].Contains($"--add-dir={wt}") && !System(Argv[2]).Contains("Frontend rule."), "never a PR review");
            return 0;
        });
    }

    private static void Worktree()
    {
        var wt = Worktrees.Worktree(c);
        Equal(Path.GetFullPath(wt), Path.GetFullPath(Path.Combine(Config.WtRoot("o/r"), "issue-3")), "where");
        Equal(Git(wt, "rev-parse", "HEAD"), Git(up, "rev-parse", "origin/main"), "from a fresh base");
        Py.WriteText(Path.Combine(wt, "mine.txt"), "x");
        Check(Worktrees.Worktree(c) == wt && File.Exists(Path.Combine(wt, "mine.txt")), "made once, then kept");
    }
}
