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

    private static JsonObject Json(Slot s)
    {
        var o = new JsonObject { ["agent"] = s.Agent };
        if (s.Mode is not null)
            o["mode"] = s.Mode;
        o["skills"] = new JsonArray([.. s.Skills.Select(k => JsonValue.Create(k))]);
        o["instructions"] = s.Instructions;
        return o;
    }
}

/// <summary>What steers the agent, held to an allowlist: an invalid file fails the job, it never falls back.</summary>
public static partial class Steering
{
    /// <summary>Companion repos an issue may also change; each is a worktree and a block in every prompt.</summary>
    public const int MaxWith = 3;

    /// <summary>Every skill and agent name: it is rendered into prompts and --agent.</summary>
    public const string NamePattern = "[a-z0-9][a-z0-9-]*";

    private static readonly string[] Guides = ["CLAUDE.md", "AGENTS.md"];
    private static readonly string[] SlotKeys = ["agent", "skills", "instructions"];
    private static readonly string[] StepKeys = ["agent", "mode", "skills", "instructions"];

    [GeneratedRegex(@"\A" + NamePattern + @"\z")]
    public static partial Regex Name { get; }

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

    private static string? Str(JsonNode? n) => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : null;

    // null unless it is a list of strings only
    private static string[]? Strings(JsonNode? n) => n is JsonArray a && a.All(x => Str(x) is not null) ? [.. a.Select(x => Str(x)!)] : null;
}
