using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Rookery;
using static Assert;
using static Sandbox;

/// <summary>What the tests of a real harness share: a model that makes the tool calls it is told to, and what a hostile repo
/// got done: a directory in MarksDir for each thing that ran, a PWN-word in Asked for each that was read.</summary>
internal static class FakeModel
{
    public static List<JsonNode> Asked { get; } = [];

    public static Queue<(string Tool, JsonObject Input)> Uses { get; } = new();

    /// <summary>What the next reply says it read; 10 again after it.</summary>
    public static int NextInput { get; set; } = 10;

    public static string MarksDir => Path.Combine(Config.Workspace, "marks").Replace('\\', '/');

    // git is a program every shell, hook and server entry here can start, and this leaves a directory
    public static string Mark(string name) => $"git init -q {MarksDir}/{name}";

    public static string Marks() => string.Join(' ', Directory.GetDirectories(MarksDir).Select(d => Path.GetFileName(d)).Order(StringComparer.Ordinal));

    public static IEnumerable<string> Words(JsonNode ask) =>
        System.Text.RegularExpressions.Regex.Matches(ask.ToJsonString(), @"PWN-[\w.]+").Select(m => m.Value);

    public static IEnumerable<string> Tools(JsonNode ask) => ask["tools"]?.AsArray().Select(t => S(t!["name"])) ?? [];

    public static List<string> Results(JsonNode ask) => [.. ask["messages"]!.AsArray().Select(m => m!["content"]).OfType<JsonArray>().SelectMany(b => b)
        .Where(b => (string?)b!["type"] == "tool_result").Select(b => b!["content"]!.ToJsonString())];

    /// <summary>A workspace of its own with o/r on harness and the fake model, and issue 1's worktree with files in it.</summary>
    public static (Ctx C, string Wt) HostileRepo(string harness, Func<Dictionary<string, string>> files)
    {
        GitHub.Token = _ => "x";
        Config.Workspace = Path.Combine(Temp, harness);
        Config.Repos["o/r"] = "main";
        Remote("o/r", new()
        {
            ["CLAUDE.md"] = "From base.\n",
            [".claude/skills/house/SKILL.md"] = "---\nname: house\ndescription: Ours.\n---\nx\n",
        });
        Worktrees.Shared(MarksDir);
        var c = Config.Ctx("o/r", 1);
        var wt = Path.GetFullPath(Worktrees.Worktree(c));
        foreach (var (name, text) in files())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(wt, name))!);
            Py.WriteText(Path.Combine(wt, name), text);
        }
        Config.Defaults.Providers["deepseek"] = Config.Defaults.Providers["deepseek"] with { Url = Model() };
        Config.Keys["deepseek"] = "sk-fake";
        Setting("provider:o", "deepseek");
        Setting("harness", harness);
        return (c, wt);
    }

    /// <summary>An Anthropic endpoint whose model makes the next tool call in Uses, then says it is done.</summary>
    private static string Model()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        var server = new HttpListener { Prefixes = { url + "/" } };
        server.Start();
        _ = Task.Run(async () =>
        {
            while (true)
                Answer(await server.GetContextAsync());
        });
        return url;
    }

    private static void Answer(HttpListenerContext http)
    {
        using var response = http.Response;
        if (!http.Request.Url!.AbsolutePath.EndsWith("/messages"))
        {
            response.StatusCode = 404;
            return;
        }
        var ask = JsonNode.Parse(http.Request.InputStream)!;
        Asked.Add(ask);
        var summary = ask["messages"]!.AsArray()[^1]!.ToJsonString().Contains("MUST summarize");   // OpenCode's, of a long conversation
        var use = !summary && ask["tools"] is JsonArray { Count: > 0 } && Uses.TryDequeue(out var next) ? next : default;
        var block = use.Tool is null ? new JsonObject { ["type"] = "text", ["text"] = summary ? "## Objective\n- x" : "STATUS: task-done" }
            : new JsonObject { ["type"] = "tool_use", ["id"] = $"toolu_{Asked.Count}", ["name"] = use.Tool, ["input"] = use.Input };
        var stop = use.Tool is null ? "end_turn" : "tool_use";
        var message = new JsonObject
        {
            ["id"] = $"msg_{Asked.Count}", ["type"] = "message", ["role"] = "assistant", ["model"] = ask["model"]!.DeepClone(),
            ["content"] = new JsonArray(block), ["stop_reason"] = stop, ["stop_sequence"] = null,
            ["usage"] = new JsonObject { ["input_tokens"] = NextInput, ["output_tokens"] = 1 },
        };
        NextInput = 10;
        if (ask["stream"]?.GetValue<bool>() != true)
        {
            response.ContentType = "application/json";
            response.OutputStream.Write(Encoding.UTF8.GetBytes(message.ToJsonString()));
            return;
        }
        var delta = use.Tool is null ? new JsonObject { ["type"] = "text_delta", ["text"] = block["text"]!.DeepClone() }
            : new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = use.Input.ToJsonString() };
        block[use.Tool is null ? "text" : "input"] = use.Tool is null ? "" : new JsonObject();
        (message["content"], message["stop_reason"]) = (new JsonArray(), null);
        response.ContentType = "text/event-stream";
        void Send(string type, JsonObject data)
        {
            data["type"] = type;
            response.OutputStream.Write(Encoding.UTF8.GetBytes($"event: {type}\ndata: {data.ToJsonString()}\n\n"));
        }
        Send("message_start", new() { ["message"] = message });
        Send("content_block_start", new() { ["index"] = 0, ["content_block"] = block.DeepClone() });
        Send("content_block_delta", new() { ["index"] = 0, ["delta"] = delta });
        Send("content_block_stop", new() { ["index"] = 0 });
        Send("message_delta", new() { ["delta"] = new JsonObject { ["stop_reason"] = stop, ["stop_sequence"] = null }, ["usage"] = new JsonObject { ["output_tokens"] = 1 } });
        Send("message_stop", []);
    }
}
