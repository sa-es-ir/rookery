// Run: dotnet run --project server/Rookery.Tests  (no framework, no network). Ported from test_agent.py
// phase by phase; fixtures/*.json are the cases Python and the local CLI run too.
using System.Text.Json.Nodes;
using Rookery;

var home = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(home, "prompts", "defaults.json")))
    home = Path.GetDirectoryName(home) ?? throw new("run it from a build inside the repo");
// before Config: .env only fills unset keys
foreach (var (key, value) in new[] { ("ROOKERY_HOME", home), ("WEBHOOK_SECRET", "s3cr3t"), ("REPOS_ONLY", ""), ("PROVIDER", "claude"),
    ("OWN", "o, P "), ("AGENT_USER", "rookery-agent"), ("GH_TOKEN", "x"), ("ANTHROPIC_API_KEY", "x"), ("CLIENT_SECRET", "cs") })
    Environment.SetEnvironmentVariable(key, value);

var (passed, failed) = (0, 0);
var temp = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "tmp", Guid.NewGuid().ToString("n"))).FullName;

// the environment: secrets leave it, .env's lines are read as Python reads them
Equal(Config.Secret, "s3cr3t", "the webhook secret");
Equal(Config.ClientSecret, "cs", "the OAuth secret");
foreach (var name in new[] { "WEBHOOK_SECRET", "CLIENT_SECRET", "KEY_SECRET", "GH_TOKEN", "GITHUB_TOKEN", "ANTHROPIC_API_KEY", "CLAUDE_API_KEY",
    "DEEPSEEK_API_KEY", "ZAI_API_KEY" })
    Check(Environment.GetEnvironmentVariable(name) is null, $"{name} must not reach the claude process");
Check(Config.Own.SetEquals(["o", "p"]), "OWN is trimmed and lower-case");
Check(Config.ParseEnv("# c\nA = \"x=y\" \n\nno equals\r\nB=\n").SequenceEqual([("A", "x=y"), ("B", "")]), ".env lines");
Equal(string.Join(",", Config.Defaults.PrVerdicts.Keys), "safe-to-merge,minor-changes,changes-needed", "best first");
Check(Config.Defaults.Providers["claude"].Key is null && Config.Defaults.Providers["glm"].Price!["glm-5.3"][2] == 4.4, "providers");

// per-repo context: the clone lives in the workspace, the base comes from GitHub
Config.Repos = new() { ["o/r"] = "main", ["o/other"] = "develop" };
Config.Workspace = Path.Combine(temp, "ws");
Equal(Config.Ctx("o/r", 7), new Ctx("o/r", 7, Path.Combine(temp, "ws", "repos", "o_r"), "main"), "ctx");
Equal(Config.Ctx("o/other", 7).Base, "develop", "ctx base");

foreach (var f in Fixture("unquoted.json"))
    Equal(Texts.Unquoted(S(f["text"])), S(f["out"]), "unquoted " + f["text"]);
foreach (var f in Fixture("questions.json"))
    Equal(Texts.Unasked(S(f["text"])), S(f["out"]), "questions: " + f["why"]);
foreach (var f in Fixture("format.json"))
{
    var values = f["args"]!.AsObject().Select(a => (a.Key, a.Value!.GetValueKind() == System.Text.Json.JsonValueKind.String ? S(a.Value) : (object)a.Value.GetValue<long>()));
    Equal(Py.Format(S(f["template"]), [.. values]), S(f["out"]), "format: " + f["why"]);
}
foreach (var f in Fixture("guide.json"))
    Equal(Steering.Guide(p => f["files"]![p] is { } t ? S(t) : ""), (S(f["file"]), S(f["text"])), "guide: " + f["why"]);
foreach (var f in Fixture("marker.json"))
{
    var m = Texts.Marker.Match(S(f["text"]));
    Equal(m.Success ? m.Groups[1].Value : null, (string?)f["status"], "marker: " + f["why"]);
    if (m.Success)
        Equal(Texts.Unmark(S(f["text"]), m), S(f["reply"]), "unmark: " + f["why"]);
}

// port.json: Python's own output, function by function
var calls = new Dictionary<string, Func<JsonArray, JsonNode?>>
{
    ["uuid5"] = a => Py.Uuid5(S(a[0])),
    ["approve"] = a => Texts.Approves(S(a[0])),
    ["mention"] = a => Texts.Mention(S(a[0])),
    ["named"] = a => Strings(Texts.Named("o/r", S(a[0]), [], [])),
    ["repo"] = a => Texts.Repo.IsMatch(S(a[0])),
    ["name"] = a => Steering.Name.IsMatch(S(a[0])),
    ["config_file"] = a => Texts.ConfigFile.IsMatch(S(a[0])),
    ["conflict"] = a => Texts.Conflict.IsMatch(S(a[0])),
    ["where"] = a => new JsonArray([.. Review.Where.Matches(S(a[0])).Select(m => Strings([m.Groups[1].Value, m.Groups[2].Value]))]),
    ["summary"] = a => Texts.Summary(S(a[0])),
    ["fold"] = a => Texts.Fold(S(a[0]), S(a[1])),
    ["splitlines"] = a => Strings(Py.SplitLines(S(a[0]))),
    ["dumps"] = a => Py.Dumps(a[0]),
};
var later = new HashSet<string> { "mac", "unseal" };   // phase 2: openssl
foreach (var f in Fixture("port.json").Where(f => !later.Contains(S(f["fn"]))))
    Equal(Py.Dumps(calls[S(f["fn"])](f["args"]!.AsArray())), Py.Dumps(f["out"]), $"{f["fn"]}: {f["why"]} {f["args"]!.ToJsonString()}");

// a PR comment addresses Rookery by @AGENT_USER, never in a quote or code; the rest is the note
Equal(Texts.Mention("@Rookery-Agent look hard at the migration"), "look hard at the migration", "mention");
foreach (var ask in new[] { "@rookery-agent review again\r\n", "@rookery-agent please re-review this PR, thanks!", "PTAL @rookery-agent", "@rookery-agent" })
    Equal(Texts.Mention(ask), "", "only asking: " + ask);
foreach (var text in new[] { "@rookery-agent-x look", "~~~\n@rookery-agent", "approve", "", null })
    Equal(Texts.Mention(text), null, "no mention: " + text);
Equal(Texts.Mention("> @rookery-agent old\n\n@rookery-agent new"), "new", "the quote is not in the note");

string[] mounted = ["o/back", "o/front"], repos = ["o/back", "o/shop", "o/front"];
Equal(string.Join(" ", Texts.Named("o/back", "Needs o/shop and https://github.com/o/shop-ui/pull/3, also o/ops#4 and O/Ops.\n"
    + "Not facebook/react#1, o/back, o/front, o/.rookery, shop, src/o/x or me@o/y.\n> o/quoted\n\n```\no/fenced\n```\n", mounted, repos)),
    "o/shop o/shop-ui o/ops", "named");
Equal(Texts.Named("o/back", "see github.com/O/SHOP.", mounted, repos).Single(), "o/shop", "spelled as REPOS spells it");

// task list: parsed and ticked by the orchestrator, the text undisturbed; every tick reduces the open count
foreach (var f in Fixture("tasks.json"))
{
    File.WriteAllText(Path.Combine(temp, "tasks.md"), S(f["text"]));
    var tasks = Texts.ReadTasks(temp);
    Equal(Py.Dumps(new JsonArray([.. tasks.Select(t => new JsonArray(t.Done, t.Text))])), Py.Dumps(f["tasks"]), "tasks: " + f["why"]);
    Texts.Tick(temp, tasks[(int)f["tick"]!].At);
    Equal(File.ReadAllText(Path.Combine(temp, "tasks.md")), S(f["ticked"]), "tick: " + f["why"]);
    foreach (var t in Texts.ReadTasks(temp).Where(t => !t.Done))
        Texts.Tick(temp, t.At);
    Check(Texts.ReadTasks(temp).All(t => t.Done), "all ticked");
}
Throws(() => Texts.ReadTasks(Path.Combine(temp, "none")), "tasks.md is missing", "no task list");

// workflow.json
foreach (var f in Fixture("workflow.json"))
{
    if (f["error"] is { } error)
    {
        Throws(() => Steering.Workflow(S(f["given"]), "x"), S(error), "workflow: " + f["why"]);
        continue;
    }
    var got = Steering.Workflow(S(f["given"]), "x").ToJson();
    got.Remove("with");   // cross-repo: the server's only
    Equal(Py.Dumps(got), Py.Dumps(f["expect"]), "workflow: " + f["why"]);
}
var owner = Steering.Workflow("""{"with": ["o/front"], "plan": {"agent": "p"}, "after": [{"agent": "a", "mode": "check"}]}""", "y");
var under = Steering.Workflow("""{"plan": {"skills": ["s"]}}""", "x", owner);
Check(under.With.Count == 0, "with: never the owner layer's");
Check(under.Slots["plan"] is { Agent: "p", Skills: ["s"] } && under.After is [{ Agent: "a", Mode: "check" }], "the owner's layer fills the rest");
Check(Steering.Workflow("""{"after": []}""", "x", owner).After.Count == 0, "a repo's own after replaces the owner's whole");
foreach (var bad in new[] { """["a/b", "a/b"]""", """["a/b", "a/c", "a/d", "a/e"]""", """["a"]""", "null", "[1]" })
    Throws(() => Steering.Workflow($$"""{"with": {{bad}}}""", "x"), "different repos", "with " + bad);

// frontmatter: an allowlist of top-level keys, however the YAML is laid out
foreach (var f in Fixture("frontmatter.json"))
{
    var path = Path.Combine(temp, "x.md");
    File.WriteAllText(path, S(f["text"]));
    OrderedDictionary<string, string> Read() => S(f["kind"]) == "agent" ? Steering.ParseAgent(path, "x") : Steering.Frontmatter(path, Config.Defaults.SkillKeys, "x");
    if (f["error"] is { } error)
        Throws(() => Read(), S(error) == "filename" ? "filename" : $"`{error}`", "frontmatter: " + f["why"]);
    else
        Equal(Py.Dumps(new JsonObject(Read().Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value)))), Py.Dumps(f["meta"]), "frontmatter: " + f["why"]);
}

// the built-in roles and the catalog pass the same allowlist a repo's do
var roles = Directory.GetFiles(Path.Combine(home, "agents"), "*.md").ToDictionary(p => Path.GetFileNameWithoutExtension(p), p => Steering.ParseAgent(p, p));
Check(roles.Keys.ToHashSet().SetEquals(["planmaker", "reviewer", "pr-reviewer", "scope-checker"]), "the roles");
Check(roles.Values.All(r => r["description"] != "" && r["model"] == "opus"), "roles think; tasks grind on sonnet");
Check(new[] { "reviewer", "pr-reviewer", "scope-checker" }.All(r => !roles[r]["tools"].Contains("Edit")), "reviewers report, never fix");
foreach (var skill in Directory.GetDirectories(Path.Combine(home, "skills")))
    Equal(Steering.Frontmatter(Path.Combine(skill, "SKILL.md"), Config.Defaults.SkillKeys, skill)["name"], Path.GetFileName(skill), "catalog");

// reviews: the model returns JSON, the orchestrator writes the markdown and holds the caps
var reviews = Json("review.json");
var wt = Directory.CreateDirectory(Path.Combine(temp, "wt")).FullName;
foreach (var (name, text) in reviews["files"]!.AsObject())
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(wt, name))!);
    File.WriteAllText(Path.Combine(wt, name), S(text));
}
foreach (var f in reviews["located"]!.AsArray())
    Equal(Review.Located(wt, S(f![0])), (bool)f[1]!, "located " + f[0]);
File.WriteAllText(Path.Combine(temp, "outside.txt"), "1\n");
try
{
    File.CreateSymbolicLink(Path.Combine(wt, "out.txt"), Path.Combine(temp, "outside.txt"));
    File.CreateSymbolicLink(Path.Combine(wt, "loop.txt"), Path.Combine(wt, "loop.txt"));
    File.CreateSymbolicLink(Path.Combine(wt, "in.txt"), "a.py");
    Check(!Review.Located(wt, "out.txt:1") && !Review.Located(wt, "loop.txt"), "a link out of the worktree, or to itself, is not followed");
    Check(Review.Located(wt, "in.txt:3") && !Review.Located(wt, "in.txt:4"), "a link inside it is");
}
catch (IOException e) when (OperatingSystem.IsWindows())
{
    Console.WriteLine("not run, Windows needs developer mode for links: " + e.Message);
}
foreach (var f in reviews["render"]!.AsArray())
{
    var verdicts = S(f!["verdicts"]) switch
    {
        "pr" => Config.Defaults.PrVerdicts,
        "review" => Config.Defaults.ReviewVerdicts,
        _ => Config.Defaults.CheckVerdicts,
    };
    string Render() => Review.Render(S(f["verdict"]), S(f["text"]), S(reviews["by"]), verdicts, S(f["level"]), (bool)f["wt"]! ? wt : null);
    if (f["error"] is { } error)
        Throws(() => Render(), S(error), "render: " + f["why"]);
    else
        Equal(Render(), S(f["expect"]), "render: " + f["why"]);
}

Directory.Delete(temp, true);
Console.WriteLine($"skipped until phase 2: port.json {string.Join(", ", later)}");
Console.WriteLine(failed == 0 ? $"ok, {passed} checks" : $"{failed} FAILED, {passed} passed");
return failed == 0 ? 0 : 1;

string S(JsonNode? n) => n!.GetValue<string>();
JsonNode Json(string name) => Py.Loads(File.ReadAllText(Path.Combine(home, "fixtures", name)))!;
IEnumerable<JsonNode> Fixture(string name) => Json(name).AsArray().Select(f => f!);
JsonArray Strings(IEnumerable<string> items) => [.. items.Select(i => JsonValue.Create(i))];

void Check(bool ok, string why)
{
    if (ok)
    {
        passed++;
        return;
    }
    failed++;
    Console.WriteLine("FAILED " + why);
}

void Equal<T>(T got, T want, string why) =>
    Check(EqualityComparer<T>.Default.Equals(got, want), $"{why}\n  got  {got}\n  want {want}");

void Throws(Action act, string message, string why)
{
    try
    {
        act();
        Check(false, why + ": no exception");
    }
    catch (RookeryException e)
    {
        Check(e.Message.Contains(message), $"{why}\n  got  {e.Message}\n  want {message}");
    }
}
