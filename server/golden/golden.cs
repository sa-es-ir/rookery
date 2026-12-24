// Golden runs: one server's dry-run forms on a sandbox repo with the fake claude (claude.cs), and what they
// left on GitHub, on the branch, in the run log and in every claude call, with ids and shas normalised.
//   dotnet run server/golden/golden.cs -- <out dir> <empty work dir> <owner/repo> -- server/Rookery/bin/Debug/net11.0/Rookery
// It opens real issues and draft PRs there, and closes them at the end. Compare two servers with
//   git diff --no-index server/golden/expected <out dir>
// expected/ was recorded from the Python server this one replaced, with the sandbox's main at bc3d9d5b6c1f:
// its CLAUDE.md, .rookery/ and files are part of the output, so record again if that branch moves.
// Set ROOKERY_HOME to the repo root.
#:property TargetFramework=net11.0
#:property PublishAot=false
#:property InvariantGlobalization=true
#:package Microsoft.Data.Sqlite@11.0.1
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

var split = Array.IndexOf(args, "--", 3);
if (split != 3 || args.Length < 5)
    throw new("usage: golden.cs -- <out dir> <empty work dir> <owner/repo> -- <server command...>");
var (outDir, work, repo, server) = (Path.GetFullPath(args[0]), Path.GetFullPath(args[1]), args[2], args[4..]);
if (Directory.Exists(work) && Directory.EnumerateFileSystemEntries(work).Any())
    throw new($"{work} is not empty: job ids and sessions must start from nothing");
var here = Path.GetDirectoryName((string)AppContext.GetData("EntryPointFilePath")!)!;
var utf8 = new UTF8Encoding(false);
var pretty = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
Directory.CreateDirectory(outDir);
var bin = Path.Combine(work, "bin");
Run("dotnet", ["publish", Path.Combine(here, "claude.cs"), "-o", bin]);

foreach (var (name, scenario) in JsonNode.Parse(File.ReadAllText(Path.Combine(here, "cassette.json")))!.AsObject())
{
    var issue = Run("gh", ["issue", "create", "-R", repo, "--title", (string)scenario!["title"]!, "--body-file", "-"], (string)scenario["body"]!)
        .Split('/')[^1];
    Console.WriteLine($"{name}: {repo}#{issue}");
    var (pr, branch) = ("", $"feature/issue-{issue}");
    var (callsOut, stepsOut) = (new StringBuilder(), new StringBuilder());
    var (k, lastJob) = (0, LastJob());
    foreach (var step in scenario["steps"]!.AsArray())
    {
        var fake = Directory.CreateDirectory(Path.Combine(work, "fake", $"{name}-{++k}")).FullName;
        File.WriteAllText(Path.Combine(fake, "replies.json"), step!["replies"]!.ToJsonString());
        if (step["pr"] is not null && pr == "")
            pr = PrOf(branch);
        var say = (string?)step["say"];
        Console.WriteLine($"  {k}. {say ?? "(labelled)"}");
        var log = Run(server[0], [.. server[1..], repo, step["pr"] is null ? issue : pr, .. say is null ? Array.Empty<string>() : [say]], null, new()
        {
            ["WORKSPACE"] = Path.Combine(work, "ws"), ["CLAUDE_CONFIG_DIR"] = Path.Combine(work, "claude-home"), ["FAKE_CLAUDE"] = fake,
            ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"), ["REPOS_ONLY"] = repo, ["OWN"] = repo.Split('/')[0],
            ["PROVIDER"] = "claude", ["PUBLIC_URL"] = "https://golden.example", ["BUG_REPO"] = "", ["RUN_CAP"] = "100", ["MEMORY"] = "1",
        });
        File.WriteAllText(Path.Combine(fake, "server.log"), log, utf8);
        var used = File.Exists(Path.Combine(fake, "used")) ? int.Parse(File.ReadAllText(Path.Combine(fake, "used"))) : 0;
        if (used != step["replies"]!.AsArray().Count)
            throw new($"{name} step {k} used {used} of {step["replies"]!.AsArray().Count} replies:\n{log}");
        var head = $"######## {k}. {say ?? "(labelled)"}: {step["why"]}\n\n";
        callsOut.Append(head);
        var calls = Path.Combine(fake, "calls.jsonl");
        foreach (var line in File.Exists(calls) ? File.ReadAllLines(calls) : [])
        {
            var c = JsonNode.Parse(line)!;
            callsOut.Append("==== claude\n");
            foreach (var a in c["argv"]!.AsArray())
                callsOut.Append($"arg: {a}\n");
            callsOut.Append($"cwd: {c["cwd"]}\nsecrets in env: {c["secrets"]!.ToJsonString()}\n");
            foreach (var f in c["plugin"]?.AsArray() ?? [])
                callsOut.Append($"plugin: {f}\n");
            callsOut.Append($"---- prompt\n{c["prompt"]}\n\n");
        }
        stepsOut.Append(head).Append(Jobs(ref lastJob)).Append('\n');
        stepsOut.Append("labels: " + string.Join(", ", JsonNode.Parse(Run("gh", ["issue", "view", issue, "-R", repo, "--json", "labels"]))!["labels"]!
            .AsArray().Select(l => (string)l!["name"]!).Order(StringComparer.Ordinal)) + "\n\n");
    }
    if (pr == "")
        pr = PrOf(branch);
    var github = new StringBuilder("######## issue comments\n\n");
    foreach (var c in Json("issue", issue, "comments")["comments"]!.AsArray())
        github.Append($"==== {c!["author"]!["login"]}\n{c["body"]}\n\n");
    var p = Json("pr", pr, "title,body,comments,reviews,isDraft,baseRefName,headRefName,state,commits");
    github.Append($"######## pull request\n\ntitle: {p["title"]}\ndraft: {p["isDraft"]}\n{p["headRefName"]} -> {p["baseRefName"]}\n");
    foreach (var c in p["commits"]!.AsArray())
        github.Append($"commit: {c!["messageHeadline"]}{(c["messageBody"] is JsonNode b && (string)b! != "" ? " / " + b : "")}\n");
    github.Append($"---- body\n{p["body"]}\n\n");
    foreach (var c in p["comments"]!.AsArray())
        github.Append($"==== comment, {c!["author"]!["login"]}\n{c["body"]}\n\n");
    foreach (var c in p["reviews"]!.AsArray())
        github.Append($"==== review, {c!["author"]!["login"]}, {c["state"]}\n{c["body"]}\n\n");
    github.Append("######## diff\n\n" + Run("gh", ["pr", "diff", pr, "-R", repo]) + "\n");

    foreach (var (part, text) in new[] { ("github", github), ("steps", stepsOut), ("calls", callsOut) })
        File.WriteAllText(Path.Combine(outDir, $"{name}-{part}.txt"), Normal(text.ToString(), issue, pr), utf8);
    Run("gh", ["pr", "close", pr, "-R", repo]);
    Run("gh", ["issue", "close", issue, "-R", repo]);
}
File.WriteAllText(Path.Combine(outDir, "memory.md"),
    File.ReadAllText(Path.Combine(work, "ws", "memory", repo.Replace('/', '_') + ".md")).Replace("\r\n", "\n"), utf8);
Console.WriteLine($"written to {outDir}");

string PrOf(string branch) => Run("gh", ["pr", "view", branch, "-R", repo, "--json", "number", "-q", ".number"]);
JsonNode Json(string kind, string n, string fields) => JsonNode.Parse(Run("gh", [kind, "view", n, "-R", repo, "--json", fields]))!;

SqliteConnection? Open()
{
    var path = Path.Combine(work, "ws", "rookery.db");
    if (!File.Exists(path))
        return null;
    var con = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
    con.Open();
    return con;
}

long LastJob()
{
    using var con = Open();
    if (con is null)
        return 0;
    using var q = con.CreateCommand();
    q.CommandText = "SELECT COALESCE(MAX(id), 0) FROM jobs";
    return (long)q.ExecuteScalar()!;
}

// the run log's new rows, without times and without what names the language (type, trace, frame)
string Jobs(ref long after)
{
    var text = new StringBuilder();
    using var con = Open()!;
    using var q = con.CreateCommand();
    q.CommandText = "SELECT j.id, j.act, j.title, j.status, s.what, s.detail, j.ended IS NULL FROM jobs j LEFT JOIN steps s ON s.job = j.id "
        + "WHERE j.id > $after ORDER BY j.id, s.rowid";
    q.Parameters.AddWithValue("$after", after);
    using var r = q.ExecuteReader();
    while (r.Read())
    {
        if (r.GetInt64(0) != after)
            text.Append($"==== job {after = r.GetInt64(0)}: {r.GetString(1)}, {r.GetString(3)}{(r.GetBoolean(6) ? ", never ended" : "")}, title {(r.IsDBNull(2) ? "none" : r.GetString(2))}\n");
        if (r.IsDBNull(4))
            continue;
        var d = JsonNode.Parse(r.GetString(5))!.AsObject();
        foreach (var key in new[] { "type", "trace", "frame" })
            d.Remove(key);
        text.Append($"{r.GetString(4)} {d.ToJsonString(pretty)}\n");
    }
    return text.ToString();
}

// what differs between two runs of the same server, and nothing else
string Normal(string s, string issue, string pr)
{
    s = s.Replace("\r\n", "\n");
    var root = Path.GetFullPath(Path.Combine(work, "ws"));
    foreach (var form in new[] { root.Replace("\\", "\\\\"), root, root.Replace('\\', '/') })
        s = s.Replace(form, "<ws>", StringComparison.OrdinalIgnoreCase);
    s = Regex.Replace(s, @"<ws>[^\s""`,]*", m => m.Value.Replace("\\\\", "/").Replace('\\', '/'));
    s = Regex.Replace(s, @"(cwd: ).*[\\/]tmp\w+", "$1<tmp>");
    foreach (var (n, to) in new[] { (issue, "<n>"), (pr, "<pr>") })
        s = Regex.Replace(s, $@"((?:#|issue-|plans-|agent-plans/|pr-|pull/|issues/|pull request #)){n}\b", "$1" + to);
    s = Regex.Replace(s, @"\b[0-9a-f]{40}\b", "<sha>");
    s = Regex.Replace(s, @"(""sha"": ""|reviewed at `)[0-9a-f]{7,12}\b(?="",?\n|`)", "$1<short>");
    var ids = new Dictionary<string, string>();
    return Regex.Replace(s, @"\b[0-9a-f]{8}-[0-9a-f]{4}-5[0-9a-f]{3}-[0-9a-f]{4}-[0-9a-f]{12}\b",
        m => ids.TryGetValue(m.Value, out var id) ? id : ids[m.Value] = $"<session-{ids.Count + 1}>");
}

string Run(string file, string[] argv, string? input = null, Dictionary<string, string>? env = null)
{
    var info = new ProcessStartInfo(file) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8 };
    foreach (var a in argv)
        info.ArgumentList.Add(a);
    foreach (var (key, value) in env ?? [])
        info.Environment[key] = value;
    using var p = Process.Start(info)!;
    var (o, e) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
    p.StandardInput.Write(input ?? "");
    p.StandardInput.Close();
    p.WaitForExit();
    if (p.ExitCode != 0)
        throw new($"{file} {argv[0]} failed ({p.ExitCode}): {e.Result}{o.Result}");
    return env is null ? o.Result.Trim() : e.Result + o.Result;
}
