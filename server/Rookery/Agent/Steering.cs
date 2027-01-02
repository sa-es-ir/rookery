using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>A workflow with every slot and every key filled in.</summary>
public record Workflow(OrderedDictionary<string, Slot> Slots, IReadOnlyList<Slot> After, IReadOnlyList<string> With)
{
    public static Workflow BuiltIn => new(Config.Defaults.Workflow, [], []);

    /// <summary>(label, slot) for every slot and after step: what steer() checks and assembles.</summary>
    public IEnumerable<(string Label, Slot Slot)> All() =>
        Slots.Select(s => (s.Key, s.Value)).Concat(After.Select((s, i) => ($"after[{i}]", s)));

    /// <summary>As the portal and the run log show it.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        foreach (var (name, slot) in Slots)
            o[name] = Json(slot);
        o["after"] = new JsonArray([.. After.Select(Json)]);
        o["with"] = new JsonArray([.. With.Select(r => JsonValue.Create(r))]);
        return o;
    }

    public static JsonObject Json(Slot s)
    {
        var o = new JsonObject { ["agent"] = s.Agent };
        if (s.Mode is not null)
            o["mode"] = s.Mode;
        o["skills"] = new JsonArray([.. s.Skills.Select(k => JsonValue.Create(k))]);
        o["instructions"] = s.Instructions;
        return o;
    }
}

/// <summary>A repo in `with`, at its own freshly fetched base.</summary>
public record Companion(string Repo, string Base, string Sha, string ClaudeMd, string Guide);

/// <summary>What Steer() found at Sha. Guide names the file ClaudeMd came from; Sources and AgentSources say where each
/// skill and agent did; Skipped is what a companion brought and the home already had.</summary>
public record Steered(string Sha, string ClaudeMd, string Guide, Workflow Workflow,
    OrderedDictionary<string, OrderedDictionary<string, string>> Agents, OrderedDictionary<string, string> AgentSources,
    OrderedDictionary<string, string> Sources, OrderedDictionary<string, string> Skills, (string Repo, string Sha)? Org,
    Workflow? OrgWorkflow, IReadOnlyCollection<string> Skipped, IReadOnlyList<Companion> With);

/// <summary>What steers the agent, held to an allowlist: an invalid file fails the job, it never falls back.</summary>
public static partial class Steering
{
    /// <summary>Companion repos an issue may also change; each is a worktree and a block in every prompt.</summary>
    public const int MaxWith = 3;

    /// <summary>Every skill and agent name: it is rendered into prompts and --agent.</summary>
    public const string NamePattern = "[a-z0-9][a-z0-9-]*";

    private static readonly string[] Guides = ["CLAUDE.md", "AGENTS.md"];
    private static readonly string[] OwnSkills = [".rookery/skills", ".claude/skills"];
    private static readonly string[] SlotKeys = ["agent", "skills", "instructions"];
    private static readonly string[] StepKeys = ["agent", "mode", "skills", "instructions"];

    /// <summary>At the top of the body of a PR that changes any of it.</summary>
    public const string ConfigWarning = "> ⚠ This PR changes agent configuration (`.rookery/`, `.claude/`, or the root "
        + "`CLAUDE.md` or `AGENTS.md`). Once merged, it steers how Rookery works on this repo.\n\n";

    /// <summary>What Pin() reads from base: a PR that changes any of it steers Rookery once merged.</summary>
    public static readonly string[] Steers = [".rookery", ".claude", .. Guides];

    private static readonly ConcurrentDictionary<string, Lock> FetchLocks = [];

    [GeneratedRegex(@"\A" + NamePattern + @"\z")]
    public static partial Regex Name { get; }

    public static Func<string, string, string, string, string?, Steered> Steer { get; set; } = Read;

    /// <summary>Under the repo's lock: the portal's workflow view fetches from an HTTP thread while the repo's worker may
    /// be fetching too, and two fetches race on the same ref lock.</summary>
    public static void Fetch(string repo, string path, string branch, bool check = true)
    {
        lock (FetchLocks.GetOrAdd(repo, _ => new()))
            Shell.Sh(["git", "fetch", "origin", branch], cwd: path, check: check, env: GitHub.Auth(repo));
    }

    /// <summary>Reads what steers the agent from a freshly fetched base, once at job start, for every call in the job. Not
    /// from the worktree: those are the files a task agent edits mid-run, so a change steers the bot only after a human
    /// merges it. A bad input fails the job here. An owner with nothing to run on fails first (NoKeyException): no fetch,
    /// no plugin, no label, no claude call.</summary>
    public static void Pin(Ctx c)
    {
        var (provider, keyId, _) = Providers.For(c.Repo);
        var job = Shell.Active[c.Repo];
        // set first, so Finish() removes it whatever Steer() gets to
        job.Plugin = Path.Combine(Config.Workspace, "plugins", c.Repo.Replace('/', '_'), $"job-{job.Id}");
        var s = job.Steered = Steer(c.Repo, c.Path, c.Base, job.Plugin, null);
        // once per job, like CLAUDE.md, so every call in it reads the same notes, and the log names them
        var file = Config.MemoryFile(c.Repo);
        var notes = Config.Memory && File.Exists(file) ? Py.ReadText(file) : "";
        var said = notes == "" ? "" : $"{Py.Len(notes)}, {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(notes)))[..12]}";
        var most = s.Workflow.All().Max(x => Bytes(x.Slot.Instructions));
        if (notes != "" && Bytes(s.ClaudeMd) + s.With.Sum(w => Bytes(w.ClaudeMd)) + Bytes(notes) + most > Config.Defaults.ClaudeMdMax)
        {
            // Steer() already failed the job if CLAUDE.md alone were over: the notes are the extra
            Shell.Log($"#{c.N} repo notes left out: CLAUDE.md, notes and instructions would pass {Config.Defaults.ClaudeMdMax / 1024} KB");
            (notes, said) = ("", "left out: over the 64 KB limit");
        }
        job.Memory = notes;
        job.Harness = Providers.Harness(c.Repo, provider, keyId is not null);
        List<(string, JsonNode?)> step = [("branch", c.Base), ("sha", s.Sha), ("provider", provider), ("harness", job.Harness)];
        if (keyId is not null)
            step.Add(("key_id", keyId));
        if (s.Guide != "")
            step.Add(("guide", s.Guide));
        step.Add(("skills", Py.List(s.Sources.Keys.Order(StringComparer.Ordinal))));
        step.Add(("sources", Map(s.Sources)));
        step.Add(("agents", Py.List(s.AgentSources.Where(a => a.Value != "built-in").Select(a => a.Key).Order(StringComparer.Ordinal))));
        if (s.Org is { } org)
            step.Add(("org", $"{org.Repo}@{org.Sha}"));
        if (s.With.Count > 0)
            step.Add(("with", Py.List(s.With.Select(w => $"{w.Repo}@{w.Sha}"))));
        if (s.Skipped.Count > 0)
            step.Add(("skipped", Py.List(s.Skipped)));
        if (said != "")
            step.Add(("memory", said));
        Db.Step(c.Repo, "base", [.. step]);
        Shell.Log($"#{c.N} pinned origin/{c.Base} at {s.Sha[..Math.Min(12, s.Sha.Length)]}: {Py.Len(s.ClaudeMd)} chars of "
            + $"{(s.Guide == "" ? "CLAUDE.md" : s.Guide)}, skills {Py.Dumps(Map(s.Sources))}");
    }

    /// <summary>Where repo keeps its own config: .rookery/, or the root of an owner's .rookery repo, whose root is the
    /// owner's defaults.</summary>
    public static string ConfigDir(string repo) => repo.Split('/')[1] == Texts.Org ? "" : ".rookery/";

    /// <summary>repo's config files on its base as of the last fetch, path under ConfigDir() to text: what the portal's
    /// editor starts from, read even when the config does not validate.</summary>
    public static OrderedDictionary<string, string> ConfigFiles(string repo)
    {
        var (path, at) = (Config.CloneDir(repo), $"origin/{Config.Repos[repo]}:{ConfigDir(repo)}");
        var agents = Py.SplitLines(Shell.Sh(["git", "ls-tree", "--name-only", at + "agents"], cwd: path, check: false));
        var files = new OrderedDictionary<string, string>();
        foreach (var f in agents.Select(a => $"agents/{a}").Prepend("workflow.json").Where(f => Texts.ConfigFile.IsMatch(f)))
        {
            // byte for byte: an editor saving the file untouched must save the same bytes
            if (Encoding.UTF8.GetString(Shell.Raw(["git", "cat-file", "blob", at + f], path).Output) is { Length: > 0 } text)
                files[f] = text;
        }
        return files;
    }

    /// <summary>Opens a PR on repo that sets files (path under ConfigDir() to text, null deletes) on a freshly fetched base:
    /// the portal's only way to change what steers Rookery. The commit is built in a throwaway index, so neither the
    /// clone's checkout nor a worktree is touched, and Steer() runs at it first: a PR that would fail the next job at
    /// start is never opened. The PR's URL.</summary>
    public static Func<string, OrderedDictionary<string, string?>, string, string> Propose { get; set; } = (repo, files, by) =>
    {
        var (branch, path, dir) = (Config.Repos[repo], Config.CloneDir(repo), ConfigDir(repo));
        if (files.Count == 0 || !files.Keys.All(f => Texts.ConfigFile.IsMatch(f)))
            throw new RookeryException($"only workflow.json and agents/<name>.md under {(dir == "" ? "the repo root" : dir)} can change here");
        Fetch(repo, path, branch);
        var names = string.Join(", ", files.Keys.Select(f => dir + f));
        var commit = InTemp(tmp =>
        {
            string Git(params string[] args) =>
                Shell.Sh(["git", .. args], cwd: path, env: new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(tmp, "index") });
            var head = Git("rev-parse", $"origin/{branch}");
            Git("read-tree", head);
            foreach (var (f, text) in files)
            {
                if (text is null)
                {
                    Git("update-index", "--force-remove", dir + f);
                    continue;
                }
                Py.WriteText(Path.Combine(tmp, "blob"), text);
                var blob = Git("hash-object", "-w", "--no-filters", Path.Combine(tmp, "blob"));
                Git("update-index", "--add", "--cacheinfo", $"100644,{blob},{dir + f}");
            }
            var tree = Git("write-tree");
            if (tree == Git("rev-parse", head + "^{tree}"))
                throw new RookeryException($"that is already what {branch} has");
            var commit = Git("commit-tree", tree, "-p", head, "-m", $"Rookery config: {names}", "-m", $"Proposed from the Rookery portal by @{by}.");
            Steer(repo, path, branch, Path.Combine(tmp, "plugin"), commit);
            return commit;
        });
        var to = $"rookery/config-{Guid.NewGuid().ToString("n")[..8]}";
        // to a URL, so it carries the App's token whatever origin is
        Shell.Sh(["git", "push", $"https://github.com/{repo}.git", $"{commit}:refs/heads/{to}"], cwd: path, env: GitHub.Auth(repo));
        Shell.Log($"{repo} config PR from {to} for {by}: {names}");
        return GitHub.Gh(repo, ["pr", "create", "--base", branch, "--head", to, "--title", $"Rookery config: {names}", "--body-file", "-"],
            input: $"{ConfigWarning}Proposed from the Rookery portal by @{by}. Rookery checked it against `{branch}` the way a job checks at "
                + "start; it changes nothing until someone merges it.\n\n"
                + string.Join("\n", files.Select(f => $"- {(f.Value is null ? "deletes" : "sets")} `{dir + f.Key}`")));
    };

    /// <summary>Runs use on a directory that is gone after it. Under plugins/, which startup clears.</summary>
    public static T InTemp<T>(Func<string, T> use)
    {
        var tmp = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(Config.Workspace), "plugins", $"tmp{Guid.NewGuid():n}")).FullName;
        try
        {
            return use(tmp);
        }
        finally
        {
            Directory.Delete(tmp, true);
        }
    }

    /// <summary>(file, text) of the first root guide that read finds non-empty, ("", "") when none is.</summary>
    public static (string File, string Text) Guide(Func<string, string> read) =>
        Guides.Select(f => (f, read(f))).FirstOrDefault(g => g.Item2 != "", ("", ""));

    /// <summary>path's top-level frontmatter, key to raw value, continuation lines folded in. A key outside keys
    /// fails the job: hooks: would run shell here. The CLI reads the file itself; this only gates it.</summary>
    public static OrderedDictionary<string, string> Frontmatter(string path, string[] keys, string where)
    {
        var text = File.Exists(path) ? Py.ReadText(path) : "";
        var m = FrontmatterBlock.Match(text.StartsWith('\ufeff') ? text[1..] : text);
        var meta = new OrderedDictionary<string, string>();
        string? key = null;
        // dedent: YAML takes a uniformly indented block as the top level, so must we
        foreach (var line in m.Success ? Py.SplitLines(Py.Dedent(m.Groups[1].Value)) : [])
        {
            if (Py.Strip(line) == "" || line.StartsWith('#'))
                continue;
            if (Py.IsSpace(line[0]) || line.StartsWith("- ") || line == "-")   // belongs to the key above
            {
                if (key is not null)
                    meta[key] = Py.Strip(meta[key] + " " + Py.Strip(line));
                continue;
            }
            var at = line.IndexOf(':');
            key = Py.Strip(at < 0 ? line : line[..at]);
            var value = at < 0 ? "" : Py.Strip(line[(at + 1)..]);
            if (!keys.Contains(key))
                throw new RookeryException($"{where}: frontmatter `{key}` is not allowed — only {string.Join(", ", keys)}.");
            meta[key] = value is ">" or "|" or ">-" or "|-" ? "" : value.Trim('\'', '"');
        }
        return meta;
    }

    /// <summary>An agent file's text under its frontmatter, for a harness that does not read the file itself.</summary>
    public static string Persona(string path)
    {
        var text = Py.ReadText(path).TrimStart('\ufeff');
        return FrontmatterBlock.Match(text) is { Success: true } m ? text[(m.Index + m.Length)..] : text;
    }

    /// <summary>An agent file held to the allowlist. The CLI reads the persona itself, from the plugin.</summary>
    public static OrderedDictionary<string, string> ParseAgent(string path, string where)
    {
        var meta = Frontmatter(path, Config.Defaults.AgentKeys, where);
        var stem = Path.GetFileNameWithoutExtension(path);
        if (!Name.IsMatch(stem) || meta.GetValueOrDefault("name", stem) != stem)
            throw new RookeryException($"{where}: an agent's name must match `{NamePattern}` and its filename.");
        if (meta.TryGetValue("model", out var model) && !Config.Defaults.Models.Contains(model))
            throw new RookeryException($"{where}: `model` must be one of {string.Join(", ", Config.Defaults.Models)}.");
        return meta;
    }

    /// <summary>A workflow.json with under (the owner's workflow, else the built-in) filling what it leaves out. Its
    /// after replaces under's whole; its with is the file's own only: an owner-wide list would let every repo
    /// write every repo.</summary>
    public static Workflow Workflow(string text, string where, Workflow? under = null)
    {
        under ??= Rookery.Workflow.BuiltIn;
        var (slots, maxSteps) = (Config.Defaults.Workflow.Keys, Config.Defaults.MaxSteps);
        JsonNode? parsed;
        try
        {
            parsed = text == "" ? new JsonObject() : Py.Loads(text);
        }
        catch (JsonException e)
        {
            throw new RookeryException($"{where} is not valid JSON: {e.Message}");
        }
        if (parsed is not JsonObject given || given.Any(p => !slots.Contains(p.Key) && p.Key is not ("after" or "with")))
            throw new RookeryException($"{where}: the top level is an object with only {string.Join(", ", slots)}, after, with.");
        var after = given.ContainsKey("after") ? given["after"] as JsonArray : [];
        if (after is null || after.Count > maxSteps)
            throw new RookeryException($"{where}: `after` is a list of at most {maxSteps} steps.");
        var with = given.ContainsKey("with") ? Strings(given["with"]) : [];
        if (with is null || with.Length > MaxWith || !with.All(r => Texts.Repo.IsMatch(r)) || with.Distinct().Count() < with.Length)
            throw new RookeryException($"{where}: `with` is a list of at most {MaxWith} different repos, each `owner/name`.");

        Slot One(string label, JsonNode? node, Slot fallback, bool step)
        {
            var allowed = step ? StepKeys : SlotKeys;
            if (node is not JsonObject s || s.Any(p => !allowed.Contains(p.Key)))
                throw new RookeryException($"{where}: `{label}` is an object with only {string.Join(", ", allowed)}.");
            var agent = s.ContainsKey("agent") ? Str(s["agent"]) : fallback.Agent;
            var skills = s.ContainsKey("skills") ? Strings(s["skills"]) : fallback.Skills;
            var instructions = s.ContainsKey("instructions") ? Str(s["instructions"]) : fallback.Instructions;
            if (agent is null && s["agent"] is not null || instructions is null || skills is null)
            {
                throw new RookeryException($"{where}: in `{label}`, `agent` is a name or null, `skills` a list of "
                    + "names, `instructions` a string.");
            }
            var mode = Str(s["mode"]);
            if (step && (string.IsNullOrEmpty(agent) || mode is null || !Config.Defaults.Modes.ContainsKey(mode)))
                throw new RookeryException($"{where}: `{label}` needs an `agent` and a `mode`, {string.Join(" or ", Config.Defaults.Modes.Keys)}.");
            foreach (var name in agent is null ? skills : skills.Append(agent))
            {
                if (!Name.IsMatch(name))
                    throw new RookeryException($"{where}: `{name}` in `{label}` — a name must match `{NamePattern}`.");
            }
            return new(agent, skills, instructions, mode);
        }

        var all = new OrderedDictionary<string, Slot>();
        foreach (var slot in slots)
            all[slot] = given.ContainsKey(slot) ? One(slot, given[slot], under.Slots[slot], false) : under.Slots[slot];
        var steps = given.ContainsKey("after") ? [.. after.Select((s, i) => One($"after[{i}]", s, new(null, [], ""), true))] : under.After;
        // a step's commit subject and PR section carry its agent's name: two would collide
        if (steps.DistinctBy(s => s.Agent).Count() < steps.Count)
            throw new RookeryException($"{where}: `after` names an agent twice; each step needs its own.");
        return new(all, steps, with);
    }

    [GeneratedRegex(@"\A[\s\x1c-\x1f]*---[ \t]*\r?\n(.*?)\r?\n---", RegexOptions.Singleline)]
    private static partial Regex FrontmatterBlock { get; }

    // Pin()'s work, minus the job: fetch, validate everything that steers the agent, assemble the plugin at plug. The
    // portal's workflow view calls it too, so the page and the next run cannot disagree; Propose() calls it at an unpushed
    // sha. Throws on the first bad input. First wins: the repo's own (.rookery/, .claude/skills), its owner's
    // <owner>/.rookery, then the built-in agents, catalog and workflow.
    private static Steered Read(string repo, string path, string branch, string plug, string? sha)
    {
        if (sha is null)
            sha = Fetched(repo, path, branch);
        var org = OrgOf(repo);
        var (guide, md) = Guide(f => Blob(path, sha, f));
        var orgWorkflow = org is { } o ? Workflow(Blob(o.Path, o.Sha, "workflow.json"), $"workflow.json in {o.Repo}") : null;
        var own = $".rookery/workflow.json on {branch}";
        var workflow = Workflow(Blob(path, sha, ".rookery/workflow.json"), own, orgWorkflow);
        var mates = workflow.With.Select(r => Mate(repo, r, own)).ToList();
        foreach (var (label, slot) in workflow.All())
        {
            var size = Bytes(md) + mates.Sum(m => Bytes(m.ClaudeMd)) + Bytes(slot.Instructions);
            if (size <= Config.Defaults.ClaudeMdMax)
                continue;
            var also = (mates.Any(m => m.ClaudeMd != "") ? " and the companions' CLAUDE.md or AGENTS.md" : "")
                + (slot.Instructions != "" ? $" plus the `{label}` instructions in .rookery/workflow.json" : "");
            throw new RookeryException($"{(guide == "" ? "CLAUDE.md" : guide)}{also} on {branch} is {size / 1024} KB; Rookery passes it to "
                + $"the agent in one argument, which is capped at {Config.Defaults.ClaudeMdMax / 1024} KB. "
                + "Shorten it on the base branch, then comment again.");
        }

        // one plugin per job (the CLI loads exactly one per --plugin-dir), so all in it is `rk:<name>`. Only skills/ and
        // agents/: hooks/, .mcp.json or commands/ from any source never get in
        var (skills, agents) = (Path.Combine(plug, "skills"), Path.Combine(plug, "agents"));
        Directory.CreateDirectory(Path.Combine(plug, ".claude-plugin"));
        Py.WriteText(Path.Combine(plug, ".claude-plugin", "plugin.json"), """{"name": "rk"}""");
        Directory.CreateDirectory(skills);

        // the built-in agents, then the owner's, then the repo's: a later one of the same name replaces the role. Top-level
        // *.md only: the CLI reads nothing else from agents/
        CopyTree(Path.Combine(Config.Here, "agents"), agents);
        var by = new OrderedDictionary<string, string>();
        foreach (var file in Directory.EnumerateFiles(agents, "*.md").Order(StringComparer.Ordinal))
            by[Path.GetFileNameWithoutExtension(file)] = "built-in";
        void Agents(string cwd, string at, string source, string label, Func<string, bool> keep)
        {
            foreach (var name in Untar(cwd, at, source, agents, e => e.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile
                && !e.Name.Contains('/') && e.Name.EndsWith(".md") && keep(Path.GetFileNameWithoutExtension(e.Name))))
                by[Path.GetFileNameWithoutExtension(name)] = label;
        }
        if (org is { } first)
            Agents(first.Path, first.Sha, "agents", first.Repo, _ => true);
        Agents(path, sha, ".rookery/agents", ".rookery/agents", _ => true);

        // the first source to bring a skill's name wins, its files only
        var won = new OrderedDictionary<string, string>();
        void Skills(string cwd, string at, string source, string label, Func<string, bool> keep)
        {
            Untar(cwd, at, source, skills, e => keep(e.Name.Split('/')[0]));
            foreach (var d in Directory.EnumerateDirectories(skills).Select(d => Path.GetFileName(d)).Order(StringComparer.Ordinal))
                won.TryAdd(d, label);
        }
        foreach (var source in OwnSkills)
            Skills(path, sha, source, source, name => !won.ContainsKey(name));
        if (org is { } then)
            Skills(then.Path, then.Sha, "skills", then.Repo, name => !won.ContainsKey(name));
        // the catalog only as far as this repo enabled it; names are Name-checked, so no `..`
        foreach (var name in workflow.All().SelectMany(s => s.Slot.Skills).Distinct().Where(k => !won.ContainsKey(k)).Order(StringComparer.Ordinal).ToList())
        {
            var from = Path.Combine(Config.Here, "skills", name);
            if (!Directory.Exists(from))
                continue;
            CopyTree(from, Path.Combine(skills, name));
            won[name] = "catalog";
        }
        // a companion only adds, never replaces: a name the home's assembly has stays the home's, so a frontend `reviewer`
        // can never become a backend run's reviewer. Between companions, first wins
        var skipped = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var m in mates)
        {
            var (clone, label) = (Config.CloneDir(m.Repo), $"with:{m.Repo}");
            bool New(string name, OrderedDictionary<string, string> have)
            {
                if (!have.TryGetValue(name, out var from))
                    return true;
                if (from != label)   // its own second source is no loss
                    skipped.Add($"{name} ({m.Repo})");
                return false;
            }
            Agents(clone, m.Sha, ".rookery/agents", label, name => New(name, by));
            foreach (var source in OwnSkills)
                Skills(clone, m.Sha, source, label, name => New(name, won));
        }

        // where a file came from, for the error that names it
        string Where(string source, string sub, string file) =>
            source == org?.Repo || source.StartsWith("with:") ? $"{sub}/{file} in {(source.StartsWith("with:") ? source[5..] : source)}"
            : $"{source}/{file} on {branch}";
        var described = new OrderedDictionary<string, string>();
        foreach (var (name, source) in won.OrderBy(w => w.Key, StringComparer.Ordinal))
        {
            var where = source == "catalog" ? $"catalog skill {name}" : Where(source, "skills", name);
            if (!Name.IsMatch(name))
                throw new RookeryException($"{where}: a skill name must match `{NamePattern}`.");
            described[name] = Frontmatter(Path.Combine(skills, name, "SKILL.md"), Config.Defaults.SkillKeys, where).GetValueOrDefault("description", "");
        }
        var parsed = new OrderedDictionary<string, OrderedDictionary<string, string>>();
        foreach (var (name, source) in by.OrderBy(a => a.Key + ".md", StringComparer.Ordinal))
            parsed[name] = ParseAgent(Path.Combine(agents, name + ".md"), source == "built-in" ? $"agent {name}" : Where(source, "agents", name + ".md"));
        // --agent with a name that does not exist is silently ignored: never pass one
        foreach (var (label, slot) in workflow.All())
        {
            var missing = slot.Agent is { Length: > 0 } a && !parsed.ContainsKey(a) ? ("agent", a)
                : slot.Skills.FirstOrDefault(k => !won.ContainsKey(k)) is { } k ? ("skill", k) : default;
            if (missing == default)
                continue;
            var owners = orgWorkflow?.All().FirstOrDefault(s => s.Label == label).Slot;
            var file = owners is not null && JsonNode.DeepEquals(Rookery.Workflow.Json(owners), Rookery.Workflow.Json(slot)) ? $"workflow.json in {org?.Repo}" : own;
            throw new RookeryException($"{file}: `{label}` names the {missing.Item1} `{missing.Item2}`, and there is no {missing.Item1} by that name.");
        }
        return new(sha, md, guide, workflow, parsed, by, won, described, org is { } r ? (r.Repo, r.Sha) : null, orgWorkflow, skipped, mates);
    }

    // the sha of a freshly fetched base
    private static string Fetched(string repo, string path, string branch)
    {
        Fetch(repo, path, branch);
        return Shell.Sh(["git", "rev-parse", $"origin/{branch}"], cwd: path);
    }

    // the owner's .rookery repo, when the App is installed on it; else null, and no owner defaults apply
    private static (string Repo, string Path, string Sha)? OrgOf(string repo)
    {
        var org = $"{repo.Split('/')[0]}/{Texts.Org}";
        if (!Config.Repos.TryGetValue(org, out var branch))
            return null;
        var path = Config.CloneDir(org);
        if (branch == "" || !Directory.Exists(path))   // never run without them, even once
            throw new RookeryException($"Rookery is still cloning {org}, which holds this owner's defaults. Try again in a minute.");
        return (org, path, Fetched(org, path, branch));
    }

    private static Companion Mate(string home, string repo, string where)
    {
        var why = repo == home ? "is the repo itself" : repo.Split('/')[0] != home.Split('/')[0] ? "has another owner"
            : !Config.Repos.ContainsKey(repo) || repo.Split('/')[1] == Texts.Org ? "is not a repo Rookery is installed on" : null;
        if (why is not null)
        {
            throw new RookeryException($"{where}: `with` names {repo}, which {why}. A companion is "
                + "another repo of the same owner, with the Rookery App installed on it.");
        }
        var (branch, path) = (Config.Repos[repo], Config.CloneDir(repo));
        if (branch == "" || !Directory.Exists(path))   // never run without it, even once
            throw new RookeryException($"Rookery is still cloning {repo}, which `with` names. Try again in a minute.");
        var sha = Fetched(repo, path, branch);
        var (guide, md) = Guide(f => Blob(path, sha, f));
        return new(repo, branch, sha, md, guide);
    }

    // the object at sha:path, "" when there is none
    private static string Oid(string cwd, string sha, string path) =>
        Shell.Sh(["git", "rev-parse", "--verify", "--quiet", $"{sha}:{path}"], cwd: cwd, check: false);

    private static string Blob(string cwd, string sha, string path) =>
        Oid(cwd, sha, path) is { Length: > 0 } oid ? Shell.Sh(["git", "cat-file", "blob", oid], cwd: cwd) : "";

    // source at sha into dest, the entries keep takes; the names of those. Nothing when sha has no source
    private static List<string> Untar(string cwd, string sha, string source, string dest, Func<TarEntry, bool> keep)
    {
        if (Oid(cwd, sha, source) == "")
            return [];
        var (code, tar) = Shell.Raw(["git", "archive", $"{sha}:{source}"], cwd);
        if (code != 0)
            throw new RookeryException($"git archive failed ({code}): {source} is not a directory");
        var names = new List<string>();
        using var kept = new MemoryStream();
        using (var reader = new TarReader(new MemoryStream(tar)))
        using (var writer = new TarWriter(kept, leaveOpen: true))
        {
            while (reader.GetNextEntry(copyData: true) is { } entry)
            {
                if (!keep(entry))
                    continue;
                entry.Mode &= ~(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
                writer.WriteEntry(entry);
                names.Add(entry.Name);
            }
        }
        kept.Position = 0;
        TarFile.ExtractToDirectory(kept, dest, overwriteFiles: true);   // refuses a path, a link or a chain of links out of dest
        return names;
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var dir in Directory.EnumerateDirectories(from))
            CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    private static int Bytes(string text) => Encoding.UTF8.GetByteCount(text);


    private static JsonObject Map(OrderedDictionary<string, string> map) => new(map.Select(m => KeyValuePair.Create(m.Key, (JsonNode?)m.Value)));

    private static string? Str(JsonNode? n) => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : null;

    // null unless it is a list of strings only
    private static string[]? Strings(JsonNode? n) => n is JsonArray a && a.All(x => Str(x) is not null) ? [.. a.Select(x => Str(x)!)] : null;
}
