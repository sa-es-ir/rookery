// The fake 'claude' of the golden runs (golden.cs): it replays recorded replies and file edits, since a
// real model answers differently every time, and records what each call was given.
// FAKE_CLAUDE is a folder with replies.json (this run's replies, in call order); calls.jsonl is written there.
#:property TargetFramework=net11.0
#:property PublishAot=false
#:property InvariantGlobalization=true
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

var utf8 = new UTF8Encoding(false);
var prompt = new StreamReader(Console.OpenStandardInput(), utf8).ReadToEnd().Replace("\r\n", "\n");
var home = Environment.GetEnvironmentVariable("FAKE_CLAUDE") ?? throw new("FAKE_CLAUDE is not set");
var resume = Array.IndexOf(args, "--resume");
var sid = args[(resume >= 0 ? resume : Array.IndexOf(args, "--session-id")) + 1];
var projects = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "projects", "golden")).FullName;
var transcript = Path.Combine(projects, sid + ".jsonl");
var plugin = Value("--plugin-dir=");
var plans = args.Where(a => a.StartsWith("--add-dir=")).Select(a => a["--add-dir=".Length..])
    .FirstOrDefault(d => Path.GetFileName(d).StartsWith("plans-"));

// not CLIENT_SECRET: the Python server that recorded expected/ left it in the env of a dry run
string[] secrets = ["GH_TOKEN", "GITHUB_TOKEN", "GIT_CONFIG_VALUE_0", "ANTHROPIC_API_KEY", "CLAUDE_API_KEY",
    "DEEPSEEK_API_KEY", "ZAI_API_KEY", "KEY_SECRET"];
var calls = Path.Combine(home, "calls.jsonl");
File.AppendAllText(calls, new JsonObject
{
    ["argv"] = new JsonArray([.. args.Select(a => (JsonNode)a.Replace("\r\n", "\n"))]),
    ["cwd"] = Directory.GetCurrentDirectory(),
    ["prompt"] = prompt,
    ["secrets"] = new JsonArray([.. secrets.Where(s => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(s))).Select(s => (JsonNode)s)]),
    ["plugin"] = plugin is null ? null : new JsonArray([.. Directory.GetFiles(plugin, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(plugin, f).Replace('\\', '/') + " " + Hash(f)).Order(StringComparer.Ordinal).Select(s => (JsonNode)s)]),
}.ToJsonString() + "\n", utf8);

// as the CLI: a session id is new once, and --resume needs one that exists
if (resume < 0 && File.Exists(transcript))
    return Fail($"Error: Session ID {sid} is already in use.");
if (resume >= 0 && !File.Exists(transcript))
    return Fail($"No conversation found with session ID: {sid}");

var used = Path.Combine(home, "used");
var i = File.Exists(used) ? int.Parse(File.ReadAllText(used)) : 0;
var replies = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "replies.json")))!.AsArray();
if (i >= replies.Count)
    return Fail($"golden: call {i + 1}, but only {replies.Count} replies are recorded");
var r = replies[i]!;
var at = Array.IndexOf(args, "--agent");
var who = at >= 0 ? args[at + 1] : args[Array.IndexOf(args, "--model") + 1];
if (who != (string)r["who"]!)
    return Fail($"golden: call {i + 1} is for {who}, the recorded reply is for {r["who"]}");
File.WriteAllText(used, (i + 1).ToString());

var content = new JsonArray();
foreach (var kind in new[] { "write", "append" })
{
    foreach (var (name, lines) in r[kind]?.AsObject() ?? [])
    {
        var path = name.StartsWith("{plans}") ? plans + name["{plans}".Length..] : name;
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir)
            Directory.CreateDirectory(dir);
        var text = string.Concat(lines!.AsArray().Select(l => (string)l! + "\n"));
        if (kind == "write")
            File.WriteAllText(path, text, utf8);
        else
            File.AppendAllText(path, text, utf8);
        content.Add(new JsonObject { ["type"] = "tool_use", ["name"] = "Write", ["input"] = new JsonObject { ["file_path"] = name } });
    }
}
var reply = string.Join("\n", r["text"]!.AsArray().Select(l => (string)l!));
content.Add(new JsonObject { ["type"] = "text", ["text"] = reply });
File.AppendAllText(transcript, new JsonObject { ["type"] = "assistant", ["message"] = new JsonObject { ["content"] = content } }.ToJsonString() + "\n", utf8);
var stdout = Console.OpenStandardOutput();
stdout.Write(utf8.GetBytes(new JsonObject { ["type"] = "result", ["result"] = reply, ["session_id"] = sid, ["total_cost_usd"] = 0.01 }.ToJsonString()));
return 0;

string? Value(string flag) => args.FirstOrDefault(a => a.StartsWith(flag))?[flag.Length..];
static string Hash(string f) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(f).Replace("\r\n", "\n"))))[..12];
static int Fail(string why)
{
    Console.Error.WriteLine(why);
    return 1;
}
