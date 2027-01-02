using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>What Rookery learnt about a repo, one file per repo on this box. We write it, from a checked reply; the model
/// never does.</summary>
public static partial class Notes
{
    private static readonly string Prompt = Config.Prompt("remember.md");
    private static readonly string Rewrite = Config.Prompt("rewrite.md");

    [GeneratedRegex("<notes>(.*?)</notes>", RegexOptions.Singleline)]
    private static partial Regex Tags { get; }

    /// <summary>One job's claude calls, read back from their transcripts, small enough for haiku: each tool call (the tool
    /// and its path, command or pattern), the first lines of each failed one, each session's last reply. Never file
    /// contents or successful output: they are big, and they are where injected text would come from.</summary>
    public static string Digest(long job)
    {
        List<JsonNode> calls;
        string repo;
        using (var con = Db.Open())
        {
            repo = con.Rows("SELECT repo FROM jobs WHERE id = $1", job) is [[string of]] ? of : "";
            calls = [.. con.Rows("SELECT detail FROM steps WHERE job = $1 AND what = 'claude' ORDER BY rowid", job)
                .Select(r => Py.Loads((string)r[0]!)!)];
        }
        var said = new List<string>();
        foreach (var call in calls)
        {
            var harness = (string?)call["harness"];
            var text = (string?)call["sid"] is not { } sid ? "" : harness switch
            {
                "copilot" => Session(Config.CopilotHome(repo), "session-state", sid, "events.jsonl"),
                "opencode" => Session(Config.OpenCodeHome(repo), "sessions", $"{sid}.jsonl"),
                _ => Transcript(sid),
            };
            if (text == "")
            {
                Shell.Log($"job {job}: no transcript for claude {call["key"]} — skipped");
                continue;
            }
            List<string> lines = [$"## {call["key"]} (STATUS: {call["status"]})"];
            var reply = "";
            void Used(string? tool, JsonNode? input) =>
                lines.Add(Py.Head($"- {tool}: {string.Join(' ', Py.Split(What(input as JsonObject ?? [])))}", 200));
            void Failed(string body) => lines.AddRange(Py.SplitLines(body).Take(5).Select(l => Py.Head($"    ! {l}", 200)));
            foreach (var entry in Py.SplitLines(text).Select(Copilot.Parse).OfType<JsonObject>())
            {
                if (harness == "opencode")
                {
                    var part = entry["part"] as JsonObject ?? [];
                    var state = part["state"] as JsonObject ?? [];
                    if (Str(part["text"]) is { Length: > 0 } last)
                        reply = last;
                    if (Str(part["tool"]) is not { } tool)
                        continue;
                    Used(tool, state["input"]);
                    if (Str(state["status"]) == "error")
                        Failed(Str(state["error"]) ?? "");
                    else if ((state["metadata"]?["metadata"]?["exit"]?.GetValue<int>() ?? 0) != 0)   // a failed command is a success there
                        Failed(Str(state["output"]) ?? "");
                    continue;
                }
                if (harness == "copilot")
                {
                    var data = entry["data"] as JsonObject ?? [];
                    var result = Str(data["result"]?["content"]) ?? "";
                    switch (Str(entry["type"]))
                    {
                        case "tool.execution_start":
                            Used(Str(data["toolName"]), data["arguments"]);
                            break;
                        case "tool.execution_complete" when !(data["success"]?.GetValue<bool>() ?? true):
                            Failed(Str(data["error"]?["message"]) ?? result);
                            break;
                        case "tool.execution_complete" when (data["shellExecution"]?["exitCode"]?.GetValue<int>() ?? 0) != 0:   // a failed command is a success there
                            Failed(result);
                            break;
                        case "assistant.message" when Str(data["content"]) is { Length: > 0 } last:
                            reply = last;
                            break;
                    }
                    continue;
                }
                var content = (entry["message"] as JsonObject)?["content"] as JsonArray ?? [];
                foreach (var x in content.OfType<JsonObject>())
                {
                    switch (Str(x["type"]))
                    {
                        case "tool_use":
                            Used(Str(x["name"]), x["input"]);
                            break;
                        case "tool_result" when x["is_error"] is JsonValue v && v.GetValueKind() == JsonValueKind.True:
                            Failed(x["content"] is JsonArray parts ? string.Join("\n", parts.OfType<JsonObject>().Select(p => Str(p["text"])))
                                : x["content"]?.ToString() ?? "");
                            break;
                        case "text" when Str(entry["type"]) == "assistant":
                            reply = Str(x["text"]) ?? "";
                            break;
                    }
                }
            }
            said.Add(string.Join("\n", lines.Append($"Reply:\n{Py.Head(reply, 3000)}")));
        }
        var digest = string.Join("\n\n", said);
        // ponytail: keeps the tail, where a failure is; a per-call budget if long jobs lose their start
        return Py.Len(digest) <= Config.DigestCap ? digest : "(earlier calls cut)\n\n" + Py.Tail(digest, Config.DigestCap);
    }

    /// <summary>The `memory` job: folds one finished job's digest into its repo's notes. A side channel: a failure is logged
    /// in its own run, never commented on the issue or labelled.</summary>
    public static void Remember(JobSpec job)
    {
        var c = Config.Ctx(job.Repo, job.N);
        var digest = Digest(job.Job);
        if (digest == "")   // no claude call to learn from (a skipped review), or no transcript
        {
            Shell.Log($"{c.Repo} job {job.Job}: nothing to remember");
            return;
        }
        Db.Begin(c, "memory");
        try
        {
            var file = Config.MemoryFile(c.Repo);
            var notes = Steering.InTemp(tmp => Ask(c, File.Exists(file) ? Py.ReadText(file) : "", digest, tmp));   // its cwd: nothing to read or edit
            if (notes is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var half = Path.ChangeExtension(file, ".tmp");   // a portal read never sees half a file
                Py.WriteText(half, notes);
                File.Move(half, file, true);
                Db.Step(c.Repo, "remembered", ("chars", Py.Len(notes)),
                    ("sha", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(notes)))[..12]), ("source", job.Job));
            }
            Db.Finish(c.Repo, "ok");
        }
        catch (Exception e)
        {
            Shell.Log($"{c.Repo} memory FAILED: {e.Message}");
            var by = Shell.Active.GetValueOrDefault(c.Repo)?.Cancel;
            Db.Step(c.Repo, "error", ("message", Py.Tail(by is null ? e.Message : Shell.Cancelled(by).Message, 2000)));
            Db.Finish(c.Repo, by is null ? "failed" : "cancelled");
        }
    }

    // the new notes; null when there is nothing new
    private static string? Ask(Ctx c, string old, string digest, string cwd)
    {
        var cap = Config.Defaults.MemoryCap;
        (string, string) Call(string prompt, string key) =>
            Claude.Run(c, prompt, key: key, step: Config.Defaults.MemorySlot, perJob: true, wt: cwd);
        var (status, reply) = Call(Py.Format(Prompt, ("repo", c.Repo), ("cap", cap), ("notes", old), ("digest", digest)), "memory");
        if (status == "memory-unchanged")
            return null;
        if (status != "memory-updated")
            throw new RookeryException($"the memory call replied `STATUS: {status}`; it replies memory-updated or memory-unchanged");
        string Tagged(string text, string what) => Tags.Match(text) is { Success: true } m ? Py.Strip(m.Groups[1].Value)
            : throw new RookeryException($"the memory {what} has no <notes>…</notes>; the old notes stay");
        var notes = Tagged(reply, "reply");
        for (var i = 0; i < Config.Defaults.MemoryRewrites && Py.Len(notes) > cap; i++)
        {
            (status, reply) = Call(Py.Format(Rewrite, ("repo", c.Repo), ("cap", cap), ("n", Py.Len(notes)), ("notes", notes)), "memory-rewrite");
            if (status != "memory-updated")
                throw new RookeryException($"the memory rewrite replied `STATUS: {status}`; it replies memory-updated");
            notes = Tagged(reply, "rewrite");
        }
        if (Py.Len(notes) <= cap)
            return notes;
        // still too long: the job must not fail on length
        Shell.Log($"{c.Repo}: the rewritten notes are {Py.Len(notes):N0} characters; truncated to {cap:N0}");
        notes = Py.Head(notes, cap);
        return notes.LastIndexOf('\n') is >= 0 and var at ? notes[..at] : notes;   // never half a bullet
    }

    private static string Transcript(string sid)
    {
        var projects = Path.Combine(Config.ClaudeHome, "projects");
        if (Config.RunAs != "")   // the CLI makes each project dir 0700 and transcript 0600: found and read as RUN_AS
        {
            return Shell.Sh(["sudo", "-n", "-u", Config.RunAs, "find", projects, "-mindepth", "2", "-maxdepth", "2", "-name", $"{sid}.jsonl",
                "-exec", "cat", "{}", ";", "-quit"], check: false);
        }
        var found = Directory.Exists(projects) ? Directory.GetDirectories(projects).Select(d => Path.Combine(d, $"{sid}.jsonl"))
            .Where(File.Exists).Order(StringComparer.Ordinal).FirstOrDefault() : null;
        return found is null ? "" : Encoding.UTF8.GetString(File.ReadAllBytes(found));
    }

    // another harness's log of the same session
    private static string Session(params string[] path)
    {
        var file = Path.Combine(path);
        if (Config.RunAs != "")
            return Shell.Sh(["sudo", "-n", "-u", Config.RunAs, "cat", file], check: false);
        return File.Exists(file) ? Encoding.UTF8.GetString(File.ReadAllBytes(file)) : "";
    }

    private static string What(JsonObject input) =>
        new[] { "file_path", "path", "command", "pattern", "url" }.Select(k => Str(input[k])).FirstOrDefault(s => s is not null) ?? Py.Dumps(input);

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
}
