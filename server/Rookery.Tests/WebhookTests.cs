using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Rookery;
using static Assert;

/// <summary>Deliveries in, jobs out: enqueue's rules, a worker per repo, the real socket, and what a restart puts right.</summary>
internal static class WebhookTests
{
    private static readonly List<JobSpec> Submitted = [];
    private static HashSet<string> labels = [];

    public static void Run()
    {
        var saved = (GitHub.Gh, GitHub.Api, GitHub.Token, GitHub.Comment, GitHub.SetPhase, GitHub.LabelsOf, GitHub.CanWrite, Flows.Submit);
        Config.Workspace = Directory.CreateDirectory(Path.Combine(Temp, "webhook")).FullName;
        Flows.Submit = Submitted.Add;
        GitHub.LabelsOf = (_, _) => labels;
        // write, maintain or admin on *that* repo
        GitHub.CanWrite = (repo, user) => (repo, user) is ("o/r", "alice" or "bob");
        Config.Repos.Clear();
        Config.Repos["o/r"] = "main";
        Config.Repos["o/other"] = "main";

        Issues();
        Installations();
        PullRequests();
        Comments();
        NoPaths(saved.Gh);
        Deliveries();
        Workers();
        Socket();
        Restart();

        (GitHub.Gh, GitHub.Api, GitHub.Token, GitHub.Comment, GitHub.SetPhase, GitHub.LabelsOf, GitHub.CanWrite, Flows.Submit) = saved;
        Config.Repos.Clear();
    }

    private static JobSpec[] Drain()
    {
        JobSpec[] all = [.. Submitted];
        Submitted.Clear();
        return all;
    }

    private static void Got(string why, params JobSpec[] expected)
    {
        var got = Drain();
        Check(got.SequenceEqual(expected), $"{why}: {string.Join(", ", got.AsEnumerable())}");
    }

    private static void Send(string name, string json) => Webhook.Enqueue(name, JsonNode.Parse(json)!);

    private static bool Until(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++)
            Thread.Sleep(10);
        return done();
    }

    private static void Issues()
    {
        void Issue(string action, string more, string repo = "o/r") => Send("issues",
            $$$"""{"action": "{{{action}}}", "repository": {"full_name": "{{{repo}}}"}, "issue": {"number": 1, "title": "t", "body": null}, {{{more}}}}""");
        // an issue created with the trigger label fires `opened` and `labeled`: start once
        Issue("opened", """ "label": null """);
        Issue("labeled", """ "label": {"name": "rookery:trigger"} """);
        Issue("labeled", """ "label": {"name": "bug"} """);
        Got("start once", new JobSpec("start", "o/r", 1, "t", ""));
        Issue("labeled", """ "label": {"name": "rookery:trigger"} """, "o/unknown");
        Got("not one of ours");

        // assigning AGENT_USER starts it too, and only before any phase
        Issue("assigned", """ "assignee": {"login": "Rookery-Agent"} """);
        Issue("assigned", """ "assignee": {"login": "dave"} """);
        labels = ["rookery:planning"];
        Issue("assigned", """ "assignee": {"login": "rookery-agent"} """);
        Issue("labeled", """ "label": {"name": "rookery:trigger"} """);
        labels = [];
        Got("assigned", new JobSpec("start", "o/r", 1, "t", ""));

        Issue("labeled", """ "label": {"name": "rookery:review"}, "sender": {"login": "bob"} """.Replace("rookery:review", GitHub.ReviewLabel));
        Issue("labeled", """ "label": {"name": "rookery:review"}, "sender": {"login": "ME"} """.Replace("rookery:review", GitHub.ReviewLabel).Replace("ME", Config.Me));
        Got("the PR label on an issue", new JobSpec("wrong-label", "o/r", 1, Label: GitHub.ReviewLabel));
    }

    private static void Installations()
    {
        Send("installation_repositories", """{"action": "added", "repositories_added": [{"full_name": "o/new"}, {"full_name": "o/r"}], "repositories_removed": []}""");
        Send("installation", """{"action": "created", "repositories": [{"full_name": "p/one"}]}""");
        Check(Config.Repos["o/new"] == "" && Config.Repos["o/r"] == "main", "live at once, and a known base stays");
        Got("added", new("onboard", "o/new"), new("onboard", "o/r"), new("onboard", "p/one"));
        Send("installation_repositories", """{"action": "removed", "repositories_added": [], "repositories_removed": [{"full_name": "o/new"}]}""");
        Send("installation", """{"action": "deleted", "repositories": [{"full_name": "p/one"}]}""");
        Check(!Config.Repos.ContainsKey("o/new") && !Config.Repos.ContainsKey("p/one"), "gone at once");
        Got("removed", new("offboard", "o/new"), new("offboard", "p/one"));
        var only = Config.Only;
        Config.Only = ["o/r"];
        Send("installation", """{"action": "created", "repositories": [{"full_name": "p/one"}]}""");
        Config.Only = only;
        Check(!Config.Repos.ContainsKey("p/one"), "REPOS_ONLY");
        Got("REPOS_ONLY");
        var skip = Config.Skip;
        Config.Skip = ["p/one"];
        Send("installation", """{"action": "created", "repositories": [{"full_name": "p/one"}]}""");
        Config.Only = ["p/one"];
        Check(!Config.Repos.ContainsKey("p/one") && !Repos.Wanted("p/one"), "REPOS_SKIP, also over REPOS_ONLY");
        (Config.Only, Config.Skip) = (only, skip);
        Got("REPOS_SKIP");
    }

    private static void PullRequests()
    {
        void Pr(string action, string sender, string more = "", string author = "bob", string head = "x", string from = "{\"full_name\": \"o/r\"}") => Send("pull_request",
            $$$"""
            {"action": "{{{action}}}", "repository": {"full_name": "o/r"}, "sender": {"login": "{{{sender}}}"}{{{more}}},
             "pull_request": {"number": 12, "title": "Fix", "user": {"login": "{{{author}}}"},
             "head": {"ref": "{{{head}}}", "repo": {{{from}}} } } }
            """);
        string Label(string name) => $$""", "label": {"name": "{{name}}"}""";

        // a closed PR frees its worktree: only the bot's, only feature/issue-<n>
        Pr("closed", "bob", author: Config.Me, head: "feature/issue-3");
        Pr("closed", "bob", author: "mallory", head: "feature/issue-4");
        Pr("closed", "bob", author: Config.Me, head: "feature/issue-5-extra");
        Pr("closed", "bob", author: Config.Me, head: "feature/issue-6\\n");
        Got("closed", new JobSpec("drop-worktree", "o/r", 3));

        var review = new JobSpec("pr-review", "o/r", 12, "Fix", By: "bob");
        Pr("labeled", "Bob", Label(GitHub.ReviewLabel));
        Pr("labeled", "bob", Label("bug"));
        Pr("labeled", "carol", Label(GitHub.ReviewLabel));
        Got("the label, from a writer", review with { Label = GitHub.ReviewLabel });
        Pr("review_requested", "alice", """, "requested_reviewer": {"login": "Rookery-Agent"}""");
        Pr("review_requested", "alice", """, "requested_reviewer": {"login": "dave"}""");
        Pr("review_requested", "alice", """, "requested_team": {"name": "core"}""");
        Pr("review_requested", "carol", """, "requested_reviewer": {"login": "rookery-agent"}""");
        Got("a review request, from a writer", review with { By = "alice", Requested = true });

        // review_prs: every same-repo PR once, when it is opened. Off by default; never Rookery's own, never a fork's
        Pr("opened", "dave", author: "dave");
        Got("off by default");
        using (var con = Db.Open())
            con.Exec("INSERT INTO settings VALUES ('repo:o/r', $1)", """{"review_prs": true}""");
        Pr("opened", "dave", author: "dave");
        Pr("opened", Config.Me, author: Config.Me);
        Pr("opened", "dave", author: "dave", from: """{"full_name": "mallory/r"}""");
        Pr("opened", "dave", author: "dave", from: "null");
        Pr("synchronize", "dave", author: "dave");
        Got("no write check: a writer turned it on", review with { By = "dave", Auto = true });
        using (var con = Db.Open())
            con.Exec("DELETE FROM settings WHERE key = 'repo:o/r'");

        Pr("labeled", "bob", Label(GitHub.Trigger));
        Pr("labeled", Config.Me, Label(GitHub.Trigger));
        Got("the issue label on a PR; never our own", new JobSpec("wrong-label", "o/r", 12, Label: GitHub.Trigger));
    }

    private static void Comments()
    {
        void Comment(string user, string body, string repo = "o/r", string pr = "", string action = "created") => Send("issue_comment",
            $$$"""
            {"action": "{{{action}}}", "repository": {"full_name": "{{{repo}}}"}, "issue": {"number": 9, "title": "Fix"{{{pr}}}},
             "comment": {"id": 5, "user": {"login": "{{{user}}}"}, "body": "{{{body}}}"}}
            """);
        Comment("alice", "approve");
        Got("no phase: not our issue");
        labels = ["rookery:awaiting-approval", "bug"];
        Comment("Alice", "approve");
        Comment("alice", "approve", "o/other");
        Comment("carol", "approve");
        Comment(Config.Me, "approve");
        Comment("alice", "approve", action: "edited");
        Got("a writer of that repo, once", new JobSpec("continue", "o/r", 9, Body: "approve", Comment: 5, By: "alice"));

        // on a PR only a mention: even `approve` under a phase label is nothing
        const string Pull = """, "pull_request": {}""";
        foreach (var (user, body) in new[] { ("bob", "@rookery-agent look hard at the migration"), ("bob", "approve"), ("bob", "@rookery-agent-x look"),
            ("bob", "> @rookery-agent look"), ("carol", "@rookery-agent"), (Config.Me, "@rookery-agent") })
            Comment(user, body, pr: Pull);
        Got("a mention, from a writer", new JobSpec("pr-review", "o/r", 9, "Fix", Note: "look hard at the migration", Comment: 5, By: "bob"));

        // on the draft PR of an issue a note is a follow-up of that issue; with no note it is still a review
        var (author, head) = (Config.Me, "feature/issue-3");
        GitHub.Token = _ => "ghs_x";
        GitHub.Api = (_, path, _, _) => path == "/repos/o/r/pulls/9" ? new JsonObject { ["user"] = new JsonObject { ["login"] = author }, ["head"] = new JsonObject { ["ref"] = head } } : throw new IOException(path);
        string By(string login) => $$"""{{Pull}}, "user": {"login": "{{login}}"}""";
        foreach (var (user, body) in new[] { ("bob", "@rookery-agent rename x"), ("carol", "@rookery-agent rename x"), ("bob", "rename x"), ("bob", "approve") })
            Comment(user, body, pr: By(Config.Me));
        Got("a follow-up", new JobSpec("continue", "o/r", 3, Body: "@rookery-agent rename x", Comment: 5, By: "bob", Pr: 9));
        var review = new JobSpec("pr-review", "o/r", 9, "Fix", Note: "", Comment: 5, By: "bob");
        Comment("bob", "@rookery-agent review again", pr: By(Config.Me));
        Got("no note", review);
        foreach (var (a, h) in new[] { ("mallory", "feature/issue-3"), (Config.Me, "rookery/config-1"), (Config.Me, "feature/back-issue-3") })
        {
            (author, head) = (a, h);
            Comment("bob", "@rookery-agent rename x", pr: By(a));
            Got($"{a} {h}: not an issue's PR", review with { Note = "rename x" });
        }

        // the answer goes where it was asked: `gh issue` cannot resolve a PR number
        var ghs = new List<string>();
        GitHub.Gh = (_, args, _, input) =>
        {
            ghs.Add($"{string.Join(' ', args)} {input}");
            return "";
        };
        GitHub.Comment(new("o/r", 3, "", "main"), "a");
        GitHub.Comment(new("o/r", 3, "", "main", 9), "b");
        Equal(string.Join(", ", ghs), "issue comment 3 --body-file - a, pr comment 9 --body-file - b", "where a comment goes");
        labels = [];
    }

    /// <summary>What GitHub shows names no path of this box, whatever the model wrote.</summary>
    private static void NoPaths(GhCall gh)
    {
        var ws = Path.GetFullPath(Config.WtRoot("o/r"));
        foreach (var (said, shown) in new[]
        {
            ($"Written to `{ws}/plans-4/plan.md`.", "Written to `plan.md`."),
            ("See `plans-4/tasks.md`, ../plans-4/decisions.md and agent-plans/22/plan.md:3", "See `tasks.md`, decisions.md and plan.md:3"),
            ($"cd {ws}/issue-47 && cat {ws}/issue-47/src/a.py {ws}/issue-47/agent-plans/47/plan.md", "cd . && cat src/a.py plan.md"),
            ($"{ws}/back-issue-3/x.cs and {Path.GetFullPath(Config.Workspace)}/rookery.db", "x.cs and …/rookery.db"),
            ("docs/plans-4/plan.md, agent-plans/22/other.md, https://github.com/o/r/blob/main/agent-plans/1/plan.md",
                "docs/plans-4/plan.md, agent-plans/22/other.md, https://github.com/o/r/blob/main/agent-plans/1/plan.md"),
        })
            Equal(Texts.Public(said), shown, said);

        var (sh, token, sent) = (Shell.Sh, GitHub.Token, "");
        try
        {
            GitHub.Token = _ => "t";
            Shell.Sh = (_, _, _, _, input, _) => sent = input ?? "";
            gh("o/r", ["issue", "comment", "4", "--body-file", "-"], true, $"in {ws}/plans-4/plan.md");
        }
        finally
        {
            (Shell.Sh, GitHub.Token) = (sh, token);
        }
        Equal(sent, "in plan.md", "gh's input is scrubbed");
    }

    private static void Deliveries()
    {
        Check(Webhook.Fresh("d-1") && !Webhook.Fresh("d-1") && Webhook.Fresh("d-2"), "a redelivery is acted on once");
        Check(Webhook.Fresh(null) && Webhook.Fresh("") && Webhook.Fresh(""), "no id: nothing to dedupe on");
        for (var i = 0; i < 3; i++)
            Webhook.Fresh($"x-{i}", 2);
        Check(Webhook.Fresh("x-0", 3) && !Webhook.Fresh("x-2", 3), "bounded: the oldest is forgotten");
    }

    /// <summary>Repos in parallel, one job at a time within one. A wrong-label job is one Gh call, so Gh is where it stops.</summary>
    private static void Workers()
    {
        using var release = new ManualResetEventSlim();
        var ran = new List<string>();
        GitHub.Token = _ => "ghs_x";
        GitHub.Api = (_, _, _, _) => new JsonObject();
        GitHub.Gh = (repo, args, _, _) =>
        {
            if (args is not ["issue", "comment", var n, ..])
                return "";
            if (repo == "o/slow" && n == "1")
                release.Wait(10_000);
            lock (ran)
                ran.Add($"{repo} {n}");
            return n == "2" ? throw new IOException("down") : "";
        };
        string[] Ran(string repo)
        {
            lock (ran)
                return [.. ran.Where(r => r.StartsWith(repo + " ", StringComparison.Ordinal))];
        }
        JobSpec Job(string repo, int n) => new("wrong-label", repo, n, Label: GitHub.ReviewLabel);

        for (var n = 1; n <= 3; n++)
            Queues.Submit(Job("o/slow", n));
        Queues.Submit(Job("o/fast", 4));
        Check(Until(() => Ran("o/fast").Length == 1) && Ran("o/slow").Length == 0, "o/fast did not wait for o/slow, whose own jobs wait their turn");
        release.Set();
        Check(Until(() => Ran("o/slow").Length == 3), "a job that fails does not stop the worker");
        Equal(string.Join(", ", Ran("o/slow")), "o/slow 1, o/slow 2, o/slow 3", "order within a repo");

        Queues.Submit(new("offboard", "o/fast"));
        Queues.Submit(Job("o/fast", 5));
        Check(Until(() => Ran("o/fast").Length == 2), "re-added right after it left");
        // a job that arrives as the worker leaves: none is lost, none runs twice
        for (var n = 10; n < 2010; n++)
        {
            Queues.Submit(Job("o/race", n));
            if (n % 3 == 0)
                Thread.SpinWait(n * 5);
        }
        Check(Until(() => Ran("o/race").Length >= 2000) && Ran("o/race").SequenceEqual(Enumerable.Range(10, 2000).Select(n => $"o/race {n}")), "every job once, in order");
    }

    private static void Socket()
    {
        using var app = Server.Listen("127.0.0.1", 0);
        var root = app.Urls.Single();
        using var http = new HttpClient { BaseAddress = new(root), Timeout = TimeSpan.FromSeconds(10) };
        HttpResponseMessage Get(string path, string method = "GET") => http.Send(new(new(method), path));
        HttpStatusCode Hook(string payload, string secret = "s3cr3t", string delivery = "d-web-1", string path = "/")
        {
            var raw = Encoding.UTF8.GetBytes(payload);
            using var rq = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(raw) };
            rq.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), raw)));
            rq.Headers.Add("X-GitHub-Event", "issues");
            rq.Headers.Add("X-GitHub-Delivery", delivery);
            return http.Send(rq).StatusCode;
        }
        const string Trigger = """{"action": "labeled", "label": {"name": "rookery:trigger"}, "repository": {"full_name": "o/r"}, "issue": {"number": 7, "title": "é"}}""";
        using var release = new ManualResetEventSlim();
        GitHub.LabelsOf = (_, _) =>
        {
            release.Wait(10_000);
            return [];
        };
        Check(Hook(Trigger, "wrong") == HttpStatusCode.Unauthorized, "HMAC first");
        Check(http.Send(new(HttpMethod.Post, "/")).StatusCode == HttpStatusCode.Unauthorized, "no signature");
        Check(Hook(Trigger) == HttpStatusCode.NoContent && Hook(Trigger) == HttpStatusCode.NoContent && Submitted.Count == 0, "answered before any work, a redelivery too");
        Check(Hook("not json", delivery: "d-web-2") == HttpStatusCode.NoContent, "a bad body is only logged");
        release.Set();
        Check(Until(() => Submitted.Count > 0), "then the job");
        Thread.Sleep(100);
        Got("once", new JobSpec("start", "o/r", 7, "é", ""));
        GitHub.LabelsOf = (_, _) => labels;
        Check(Hook(Trigger, delivery: "d-web-3", path: "/other") == HttpStatusCode.NotFound && Submitted.Count == 0, "the webhook is / only");

        using var ok = Get("/healthz?x=1");
        Check(ok.StatusCode == HttpStatusCode.OK && ok.Content.ReadAsStringAsync().Result == "ok", "healthz");
        Check(ok.Headers.GetValues("X-Content-Type-Options").Single() == "nosniff" && ok.Headers.GetValues("X-Frame-Options").Single() == "DENY"
            && ok.Headers.GetValues("Referrer-Policy").Single() == "same-origin" && !ok.Headers.Contains("Server"), "the headers on every reply");
        using var head = Get("/healthz", "HEAD");
        Check(head.StatusCode == HttpStatusCode.OK && head.Content.Headers.ContentLength == 2, "HEAD is GET without its body");
        Check(Get("/nope").StatusCode == HttpStatusCode.NotFound, "404");

        using var tcp = new TcpClient("127.0.0.1", new Uri(root).Port);   // only the length is sent: refused unread
        tcp.GetStream().Write("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 27262977\r\n\r\n"u8);
        Equal(new StreamReader(tcp.GetStream()).ReadLine(), "HTTP/1.1 413 Payload Too Large", "a body over 26 MB");
    }

    private static void Restart()
    {
        var said = new List<string>();
        GitHub.Comment = (c, body) => said.Add($"{c.Repo}#{c.N} {body}");
        GitHub.SetPhase = (c, phase) => said.Add(c.N == 3 ? throw new IOException("down") : $"{c.Repo}#{c.N} {phase}");
        var plugin = Path.Combine(Directory.CreateDirectory(Path.Combine(Config.Workspace, "plugins", "job-1")).FullName, "SKILL.md");
        File.WriteAllText(plugin, "x");
        using (var con = Db.Open())
        {
            foreach (var (repo, n, act, status) in new[] { ("o/r", 3, "implement", "running"), ("o/r", 4, "follow-up", "running"), ("o/r", 5, "plan", "running"),
                ("o/r", 6, "implement", "ok"), ("gone/r", 7, "implement", "running") })
                con.Exec("INSERT INTO jobs (repo, n, act, started, status) VALUES ($1, $2, $3, 1, $4)", repo, n, act, status);
            con.Exec("INSERT INTO sessions (id, login, repos, expires) VALUES ('a', 'bob', '[]', 28900), ('b', 'bob', '[]', 29000)");
        }
        Startup.Recover();
        Equal(string.Join("\n", said.Select(s => s.Split(": Rookery")[0])), "o/r#3 Agent error\no/r#4 Agent error\no/r#4 rookery:error",
            "only a run whose label would strand it, and one failure does not stop the next");
        Check(said[0].EndsWith("or mention @rookery-agent again to repeat the follow-up.", StringComparison.Ordinal), said[0]);
        Check(!Directory.Exists(Path.Combine(Config.Workspace, "plugins")), "the dead jobs' plugins");
        said.Clear();
        Startup.Recover();
        Equal(said.Count, 0, "once");
        using (var con = Db.Open())
        {
            Equal(string.Join(",", con.Rows("SELECT status FROM jobs WHERE act != 'memory' ORDER BY id").Select(r => r[0])), "interrupted,interrupted,interrupted,ok,interrupted", "the log");
            Equal(string.Join(",", con.Rows("SELECT login, first, last, logins FROM users")[0]), "bob,100,200,2", "people from before the users table");
        }

        Equal(Startup.Warnings().Count(w => !w.StartsWith("CLIENT_ID", StringComparison.Ordinal)), 0, "nothing to warn about");
        var secret = Config.KeySecret;
        Config.KeySecret = "";
        using (var con = Db.Open())
        {
            con.Exec("INSERT INTO settings VALUES ('provider', 'nope'), ('provider:acme', 'claude'), ('provider:o', 'claude')");
            con.Exec("INSERT INTO keys (owner, provider, secret) VALUES ('acme', 'glm', 'x')");
        }
        var warnings = string.Join("\n", Startup.Warnings());
        Config.KeySecret = secret;
        Check(warnings.Contains("provider is nope, which cannot run (unknown provider)") && warnings.Contains("provider:acme is claude, but that owner is not in OWN")
            && !warnings.Contains("provider:o ") && warnings.Contains("KEY_SECRET is not set: 1 owner keys"), warnings);
        using (var con = Db.Open())
            con.Exec("DELETE FROM settings; DELETE FROM keys");
    }
}
