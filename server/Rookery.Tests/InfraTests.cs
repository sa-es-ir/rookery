using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Rookery;
using static Assert;

/// <summary>Child processes and cancel, the App's tokens, rookery.db and its caps, providers and owners' keys.</summary>
internal static class InfraTests
{
    public static void Run()
    {
        Config.Workspace = Path.Combine(Temp, "infra");
        Config.Paused = Path.Combine(Temp, "PAUSED");
        Processes();
        Cancelling();
        Tokens();
        Http();
        Permissions();
        Phases();
        CostsAndProviders();
        ProviderPerOwner();
        OwnersKeys();
        Caps();
        RunLog();
    }

    private static void Processes()
    {
        Equal(Shell.Sh(Child.Args("cat")), "", "never the parent's stdin: `claude -p` reads it even with the prompt in argv");
        var big = string.Concat(Enumerable.Repeat("é🤖 line\n", 100_000));   // past any pipe's buffer, both ways at once
        Equal(Shell.Sh(Child.Args("cat"), input: big), big.TrimEnd(), "input and output are UTF-8, and never deadlock");
        Equal(Shell.Sh(Child.Args("cwd"), input: big).ToLowerInvariant(), Environment.CurrentDirectory.ToLowerInvariant(), "a child that ignores its input is no error");
        Equal(Path.GetFileName(Shell.Sh(Child.Args("cwd"), cwd: Temp)), Path.GetFileName(Temp), "cwd");
        Equal(Shell.Sh(Child.Args("bytes", Convert.ToHexString("\ufeffa\r\nb\rc\x1c\n"u8))), "\ufeffa\nb\nc", "line ends and strip() as Python's, a BOM kept");
        Throws(() => Shell.Sh(Child.Args("bytes", "61FF")), "is not valid UTF-8", "never a replacement character");
        Equal(Shell.Sh(Child.Args("env", "K"), env: new Dictionary<string, string> { ["K"] = "v" }), "v", "env");
        Equal(Shell.Sh(Child.Args("env", "WEBHOOK_SECRET")), "unset", "a popped secret reaches no child");
        Check(Environment.GetEnvironmentVariable("K") is null, "env is one call's");
        Equal(Shell.Sh(Child.Args("cat"), input: "\\ \" ' $x %PATH%"), "\\ \" ' $x %PATH%", "no shell");
        Equal(Shell.Sh(Child.Args("fail", "0", "a \"b\" c\\", "")), "a \"b\" c\\", "argv is quoted");
        Throws(() => Shell.Sh(Child.Args("fail", "3", "out", " err\n")), "failed (3): err", "stderr says why");
        Throws(() => Shell.Sh(Child.Args("fail", "3", "out", "")), "failed (3): out", "or stdout");
        Equal(Shell.Sh(Child.Args("fail", "3", "out", "err"), check: false), "out", "check: false");
    }

    // On Linux, ROOKERY_TEST_RUN_AS=<user> runs it as in production: through sudo, as that user (DEPLOY.md §5b).
    private static void Cancelling()
    {
        var runAs = Environment.GetEnvironmentVariable("ROOKERY_TEST_RUN_AS") ?? "";
        Config.RunAs = runAs;
        var c = new Ctx("o/r", 6, ".", "main");
        Db.Begin(c, "implement");
        var job = Shell.Active["o/r"];
        var pids = Path.Combine(Directory.CreateDirectory(Path.Combine(Temp, "pids")).FullName, "tool");
        File.WriteAllText(pids, "");
        if (runAs != "" && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(pids, (UnixFileMode)0b110_110_110);
        string[] claude = Child.Args("tree", pids);
        Exception? ended = null;
        var worker = new Thread(() =>
        {
            try
            {
                Shell.Sh(runAs == "" ? claude : ["sudo", "-n", "-u", runAs, "--", .. claude], track: "o/r");
            }
            catch (Exception e)
            {
                ended = e;
            }
        });
        var clock = Stopwatch.StartNew();
        worker.Start();
        string Pid()   // shared: the child may be writing it now
        {
            using var reader = new StreamReader(new FileStream(pids, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return reader.ReadToEnd();
        }
        while (Pid() == "" && clock.Elapsed.TotalSeconds < 20)
            Thread.Sleep(20);
        var tool = int.Parse(Pid());
        Check(Alive(tool) && job.Proc is not null, "claude and its tool run");
        Check(!Shell.Cancel("o/r", job.Id + 1, "bob") && !Shell.Cancel("o/x", job.Id, "bob"), "another job is not running");
        Check(Shell.Cancel("o/r", job.Id, "bob"), "cancelled");
        Check(worker.Join(10_000) && clock.Elapsed.TotalSeconds < 30, "the running process was killed, not waited out");
        Check(ended is RookeryException, $"a killed call fails: {ended}");
        for (var i = 0; i < 100 && Alive(tool); i++)
            Thread.Sleep(20);
        Check(!Alive(tool), "its tool subprocesses died with it");
        Check(job.Proc is null, "nothing in flight");
        Throws(() => Shell.Sh(Child.Args("cat"), track: "o/r"), "Cancelled from the Rookery UI by @bob.", "a cancelled job starts no process");
        Throws(() => Db.CheckCaps("o/r"), "Cancelled from the Rookery UI by @bob.", "nor another claude call");
        Equal(Shell.Sh(Child.Args("cat"), input: "x"), "x", "an untracked call still runs: the comment about it");
        Db.Finish("o/r", "cancelled");
        Config.RunAs = "";
    }

    private static bool Alive(int pid)
    {
        if (OperatingSystem.IsLinux())   // a zombie nobody reaped is dead
            return File.Exists($"/proc/{pid}/stat") && !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ");
        if (!Process.TryGetProcessById(pid, out var p))
            return false;
        using (p)
            return !p.HasExited;
    }

    private static void Tokens()
    {
        var (pem, pub, signature) = (Path.Combine(Temp, "app.pem"), Path.Combine(Temp, "pub.pem"), Path.Combine(Temp, "sig"));
        Shell.Sh(["openssl", "genrsa", "-traditional", "-out", pem, "2048"]);
        Shell.Sh(["openssl", "rsa", "-in", pem, "-pubout", "-out", pub]);
        (Config.AppId, Config.AppKey) = ("4999655", pem);
        var parts = GitHub.Jwt().Split('.');
        byte[] Bytes(string s) => System.Buffers.Text.Base64Url.DecodeFromChars(s);
        Equal(Encoding.UTF8.GetString(Bytes(parts[0])), """{"alg":"RS256","typ":"JWT"}""", "the JWT's header");
        var claims = Py.Loads(Encoding.UTF8.GetString(Bytes(parts[1])))!;
        Check(S(claims["iss"]) == "4999655" && (long)claims["exp"]! - (long)claims["iat"]! <= 600, "claims " + claims);
        File.WriteAllBytes(signature, Bytes(parts[2]));
        Equal(Shell.Sh(["openssl", "dgst", "-sha256", "-verify", pub, "-signature", signature], input: $"{parts[0]}.{parts[1]}"), "Verified OK", "signed by the App's key");

        // minted once, reused, re-minted near expiry
        var (api, calls) = (GitHub.Api, new List<string>());
        GitHub.Api = (method, path, bearer, data) =>
        {
            calls.Add($"{method} {path}");
            Check(bearer.Count(ch => ch == '.') == 2, "asked with the JWT");
            return path.EndsWith("/installation") ? new JsonObject { ["id"] = 162968573 } : new JsonObject
            {
                ["token"] = $"ghs_{calls.Count}",
                ["expires_at"] = DateTime.UtcNow.AddSeconds(calls.Count < 3 ? 3600 : 300).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            };
        };
        Check(GitHub.Token("o/r") == "ghs_2" && GitHub.Token("o/r") == "ghs_2", "minted once");
        Equal(string.Join(", ", calls), "GET /repos/o/r/installation, POST /app/installations/162968573/access_tokens", "how");
        GitHub.Tokens["o/r"] = ("ghs_old", DateTimeOffset.UtcNow.AddMinutes(5));
        Check(GitHub.Token("o/r") != "ghs_old", "5 min left: re-minted");
        GitHub.Tokens["o/r"] = ("ghs_ok", DateTimeOffset.UtcNow.AddMinutes(11));
        var env = GitHub.Auth("o/r");
        Equal(env["GH_TOKEN"], "ghs_ok", "gh's token");
        Equal(Encoding.UTF8.GetString(Convert.FromBase64String(env["GIT_CONFIG_VALUE_0"].Split(' ')[^1])), "x-access-token:ghs_ok", "git's");
        Check(Environment.GetEnvironmentVariable("GH_TOKEN") is null && Environment.GetEnvironmentVariable("GIT_CONFIG_VALUE_0") is null,
            "the claude process inherits our environment: the token must never be there");
        GitHub.Api = api;
    }

    private static void Http()
    {
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            port = ((IPEndPoint)free.LocalEndpoint).Port;
        }
        using var server = new HttpListener();
        server.Prefixes.Add($"http://localhost:{port}/");
        server.Start();
        var serving = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var http = server.GetContext();
                    var (url, reply) = (http.Request.Url!.PathAndQuery, http.Response);
                    var to = url switch { "/renamed" => "/repositories/1", "/loop" => "/loop", "/away" => $"http://127.0.0.1:{port}/repositories/1", _ => null };
                    reply.StatusCode = to is not null ? 301 : url == "/missing" ? 404 : 200;
                    if (to is not null)
                        reply.RedirectLocation = to;
                    var body = url.StartsWith("/list")
                        ? new JsonObject { ["items"] = new JsonArray([.. Enumerable.Range(0, url.EndsWith("page=1") ? 100 : 7).Select(i => JsonValue.Create(i))]) }
                        : new JsonObject
                        {
                            ["url"] = url, ["method"] = http.Request.HttpMethod, ["auth"] = http.Request.Headers["Authorization"],
                            ["agent"] = http.Request.Headers["User-Agent"], ["body"] = new StreamReader(http.Request.InputStream).ReadToEnd(),
                        };
                    reply.Close(Encoding.UTF8.GetBytes(body.ToJsonString()), true);
                }
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // stopped
            }
        });
        serving.Start();
        var root = GitHub.Root;
        GitHub.Root = new($"http://localhost:{port}");
        var r = GitHub.Api("POST", "/x/labels/rookery%3Atrigger?a=1", "tok", new JsonObject { ["é"] = 1 });
        Equal(r.ToJsonString(), "{\"url\":\"/x/labels/rookery%3Atrigger?a=1\",\"method\":\"POST\",\"auth\":\"Bearer tok\",\"agent\":\"rookery\",\"body\":\"{\\u0022\\\\u00e9\\u0022: 1}\"}", "a call");
        r = GitHub.Api("GET", "/renamed", "tok");
        Check(S(r["url"]) == "/repositories/1" && S(r["auth"]) == "Bearer tok", "a renamed repo: the redirect is followed, still signed in");
        var status = (string path, string method) => Throws<HttpRequestException>(() => GitHub.Api(method, path, "tok"), "HTTP Error ", path)?.StatusCode;
        Equal(status("/missing", "GET"), HttpStatusCode.NotFound, "404");
        Equal(status("/away", "GET"), HttpStatusCode.MovedPermanently, "the token goes to no other host");
        Equal(status("/loop", "GET"), HttpStatusCode.MovedPermanently, "a loop ends");
        Equal(status("/renamed", "DELETE"), HttpStatusCode.MovedPermanently, "only a GET follows");
        Equal(GitHub.ApiAll("/list", "tok", "items").Count, 107, "every page");
        GitHub.Root = root;
        server.Stop();
        serving.Join();
    }

    private static void Permissions()
    {
        var (api, token) = (GitHub.Api, GitHub.Token);
        var perms = new Dictionary<string, string> { ["o/r/alice"] = "admin", ["o/r/bob"] = "write", ["o/r/carol"] = "read", ["o/other/alice"] = "none" };
        GitHub.Token = _ => "ghs_x";
        GitHub.Api = (_, path, _, _) => path.Split('/') is [_, _, var owner, var repo, _, var user, _] && perms.TryGetValue($"{owner}/{repo}/{user}", out var p)
            ? new JsonObject { ["permission"] = p } : throw new HttpRequestException("HTTP Error 404: Not Found", null, HttpStatusCode.NotFound);
        Check(GitHub.CanWrite("o/r", "alice") && GitHub.CanWrite("o/r", "bob"), "write and admin steer");
        Check(!GitHub.CanWrite("o/r", "carol"), "read is not enough");
        Check(!GitHub.CanWrite("o/other", "alice"), "admin on one repo is nothing on another");
        Check(!GitHub.CanWrite("o/r", "nobody"), "a failed lookup denies");
        // the label goes by REST, never `gh pr edit`; a failure is logged, never thrown
        var said = "";
        GitHub.Api = (method, path, _, _) =>
        {
            said = $"{method} {path}";
            throw new HttpRequestException("404");
        };
        GitHub.Unlabel("o/r", 12, "rookery:trigger");
        Equal(said, "DELETE /repos/o/r/issues/12/labels/rookery%3Atrigger", "unlabel");
        (GitHub.Api, GitHub.Token) = (api, token);
    }

    // a GitHub 500 on the label edit is retried, a lasting one still throws
    private static void Phases()
    {
        var (gh, labels, sleep) = (GitHub.Gh, GitHub.LabelsOf, Shell.Sleep);
        var (edits, waits, failures) = (new List<string>(), new List<int>(), 2);
        GitHub.Gh = (repo, args, _, _) =>
        {
            edits.Add(string.Join(' ', args));
            return edits.Count > failures ? "" : throw new RookeryException("gh failed (1): GraphQL: Something went wrong while executing your query");
        };
        GitHub.LabelsOf = (_, _) => ["rookery:planning", "bug", "rookery:awaiting-input"];
        Shell.Sleep = waits.Add;
        GitHub.SetPhase(new("o/r", 52, "", "main"), "rookery:awaiting-input");
        Check(edits.Count == 3 && waits is [5, 20], "retried twice");
        Equal(edits[0], "issue edit 52 --add-label rookery:awaiting-input --remove-label rookery:planning", "stale phases only, never another label");
        edits.Clear();
        failures = 3;
        Throws(() => GitHub.SetPhase(new("o/r", 52, "", "main"), "rookery:awaiting-input"), "Something went wrong", "a lasting failure");
        Equal(edits.Count, 3, "no more than three");
        GitHub.Gh = (_, _, _, _) => """{"labels": [{"name": "a"}, {"name": "rookery:done"}]}""";
        Check(labels("o/r", 1).SetEquals(["a", "rookery:done"]), "labels");
        (GitHub.Gh, GitHub.LabelsOf, Shell.Sleep) = (gh, labels, sleep);
    }

    // claude is the CLI's own login, untouched; another backend is env only, priced by us
    private static void CostsAndProviders()
    {
        Equal(Providers.CostOf("""{"result": "x", "total_cost_usd": 0.25}""", "claude"), 0.25, "the CLI's figure");
        Equal(Providers.CostOf("claude crashed", "claude"), 0.0, "no JSON, no cost");
        Equal(Providers.CostOf("""{"result": "x", "total_cost_usd": null}""", "claude"), 0.0, "no figure");
        Check(Config.ProviderName == "claude" && Providers.Env("claude").Count == 0, "claude adds nothing");
        string Env(string name, string? key = null) => string.Join(' ', Providers.Env(name, key).Select(e => $"{e.Key}={e.Value}"));
        (Config.Keys["deepseek"], Config.Keys["glm"]) = ("sk-test", "sk-test");
        Equal(Env("deepseek"), "ANTHROPIC_BASE_URL=https://api.deepseek.com/anthropic ANTHROPIC_API_KEY=sk-test ANTHROPIC_DEFAULT_OPUS_MODEL=deepseek-v4-pro "
            + "ANTHROPIC_DEFAULT_SONNET_MODEL=deepseek-flash ANTHROPIC_DEFAULT_HAIKU_MODEL=deepseek-flash", "deepseek");
        Equal(Env("glm", "sk-own"), "ANTHROPIC_BASE_URL=https://api.z.ai/api/anthropic ANTHROPIC_API_KEY=sk-own ANTHROPIC_DEFAULT_OPUS_MODEL=glm-5.3 "
            + "ANTHROPIC_DEFAULT_SONNET_MODEL=glm-5.3-flash ANTHROPIC_DEFAULT_HAIKU_MODEL=glm-5.3-flash", "glm, on an owner's own key");
        var use = """{"inputTokens": 1000000, "cacheCreationInputTokens": 1000000, "cacheReadInputTokens": 1000000, "outputTokens": 1000000}""";
        void Costs(string models, string name, double want) =>
            Check(Math.Abs(Providers.CostOf($$"""{"total_cost_usd": 99, "modelUsage": {{models}}}""", name) - want) < 1e-9, $"{name}: ours, not the CLI's");
        Costs($$"""{"deepseek-flash": {{use}}, "deepseek-v4-pro": {{use}}}""", "deepseek", (0.30 * 2) + 0.006 + 1.20 + (1.32 * 2) + 0.044 + 3.96);
        Costs($$"""{"glm-5.3-flash": {{use}}}""", "glm", (0.15 * 2) + 0.03 + 0.50);
        Throws(() => Providers.CostOf($$"""{"modelUsage": {"deepseek-chat": {{use}} } }""", "deepseek"), "deepseek-chat", "an unpriced model is never guessed");
        Config.Keys["deepseek"] = "";
        Check(Providers.Ready("claude") && !Providers.Ready("deepseek") && Providers.Ready("glm") && !Providers.Ready("nope"), "ready");
        Throws(() => Providers.Env("deepseek"), "provider deepseek needs DEEPSEEK_API_KEY in .env", "never a quiet fallback to the operator's login");
        Throws(() => Providers.Env("nope"), "provider 'nope' is not one of claude, anthropic, deepseek, glm", "unknown");
        (Config.Keys["glm"], Config.Keys["anthropic"]) = ("", "sk-ant");
        Equal(Env("anthropic"), "ANTHROPIC_BASE_URL=https://api.anthropic.com ANTHROPIC_API_KEY=sk-ant", "Claude by key: its own aliases");
        Equal(Providers.CostOf("""{"total_cost_usd": 0.3, "modelUsage": {"claude-x": {}}}""", "anthropic"), 0.3, "and price");
        Config.Keys["anthropic"] = "";

        // Copilot: we price it all, from its session log, where inputTokens counts the cached ones too
        static string Used(string model) => """{"type":"session.usage_record","data":{"usage":{"model":"M","inputTokens":3000000,"cacheReadTokens":1000000,"cacheWriteTokens":1000000,"outputTokens":1000000}}}""".Replace("M", model) + "\n";
        const string Said = """{"type":"assistant.message","data":{"content":"hi"}}""" + "\n" + """{"type":"assistant.message","data":{"content":""}}""" + "\n";
        void Reads(string model, string name, double want) =>
            Check(Copilot.Read(Said + Used(model) + "\nexit 0", name) is ("hi", var usd, "") && Math.Abs(usd - want) < 1e-9, $"copilot on {name}");
        Reads("deepseek-flash", "deepseek", (0.30 * 2) + 0.006 + 1.20);
        Reads("claude-opus-5-6", "anthropic", 4 + 0.2 + 5 + 20);
        Check(Copilot.Read(Used("deepseek-flash") + """{"type":"session.error","data":{"message":"bad key"}}""" + "\n\ntail\nexit 1", "deepseek") is ("", > 1.8, "bad key"), "a failed call costs too");
        Equal(Copilot.Read("sh: copilot: not found\nexit 127", "deepseek").Error, "sh: copilot: not found", "why it never ran");
        Throws(() => Copilot.Read(Said + "\nexit 0", "deepseek"), "reported no tokens", "no cost is never a guess");
        Throws(() => Copilot.Read(Used("gpt-x") + "\nexit 0", "deepseek"), "gpt-x", "nor an unpriced model");

        // OpenCode: our plugin's count of each model call, where input_tokens is without the cached ones
        const string Part = """{"type":"text","part":{"messageID":"m2","text":"hi"}}""" + "\n";
        const string Use = """{"use":{"input_tokens":1000000,"cache_read_input_tokens":1000000,"cache_creation_input_tokens":1000000,"output_tokens":1000000}}""" + "\n";
        Check(OpenCode.Read(Part.Replace("m2", "m1").Replace("hi", "first") + Part + Part.Replace("hi", "there") + Use + Use + "\nexit 0", Providers.PriceOf("deepseek", "deepseek-flash"))
            is ("hi\nthere", var spent, "") && Math.Abs(spent - (2 * ((0.30 * 2) + 0.006 + 1.20))) < 1e-9, "opencode: the last message whole, every call paid for");
        Check(OpenCode.Read(Part + Use + "\nexit 0", Providers.PriceOf("anthropic", "claude-opus-5-6")) is (_, var ant, "") && Math.Abs(ant - (4 + 0.2 + 5 + 20)) < 1e-9, "a cache write at its own price");
        double[] price = [1, 1, 1];
        Check(OpenCode.Read(Use + """{"type":"error","error":{"message":"bad key"}}""" + "\n\ntail\nexit 1", price) is ("", > 3.9, "bad key"), "a failed call costs too");
        Equal(OpenCode.Read("sh: opencode: not found\nexit 127", price).Error, "sh: opencode: not found", "why it never ran");
        Throws(() => OpenCode.Read(Part + "\nexit 0", price), "reported no tokens", "no cost is never a guess");
        Throws(() => Providers.PriceOf("deepseek", "gpt-x"), "gpt-x", "nor an unpriced model");
    }

    private static void Put(string key, string? value)
    {
        using var con = Db.Open();
        con.Exec("DELETE FROM settings WHERE key = $1", key);
        if (value is not null)
            con.Exec("INSERT INTO settings VALUES ($1, $2)", key, value);
    }

    private static string NoKey(string repo) => Throws<NoKeyException>(() => Providers.For(repo), "", repo)?.Why ?? "none";

    // its override, else the stored default, else PROVIDER from .env
    private static void ProviderPerOwner()
    {
        Equal(Providers.For("o/r"), ("claude", null, null), ".env's");
        Put("provider", "glm");
        Equal(Providers.For("o/r").Name, "glm", "the stored default beats .env");
        Put("provider:o", "deepseek");
        Check(Providers.For("o/r").Name == "deepseek" && Providers.For("o/x").Name == "deepseek", "per owner, not per repo");
        Put("provider:o", null);
        Equal(Providers.For("o/r").Name, "glm", "a dropped override falls back");
        Put("provider", null);
        Equal(Providers.For("O/r").Name, "claude", "OWN ignores case");
        // an owner outside OWN: never the operator's default, never the subscription
        foreach (var (stored, own) in new[] { (null, null), (null, "claude"), ("glm", null), ("glm", "claude") })
        {
            Put("provider", stored);
            Put("provider:acme", own);
            Equal(NoKey("acme/r"), "no API key", $"default {stored}, override {own}");
        }
        Put("provider", null);
        Put("provider:acme", "deepseek");
        Equal(Providers.For("acme/r"), ("deepseek", null, null), "an override is the operator's explicit choice");
        Put("provider:acme", null);

        // the harness: an owner's override, else the default, else claude; the subscription is always claude's
        Equal(Providers.Harness("acme/r", "glm", true), "claude", "nobody switched");
        Put("harness", "copilot");
        Check(Providers.Harness("acme/r", "glm", true) == "copilot" && Providers.Harness("o/r", "claude", false) == "claude", "the default, but for the subscription");
        Put("harness:acme", "claude");
        Check(Providers.Harness("acme/r", "glm", true) == "claude" && Providers.Harness("o/r", "glm", false) == "copilot", "one owner's override");
        Put("pick:acme", "opencode");
        Check(Providers.Harness("acme/r", "glm", true) == "opencode" && Providers.Harness("acme/r", "glm", false) == "claude", "its own choice beats that, while its own key pays");
        Put("pick:acme", null);
        Put("harness:acme", null);
        Put("harness", null);
    }

    // sealed with KEY_SECRET (openssl + HMAC), and the selected one beats any override
    private static void OwnersKeys()
    {
        const string Mismatch = "does not match KEY_SECRET";
        Config.KeySecret = "master-test";
        var blob = Providers.Seal("sk-own-key-0123456789");
        Check(!blob.Contains("sk-own-key") && Providers.Unseal(blob) == "sk-own-key-0123456789", "sealed, and back");
        Check(Providers.Seal("sk-own-key-0123456789") != blob, "salted: the same key seals differently");
        var (ct, tag) = (blob[..blob.LastIndexOf('.')], blob[(blob.LastIndexOf('.') + 1)..]);
        foreach (var bad in new[] { $"{ct[..^2]}{(ct.EndsWith("AA") ? "BB" : "AA")}.{tag}", $"{ct}.{new string('0', 64)}", ct, "" })
            Throws(() => Providers.Unseal(bad), Mismatch, "a changed blob");
        Config.KeySecret = "another";
        Throws(() => Providers.Unseal(blob), Mismatch, "another KEY_SECRET reads nothing");
        Config.KeySecret = "";
        Throws(() => Providers.Unseal($"{ct}.{Providers.Mac(ct)}"), Mismatch, "nor none");

        Config.KeySecret = "master-test";
        long id;
        using (var con = Db.Open())
        {
            id = (long)con.Rows("INSERT INTO keys (owner, provider, label, secret, last4, added, by) VALUES ('acme', 'glm', '', $1, '6789', 0, 'acme') RETURNING id",
                Providers.Seal("sk-acme-glm-0123456789"))[0][0]!;
        }
        Equal(NoKey("acme/r"), "no API key", "added, not selected");
        Put("key:acme", $"{id}");
        Put("provider:acme", "deepseek");
        Equal(Providers.For("acme/r"), ("glm", id, "sk-acme-glm-0123456789"), "who pays, chooses");
        Put("key:o", $"{id}");
        Equal(Providers.For("o/r").Name, "claude", "another owner's key id selects nothing");
        Config.KeySecret = "";
        Equal(NoKey("acme/r"), "the selected API key cannot be read", "never a quiet fallback to the override");
        Config.KeySecret = "master-test";
        using (var con = Db.Open())
            con.Exec("DELETE FROM keys WHERE id = $1", id);
        Equal(Providers.For("acme/r"), ("deepseek", null, null), "a deleted key falls through to the override");
        foreach (var key in new[] { "provider:acme", "key:acme", "key:o" })
            Put(key, null);
    }

    // runs and dollars per repo per UTC day, in SQLite, so a restart keeps them
    private static void Caps()
    {
        (Config.RunCap, Config.UsdCap) = (3, 1.0);
        Db.CheckCaps("o/r");   // nothing used yet
        Db.Record("o/r", 0.25);
        Db.Record("o/r", 0.25);
        Db.Record("o/other", 5);   // another repo's spend is its own
        Equal(Db.Usage("o/r"), (2, 0.5), "usage");
        Db.CheckCaps("o/r");
        Db.Record("o/r", 0);
        Throws(() => Db.CheckCaps("o/r"), "o/r hit its daily cap: 3/3 runs, $0.50/$1.00 today. It resets", "the run cap");
        Throws(() => Db.CheckCaps("o/other"), "$5.00/$1.00", "the dollar cap");
        using (var con = Db.Open())
            Equal(con.Exec("UPDATE runs SET day = '2000-01-01'"), 4, "rows changed");
        Equal(Db.Usage("o/r"), (0, 0), "yesterday's usage does not count");
        Db.CheckCaps("o/r");
        File.WriteAllText(Config.Paused, "");
        Throws(() => Db.CheckCaps("o/r"), "paused by the operator (PAUSED file)", "paused");
        File.Delete(Config.Paused);

        Equal(Db.RepoSettings("o/r"), new RepoSettings(true, false), "the defaults");
        Put("repo:o/r", """{"review_prs": true}""");
        Equal(Db.RepoSettings("o/r"), new RepoSettings(true, true), "what the row leaves out is the default");
        Put("repo:o/r", null);
    }

    private static void RunLog()
    {
        Db.Step("o/r", "phase", ("label", "x"));   // outside a job: a no-op
        Db.Begin(new("o/r", 7, "", "main"), "plan", "Título");
        var plugin = Directory.CreateDirectory(Path.Combine(Temp, "plugin", "skills")).Parent!.FullName;
        var job = Shell.Active["o/r"];
        job.Plugin = plugin;
        Db.Step("o/r", "claude", ("key", "task-1"), ("usd", 1.0), ("i", 1), ("ok", true), ("sid", null), ("skills", Strings(["é"])));
        Db.Finish("o/r", "ok");
        Db.Finish("o/r", "failed");   // no longer running
        Check(!Shell.Active.ContainsKey("o/r") && !Directory.Exists(plugin), "a finished job is not active, and its plugin is gone");
        using var con = Db.Open();
        var row = con.Rows("SELECT repo, n, act, title, status, ended >= started, started FROM jobs WHERE id = $1", job.Id)[0];
        Equal(string.Join(' ', row[..6]), "o/r 7 plan Título ok 1", "the job's row");
        Check(Math.Abs((double)row[6]! - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) < 60, "epoch seconds");
        var steps = con.Rows("SELECT what, detail FROM steps WHERE job = $1", job.Id);
        Equal(steps.Count, 1, "its steps");
        Equal((string)steps[0][1]!, """{"key": "task-1", "usd": 1.0, "i": 1, "ok": true, "sid": null, "skills": ["\u00e9"]}""", "detail as json.dumps() writes it");
        con.Exec("DELETE FROM jobs");
        con.Exec("DELETE FROM steps");
    }
}
