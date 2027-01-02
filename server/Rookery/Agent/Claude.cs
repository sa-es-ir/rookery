using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>Every agent call, and what holds it: no MCP, none of the target repo's settings, the deny rules, the caps,
/// RUN_AS. The claude CLI's command line is here; the other harnesses' are in Copilot and OpenCode.</summary>
public static class Claude
{
    /// <summary>The one re-ask for a reply with no STATUS line.</summary>
    public static readonly string NoMarker = Config.Prompt("no-marker.md");

    /// <summary>Before the repo's notes: advisory, the code and CLAUDE.md win.</summary>
    public static readonly string MemoryNote = Config.Prompt("memory-note.md");

    public static readonly string OfferSkills = Config.Prompt("offer-skills.md");
    public static readonly string WithPlan = Config.Prompt("with-plan.md");

    private static readonly string UseSkill = Config.Prompt("use-skill.md");
    private static readonly string WithRepos = Config.Prompt("with-repos.md");
    private static readonly string SystemPrompt = Config.Prompt("system.md");

    // They match the command after hooks rewrite it, so an RTK hook turning `git push` into `rtk git push` would slip past
    // the first two; `rtk proxy <cmd>` runs <cmd> raw, past all four.
    private static readonly string[] Denied = ["Bash(git push:*)", "Bash(gh:*)", "Bash(rtk git push:*)", "Bash(rtk gh:*)", "Bash(rtk proxy:*)"];

    /// <summary>One call, checked against the caps, recorded and logged: the STATUS value and the reply without it. One
    /// session per key: planning is one long thread, each task is its own.</summary>
    /// <param name="slot">The workflow slot that gives the agent, skills and instructions.</param>
    /// <param name="step">An `after` step (or the memory call's slot) in place of slot.</param>
    /// <param name="perJob">The session is this job's own: the review and `after` steps re-run whole on every approve, and a
    /// resumed one repeats its last verdict instead of looking again.</param>
    /// <param name="wt">Runs there, not in the issue's worktree.</param>
    public static (string Status, string Reply) Run(Ctx c, string prompt, string key = "plan", bool resume = false,
        string slot = "task", Slot? step = null, bool perJob = false, string? wt = null)
    {
        var job = Shell.Active.GetValueOrDefault(c.Repo);
        var pinned = job?.Steered;
        var sid = Py.Uuid5($"{c.Repo}#{c.N}/{key}" + (perJob ? $"/job-{job?.Id}" : ""));
        var s = step ?? (pinned?.Workflow ?? Workflow.BuiltIn).Slots[slot];
        // the companions' worktrees beside the issue's; a PR review is of one PR, in one repo
        var mates = step is null && slot == "pr-review" ? [] : Worktrees.MateWts(c).ConvertAll(m => (m.Mate, Wt: Path.GetFullPath(m.Wt)));
        if (mates.Count > 0)
        {
            prompt += "\n\n" + Py.Format(WithRepos, ("repos", string.Join("\n", mates.Select(m => $"- `{m.Mate.Repo}` at `{m.Wt}`, base "
                + $"`{m.Mate.Base}`. Its change is `git -C {m.Wt} diff origin/{m.Mate.Base}...HEAD`.")))) + (step is null && slot == "plan" ? WithPlan : "");
        }
        // a skill in the plugin alone almost never fires; named in the prompt, it does
        foreach (var skill in s.Skills)
            prompt += "\n\n" + Py.Format(UseSkill, ("name", skill));
        // the repo's and owner's own skills, unnamed by this slot, are offered, not ordered. Not the catalog's: those are in
        // the plugin only because some other slot enabled them
        var offer = (pinned?.Sources ?? []).Where(k => k.Value != "catalog" && !s.Skills.Contains(k.Key)).Select(k => k.Key).Order(StringComparer.Ordinal).ToList();
        if (offer.Count > 0)
            prompt += "\n\n" + Py.Format(OfferSkills, ("names", string.Join(", ", offer.Select(k => $"`rk:{k}`"))));

        // the prompt goes on stdin, never argv: Linux caps one argv entry at 128 KB. None of the target repo's settings: its
        // hooks would run here, its skills and CLAUDE.md would come from the worktree. No MCP: its .mcp.json would spawn
        // servers here, and the login's claude.ai connectors would reach every tenant's agent
        List<string> cmd = ["claude", "-p", "--output-format", "json", "--permission-mode", "bypassPermissions",
            "--setting-sources", "user", "--strict-mcp-config", .. s.Args ?? []];
        if (job?.Plugin is { } plugin)
            cmd.Add($"--plugin-dir={plugin}");
        var plans = Path.Combine(Path.GetFullPath(Config.WtRoot(c.Repo)), $"plans-{c.N}");
        if (Directory.Exists(plans))   // this issue's plan is outside cwd
            cmd.Add($"--add-dir={plans}");
        cmd.AddRange(mates.Select(m => $"--add-dir={m.Wt}"));
        // the slot's instructions land after the persona, which --agent puts in the system prompt
        var rules = new List<string>();
        if (pinned is not null && pinned.ClaudeMd != "")
            rules.Add($"Contents of {pinned.Guide} (the repo's own instructions, from {c.Base}):\n\n{pinned.ClaudeMd}");
        rules.AddRange(from m in mates
                       from w in pinned!.With
                       where w.Repo == m.Mate.Repo && w.ClaudeMd != ""
                       select $"Contents of {w.Guide} in {w.Repo} (a companion repo's own instructions, from {w.Base}), for its files only:\n\n{w.ClaudeMd}");
        if (job is not null && job.Memory != "")
            rules.Add(MemoryNote + job.Memory);
        if (s.Instructions != "")
            rules.Add($"Instructions for this step (.rookery/workflow.json, from {c.Base}):\n\n{s.Instructions}");
        var system = rules.Count > 0 ? SystemPrompt + string.Join("\n\n", rules) : "";
        if (system != "")   // `=`: a value that starts with "-" stays a value
            cmd.Add("--append-system-prompt=" + system);
        // the agent never publishes: deny rules beat bypassPermissions
        cmd.AddRange(["--disallowed-tools", .. Denied]);
        string? model;
        if (!string.IsNullOrEmpty(s.Agent))
        {
            // a plugin agent; its `model:` is honoured. Its `tools` list is a role hint, not a boundary
            cmd.AddRange(["--agent", $"rk:{s.Agent}"]);
            model = pinned?.Agents.GetValueOrDefault(s.Agent)?.GetValueOrDefault("model");
        }
        else
        {
            model = s.Model ?? "sonnet";
            cmd.AddRange(["--model", model]);
        }
        if (Config.RunAs != "")
            cmd.InsertRange(0, Shell.AsAgent("exec \"$@\""));
        Db.CheckCaps(c.Repo);
        // read once: the admin page can switch it mid-call, and the env and the price must agree. Through sudo the env needs
        // the sudoers env_keep line (DEPLOY.md §5b)
        var (provider, keyId, secret) = Providers.For(c.Repo);
        var env = Providers.Env(provider, secret);
        // a conversation goes on where it started: another harness has no such session
        var harness = Config.Defaults.Providers[provider].Key is null ? "claude"
            : (resume ? Providers.HarnessOf(sid) : null) ?? job?.Harness ?? Providers.Harness(c.Repo, provider, keyId is not null);
        if (!Providers.Installed(harness))   // never another one in its place: someone chose this one
            throw new RookeryException($"the harness of this run, {harness}, is not installed on this Rookery server. Choose another one, or ask the operator to install it.");
        wt ??= Worktrees.Worktree(c);
        Shell.Log($"#{c.N} {harness} {key}{(resume ? " (resume)" : "")} — this takes a while...");

        string Call(string session, string input) => Shell.Sh([.. cmd, session, sid], cwd: wt, env: env, input: input, track: c.Repo);
        (string Text, Match Marker) Ask(bool resume, string input, string key)
        {
            var (output, text, marker, usd) = ("", "", Match.Empty, 0.0);
            try
            {
                if (harness != "claude")
                {
                    // no system prompt to add to: what steers goes in front of the task. Args are claude's flags, and only
                    // the memory call has them, to take its tools away
                    var said = system == "" || input != prompt ? input : $"{system}\n\n---\n\n{input}";
                    (output, usd, var error) = harness == "copilot"
                        ? Copilot.Call(c, sid, said, wt, provider, secret, model, s.Agent, job?.Plugin, mates.Select(m => m.Wt), s.Args is null)
                        : OpenCode.Call(c, sid, said, wt, provider, secret, model, s.Agent, job?.Plugin, s.Args is null);
                    if (error != "")
                    {
                        output = "";
                        throw new RookeryException($"{harness} failed: {error}");
                    }
                    text = output;
                }
                else
                {
                    try
                    {
                        output = Call(resume ? "--resume" : "--session-id", input);
                    }
                    catch (RookeryException e) when (!resume && e.Message.Contains("already in use"))
                    {
                        // a previous run already created this session (it crashed, or we are being re-run): pick it up
                        Shell.Log($"#{c.N} session {sid} exists — resuming it");
                        output = Call("--resume", input);
                    }
                    usd = Providers.CostOf(output, provider);   // an unpriced model throws here; the run still counts below
                    text = (string?)Py.Loads(output)!["result"] ?? "";
                }
                marker = Texts.Marker.Match(text);
            }
            finally
            {
                // a failed call still counts as a run; its cost is lost with its stdout
                Db.Record(c.Repo, usd);
                // sid: the memory job finds the session's transcript by it; the re-ask is in the same one
                List<(string, JsonNode?)> detail = [("key", key), ("status", marker.Success ? marker.Groups[1].Value : output != "" ? "no-marker" : "failed"),
                    ("usd", usd), ("agent", s.Agent), ("skills", new JsonArray([.. s.Skills.Select(k => JsonValue.Create(k))])), ("model", model), ("provider", provider), ("harness", harness)];
                if (keyId is not null)
                    detail.Add(("key_id", keyId));
                if (!key.EndsWith("/status"))
                    detail.Add(("sid", sid));
                Db.Step(c.Repo, "claude", [.. detail]);
            }
            Shell.Log($"#{c.N} {harness} {key} -> {(marker.Success ? marker.Groups[1].Value : "NO STATUS MARKER")}");
            return (text, marker);
        }

        var (reply, status) = Ask(resume, prompt, key);
        if (status.Success)
            return (status.Groups[1].Value, Texts.Unmark(reply, status));
        if (reply != "")
        {
            // asked once more, in the same session, for the line alone. Still parsed, never inferred; the first reply is the reply
            Db.CheckCaps(c.Repo);
            if (Ask(true, NoMarker, $"{key}/status").Marker is { Success: true } late)
                return (late.Groups[1].Value, Texts.Unmark(reply));
        }
        throw new RookeryException($"no STATUS marker in agent reply:\n{Py.Tail(reply, 1500)}");
    }
}
