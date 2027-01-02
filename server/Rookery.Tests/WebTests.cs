using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;
using Rookery;
using static Assert;
using static Sandbox;

/// <summary>The portal through Web.Route(): who sees what, who may change what, and that no secret comes back out.</summary>
internal static class WebTests
{
    private const string Token = "ghu_user";

    private static string alice = "", csrf = "", dave = "";

    public static void Run()
    {
        var saved = (GitHub.Gh, GitHub.Api, GitHub.Token, GitHub.Comment, GitHub.SetPhase, GitHub.LabelsOf, GitHub.CanWrite, Flows.Submit, Steering.Propose);
        Config.Workspace = Directory.CreateDirectory(Path.Combine(Temp, "web")).FullName;
        Config.Repos.Clear();
        Config.Repos["o/r"] = "main";
        Config.Repos["o/other"] = "main";
        GitHub.CanWrite = (_, user) => user == "alice";

        SignIn();
        dave = Auth.NewSession("dave", ["o/r"]);
        Runs();
        WorkflowRoute();
        StatsTab();
        ConfigEdits();
        Settings();
        Skills();
        Notes();
        AdminPage();
        Keys();
        SignOut();
        Pages();
        Cancel();
        Pulse();
        Socket();

        (GitHub.Gh, GitHub.Api, GitHub.Token, GitHub.Comment, GitHub.SetPhase, GitHub.LabelsOf, GitHub.CanWrite, Flows.Submit, Steering.Propose) = saved;
        Config.Repos.Clear();
    }

    private static Reply Req(string method, string url, string? sid = null, string token = "", string? data = null, string? cookies = null) =>
        Web.Route(method, url, cookies ?? (sid is null ? "" : $"rookery_session={sid}"), token, Encoding.UTF8.GetBytes(data ?? ""));

    private static string Text(Reply r) => Encoding.UTF8.GetString(r.Body);

    private static JsonNode Body(Reply r) => Py.Loads(Text(r))!;

    private static JsonNode Get(string url, string? sid = null) => Body(Req("GET", url, sid ?? alice));

    private static string Dump(JsonNode? n) => Py.Dumps(n);

    private static string Header(Reply r, string name) => r.Headers.First(h => h.Name == name).Value;

    private static string? Set(Reply r, string cookie) =>
        r.Headers.Where(h => h.Name == "Set-Cookie" && h.Value.StartsWith(cookie + "=", StringComparison.Ordinal)).Select(h => h.Value.Split(';')[0].Split('=', 2)[1]).FirstOrDefault();

    private static string CsrfOf(string sid) => S(Get("/api/me", sid)["csrf"]);

    private static void Status(Reply r, int want, string why) => Check(r.Status == want, $"{why}: {r.Status}, not {want}: {(r.Body.Length < 500 ? Text(r) : "")}");

    private static void Is(JsonNode? got, string want, string why) => Equal(Dump(got), want, why);

    private static object? One(string sql)
    {
        using var con = Db.Open();
        return con.Rows(sql) is [var row, ..] ? row[0] : null;
    }

    private static void SignIn()
    {
        Status(Req("GET", "/api/repos"), 401, "nothing without a session");
        Status(Req("GET", "/api/runs/1"), 401, "nor a run");
        Status(Req("GET", "/api/me", "made-up"), 401, "a made-up session");

        var to = Req("GET", "/auth/login");
        var state = HttpUtility.ParseQueryString(new Uri(Header(to, "Location")).Query)["state"]!;
        Check(to.Status == 302 && Header(to, "Location").StartsWith("https://github.com/login/oauth/authorize?") && Set(to, "rookery_state") == state, "to GitHub");
        Equal(HttpUtility.ParseQueryString(new Uri(Header(to, "Location")).Query)["redirect_uri"], Config.PublicUrl + "/auth/callback", "and back");
        Status(Req("GET", "/auth/callback?code=c&state=forged", cookies: $"rookery_state={state}"), 400, "a state that is not this browser's");
        Status(Req("GET", $"/auth/callback?code=c&state={state}"), 400, "no state cookie, no login");
        Status(Req("GET", "/auth/callback?code=c&state=", cookies: "rookery_state="), 400, "two empty states are no match");
        Status(Req("GET", $"/auth/callback?state={state}", cookies: $"rookery_state={state}"), 400, "no code");

        var (exchange, installed) = (Auth.Exchange, """[{"full_name": "o/r"}, {"full_name": "o/not-served"}]""");
        Auth.Exchange = code => code == "c" ? Token : throw new RookeryException("refused");
        GitHub.Api = (method, path, bearer, _) =>
        {
            Check(method == "GET" && bearer == Token, "installations are listed with the user's own token");
            return Py.Loads(path == "/user" ? """{"login": "alice"}"""
                : path.StartsWith("/user/installations?") ? """{"installations": [{"id": 7}]}"""
                : path.StartsWith("/user/installations/7/repositories?") ? $$"""{"repositories": {{installed}} }""" : throw new(path))!;
        };
        var back = Req("GET", $"/auth/callback?code=c&state={state}", cookies: $"other=1; rookery_state={state}");
        var first = Set(back, "rookery_session")!;
        Check(back.Status == 302 && Header(back, "Location") == "/portal.html" && Set(back, "rookery_state") == "", "signed in, the state spent");
        Check(back.Headers.Where(h => h.Name == "Set-Cookie").All(h => h.Value.Contains("HttpOnly") && h.Value.Contains("SameSite=Lax")
            && h.Value.Contains("; Secure") == Config.PublicUrl.StartsWith("https://")), "no script reads them");
        Check(back.Headers.Any(h => h.Value.StartsWith("rookery_session=") && h.Value.Contains("Max-Age=28800")), "8 hours");
        using (var con = Db.Open())
        {
            var dump = string.Join(' ', con.Rows("SELECT * FROM sessions").SelectMany(r => r));
            Check(dump.Contains("alice") && !dump.Contains(Token) && !dump.Contains(first), "no token and no replayable session id at rest");
            Check(con.Rows("SELECT login, logins FROM users") is [["alice", 1L]], "the first sign-in");
            con.Exec("UPDATE users SET first = 1");
        }
        Check(!Environment.GetEnvironmentVariables().Values.Cast<string>().Contains(Token), "never in the environment");

        // signing in again (the App's Setup URL after an install) re-reads the list and replaces the session
        Config.Repos["o/new"] = "main";
        installed = """[{"full_name": "o/r"}, {"full_name": "o/new"}]""";
        Equal(string.Join(' ', Get("/api/repos", first)["repos"]!.AsArray().Select(r => S(r!["repo"]))), "o/r", "installations ∩ Repos");
        state = Set(Req("GET", "/auth/login"), "rookery_state")!;
        alice = Set(Req("GET", $"/auth/callback?code=c&state={state}", cookies: $"rookery_state={state}; rookery_session={first}"), "rookery_session")!;
        Status(Req("GET", "/api/me", first), 401, "the old session is gone");
        Equal(string.Join(' ', Get("/api/repos")["repos"]!.AsArray().Select(r => S(r!["repo"]))), "o/new o/r", "the fresh list");
        Check(One("SELECT COUNT(*) FROM sessions") is 1L, "replaced, not added");
        Config.Repos.TryRemove("o/new", out _);
        Auth.Exchange = exchange;
        var me = Get("/api/me");
        csrf = S(me["csrf"]);
        Check(S(me["login"]) == "alice" && csrf != "" && S(me["app"]) == "rookery-gha" && S(me["agent"]) == Config.AgentUser, "me");
        var repo = Get("/api/repos")["repos"]![0]!;
        repo.AsObject().Remove("run_cap");
        repo.AsObject().Remove("usd_cap");
        Is(repo, """{"repo": "o/r", "base": "main", "runs": 0, "usd": 0.0}""", "a repo");
    }

    private static void Runs()
    {
        foreach (var repo in new[] { "o/r", "o/other" })
        {
            Db.Begin(new(repo, 4, ".", "main"), "plan", "Add a thing");
            Db.Step(repo, "phase", ("label", "rookery:planning"));
            Db.Step(repo, "task", ("i", 9), ("of", 12), ("text", "wire it"));
            Db.Step(repo, "claude", ("key", "task-8"), ("status", "failed"), ("usd", 0.25));
            Db.Step(repo, "error", ("message", "task 9 (wire it) reported failed"), ("trace", "/srv/secret"));
            Db.Finish(repo, "failed");
        }
        var (mine, theirs) = (One("SELECT id FROM jobs WHERE repo = 'o/r'"), One("SELECT id FROM jobs WHERE repo = 'o/other'"));
        var listed = Get("/api/runs")["runs"]!.AsArray();
        Check(listed.Count == 1, "only visible repos'");
        var run = listed[0]!;
        Check(run["started"]!.GetValue<double>() > 1e9 && run["ended"]!.GetValue<double>() >= run["started"]!.GetValue<double>(), "its times");
        run.AsObject().Remove("started");
        run.AsObject().Remove("ended");
        Is(run, $$"""{"id": {{mine}}, "repo": "o/r", "n": 4, "act": "plan", "title": "Add a thing", "status": "failed", "task": {"i": 9, "of": 12, "text": "wire it"}, "usd": 0.25,"""
            + """ "error": "task 9 (wire it) reported failed", "phase": "rookery:planning"}""", "summed up from its steps");
        Equal(Get("/api/runs?repo=o/other")["runs"]!.AsArray().Count, 0, "asking for another tenant's");
        Equal(Get("/api/runs?repo=o%2Fr")["runs"]!.AsArray().Count, 1, "asking for one");
        Status(Req("GET", $"/api/runs/{theirs}", alice), 404, "another tenant's run looks like no run");
        Status(Req("GET", "/api/runs/99999999999999999999", alice), 404, "nor a number past a long");
        var one = Get($"/api/runs/{mine}");
        Equal(string.Join(' ', one["steps"]!.AsArray().Select(s => S(s!["what"]))), "phase task claude error", "every step");
        Check(S(one["steps"]![3]!["trace"]) == "/srv/secret", "a writer sees the trace");
        Check(!Text(Req("GET", $"/api/runs/{mine}", dave)).Contains("/srv/secret"), "a reader does not");
        // a later job on the issue has no title of its own
        Db.Begin(new("o/r", 4, ".", "main"), "implement");
        Db.Finish("o/r", "ok");
        Equal(S(Get("/api/runs")["runs"]![0]!["title"]), "Add a thing", "the issue's title");
        using var con = Db.Open();
        con.Exec("DELETE FROM jobs WHERE act = 'implement'");
    }

    // the view itself is SteeringTests'; here, whose it is
    private static void WorkflowRoute()
    {
        Status(Req("GET", "/api/repos/o/other/workflow", alice), 404, "another tenant's personas stay theirs");
        Status(Req("GET", "/api/repos/o/nope/workflow", alice), 404, "no such repo");
        Check(S(Get("/api/repos/o/r/workflow")["error"]).Contains("still cloning"), "not cloned yet");
    }

    private static void StatsTab()
    {
        Status(Req("GET", "/api/repos/o/r/stats"), 401, "a session first");
        Status(Req("GET", "/api/repos/o/other/stats", alice), 404, "another tenant's numbers are theirs");
        Status(Req("GET", "/api/repos/o/r/stats?days=7", alice), 400, "30, 90 or 365");
        Check(S(Get("/api/repos/o/r/stats")["error"]).Contains("still cloning"), "not cloned yet");

        var (up, now) = (Remote("o/r", []), Db.Now);
        void Commit(string who, double ago, params (string File, string Text)[] files)
        {
            foreach (var (file, text) in files)
                Py.WriteText(Path.Combine(up, file), text);
            Git(up, "add", "-A");
            var date = $"@{(long)(now - ago * 86400)} +0000";
            Real(["git", "-c", $"user.name={who}", "-c", "user.email=who@example.com", "commit", "-qm", "c"], cwd: up,
                env: new Dictionary<string, string> { ["GIT_AUTHOR_DATE"] = date, ["GIT_COMMITTER_DATE"] = date });
            Git(up, "push", "-qf", "origin", "HEAD:main");
        }
        Git(up, "checkout", "-q", "--orphan", "fresh");   // without Remote()'s first commit, made today
        Commit("carl", 100, ("c.py", "1\n2\n3\n4\n5\n"));
        Commit("ann", 20, ("a.py", "1\n2\n"));
        Commit("bob", 10, ("b.py", "x\n"), ("logo.png", "\0\u0001\u0002bin"));
        Commit("ann", 1, ("a.py", "1\n2\n3\n4\n"));

        void Job(string act, params (string What, string Key, JsonNode Value)[] steps)
        {
            Db.Begin(new("o/r", 5, ".", "main"), act);
            foreach (var (what, key, value) in steps)
                Db.Step("o/r", what, (key, value));
            Db.Finish("o/r", "ok");
        }
        Job("implement", ("claude", "usd", 1.0), ("pr", "url", "u/9"), ("pr", "url", "u/9"));
        Job("pr-review", ("posted", "verdict", "safe-to-merge"));
        using (var con = Db.Open())
        {
            var old = con.Rows("INSERT INTO jobs (repo, n, act, started, status) VALUES ('o/r', 1, 'plan', $1, 'ok') RETURNING id", now - 200 * 86400)[0][0];
            con.Exec("INSERT INTO steps VALUES ($1, 0, 'claude', '{\"usd\": 9}')", old);
        }
        var asked = new List<string>();
        GitHub.Token = _ => "t";
        GitHub.Gh = (_, args, _, _) =>
        {
            asked.Add(string.Join(' ', args));
            return args.Contains("--author") ? """[{"additions": 4, "deletions": 1}]""" : "[" + string.Join(", ", Enumerable.Repeat("""{"additions": 4, "deletions": 1}""", 4)) + "]";
        };
        GitHub.Api = (_, path, _, _) => path == "/repos/o/r" ? Py.Loads("""{"stargazers_count": 3, "forks_count": 1, "open_issues_count": 2}""")! : throw new HttpRequestException("rate limited");
        var clock = Stats.Clock;
        Stats.Clock = () => now;

        var raw = Req("GET", "/api/repos/o/r/stats", alice);
        Check(raw.Status == 200 && !Text(raw).Contains("example.com"), "names only, never emails");
        var st = Body(raw);
        string Pick(JsonNode of, params string[] keys) => string.Join(' ', keys.Select(k => Dump(of[k])));
        Equal(Pick(st, "days", "commits", "authors", "added", "removed", "unit"), "30 3 2 5 0 \"week\"", "the window");
        Equal(string.Join(' ', st["trend"]!.AsArray().Select(t => Dump(t!["commits"]))), "0 0 1 1 1", "five weeks");
        Equal(string.Join(' ', st["top_authors"]!.AsArray().Select(a => $"{a!["name"]}:{a["commits"]}")), "ann:2 bob:1", "authors");
        Equal(string.Join(' ', st["top_files"]!.AsArray().Select(f => $"{f!["path"]}:{f["churn"]}")), "a.py:4 b.py:1 logo.png:0", "a binary file counts 0 lines");
        Is(st["rookery"], """{"runs": {"failed": 1, "ok": 2}, "issues": 1, "prs": 1, "reviews": 1, "verdicts": {"safe-to-merge": 1}, "usd": 1.25, "per_pr": 1.25}""", "the run log's part");
        Is(st["facts"], """{"stars": 3, "forks": 1, "open_issues": 2}""", "GitHub's part");
        Check(st.AsObject().ContainsKey("languages") && st["languages"] is null, "a failing call leaves its part null");
        Is(st["bot"], """{"merged": 4, "prs": 1, "lines": 5, "pr_share": 0.25, "line_share": 1.0}""", "the bot's share");
        Check(asked.Count == 2 && asked[0].Contains("merged:>=") && asked[1].EndsWith("--author app/rookery-gha"), "two searches");
        Commit("ann", 0.5, ("a.py", "1\n"));
        Check(Dump(Get("/api/repos/o/r/stats")["commits"]) == "3" && asked.Count == 2, "cached: no fetch, no second round of GitHub calls");
        var year = Get("/api/repos/o/r/stats?days=365");
        Equal(Pick(year, "commits", "authors", "unit") + " " + year["trend"]!.AsArray().Count, "5 3 \"month\" 12", "a year");
        Stats.Clock = () => now + 301;
        GitHub.Gh = (_, _, _, _) => throw new RookeryException("gh down");
        st = Get("/api/repos/o/r/stats");
        Check(Dump(st["commits"]) == "4" && st["bot"] is null, "past the cache: fetched again, and no bot share is still a page");
        Stats.Clock = clock;
    }

    private static void ConfigEdits()
    {
        var asked = new List<string>();
        Steering.Propose = (repo, files, by) =>
        {
            asked.Add($"{repo} {by} {string.Join(' ', files.Select(f => $"{f.Key}={f.Value ?? "null"}"))}");
            return "https://github.com/o/r/pull/9";
        };
        static Reply Edit(string repo, string data, string? sid = null) => Req("POST", $"/api/repos/{repo}/config", sid ?? alice, sid is null ? csrf : CsrfOf(sid), data);
        const string Good = """{"files": {"workflow.json": "{}", "agents/x.md": null}}""";
        Status(Req("POST", "/api/repos/o/r/config", alice, data: Good), 403, "no CSRF token");
        Status(Edit("o/other", Good), 404, "another tenant's repo is no repo");
        foreach (var bad in new[] { """{"files": ["workflow.json"]}""", """{"files": {"x": 1}}""", "{}", "[]", "not json", "\"\\ud800\"" })
            Status(Edit("o/r", bad), 400, bad);
        Status(Edit("o/r", Good, dave), 403, "seeing is not steering");
        Equal(asked.Count, 0, "nothing opened");
        var made = Edit("o/r", Good);
        Check(made.Status == 201 && S(Body(made)["url"]).EndsWith("/pull/9"), "a PR");
        Equal(string.Join('|', asked), "o/r alice workflow.json={} agents/x.md=null", "with these files");
        Steering.Propose = (_, _, _) => throw new RookeryException("`plan` names the agent `ghost`");
        var refused = Edit("o/r", Good);
        Check(refused.Status == 422 && S(Body(refused)["error"]).Contains("ghost"), "the check's own words");
    }

    // kept here, not in the repo, so no PR
    private static void Settings()
    {
        static Reply Put(string repo, string data, string? sid = null) => Req("POST", $"/api/repos/{repo}/settings", sid ?? alice, sid is null ? csrf : CsrfOf(sid), data);
        Is(Get("/api/repos/o/r/settings"), """{"local_plans": true, "review_prs": false}""", "the defaults");
        Status(Req("GET", "/api/repos/o/other/settings", alice), 404, "another tenant's");
        Status(Put("o/other", """{"review_prs": true}"""), 404, "nor set");
        Status(Req("POST", "/api/repos/o/r/settings", alice, data: """{"review_prs": true}"""), 403, "no CSRF token");
        Status(Put("o/r", """{"review_prs": true}""", dave), 403, "seeing is not steering");
        foreach (var bad in new[] { "{}", """{"review_prs": 1}""", """{"review_prs": null}""", """{"plans": true}""", """["review_prs"]""", "" })
            Status(Put("o/r", bad), 400, bad);
        Is(Body(Put("o/r", """{"review_prs": true}""")), """{"local_plans": true, "review_prs": true}""", "one on");
        Is(Body(Put("o/r", """{"local_plans": false}""")), """{"local_plans": false, "review_prs": true}""", "one key changes one setting");
        Check(Db.RepoSettings("o/r") == new RepoSettings(false, true), "as a job reads them");
        Setting("repo:o/r", null);
    }

    private static void Skills()
    {
        var all = Get("/api/skills")["skills"]!.AsArray().ToDictionary(s => S(s!["name"]), s => s!);
        Equal(string.Join(' ', all.Keys), "changelog repo-recon security-review systematic-debugging verification-before-completion", "the catalog");
        string Of(string name, string key) => S(all[name][key]);
        Check(Of("security-review", "slot") == "check" && Of("changelog", "source") == "ours" && Of("repo-recon", "slot") == "plan", "the README's table");
        Check(all["changelog"]["url"] is null, "ours has no link");
        Equal(Of("systematic-debugging", "source"), "obra/superpowers@8ca22db", "\"same\" repeats the row above");
        Check(Of("systematic-debugging", "url").StartsWith("https://github.com/obra/superpowers/tree/8ca22db"), "and its link");
        Check(all.Values.All(s => S(s["description"]) != ""), "each described");
    }

    private static void Notes()
    {
        const string Url = "/api/repos/o/r/memory";
        Status(Req("GET", "/api/repos/o/other/memory", alice), 404, "another tenant's notes");
        Is(Get(Url), """{"repo": "o/r", "enabled": true, "notes": "", "chars": 0, "cap": 8000, "run": null}""", "none yet");
        Directory.CreateDirectory(Path.GetDirectoryName(Config.MemoryFile("o/r"))!);
        Py.WriteText(Config.MemoryFile("o/r"), "- build: make");
        Db.Begin(new("o/r", 4, ".", "main"), "memory");
        Db.Step("o/r", "remembered", ("chars", 13));
        Db.Finish("o/r", "ok");
        var got = Get(Url);
        Check(S(got["notes"]) == "- build: make" && Dump(got["chars"]) == "13" && got["run"]!["id"]!.GetValue<long>() > 0 && got["run"]!["at"] is not null, "the notes and their run");
        Status(Req("DELETE", Url, alice), 403, "no CSRF token");
        Status(Req("DELETE", "/api/repos/o/other/memory", alice, csrf), 404, "another tenant's");
        Status(Req("DELETE", Url, dave, CsrfOf(dave)), 403, "seeing is not steering");
        Check(File.Exists(Config.MemoryFile("o/r")), "still there");
        Status(Req("DELETE", Url, alice, csrf), 204, "cleared");
        Check(!File.Exists(Config.MemoryFile("o/r")) && Get(Url)["run"] is null, "gone");
    }

    // anyone not in ADMINS, signed in or not, finds no such endpoint
    private static void AdminPage()
    {
        var admins = Config.Admins;
        Config.Admins = ["alice"];
        const string Claude = """{"owner": null, "provider": "claude"}""";
        Status(Req("GET", "/api/admin"), 404, "signed out: a 404, not a 401");
        Status(Req("GET", "/api/admin", dave), 404, "signed in");
        Status(Req("POST", "/api/admin/provider", dave, CsrfOf(dave), Claude), 404, "nor set");
        Status(Req("POST", "/api/admin/provider", alice, data: Claude), 403, "no CSRF token");
        static Reply Put(string data) => Req("POST", "/api/admin/provider", alice, csrf, data);
        static string On(string repo) => Providers.For(repo).Name;
        using (var con = Db.Open())
            con.Exec("INSERT INTO steps VALUES (1, 5, 'error', '{\"message\": \"m\", \"type\": \"KeyError\", \"frame\": \"Plan.cs:Run\", \"trace\": \"t\"}')");
        var view = Get("/api/admin");
        Is(view["failures"], """[{"job": 1, "at": 5.0, "repo": "o/r", "act": "plan", "type": "KeyError", "frame": "Plan.cs:Run", "message": "m", "trace": "t"}]""", "our own bugs only");
        Check(S(view["default"]) == "claude" && Dump(view["overrides"]) == "{}", "the default");
        Is(view["owners"], """[{"owner": "o", "repos": 2, "own": true, "key": null, "pick": null}]""", "owners");
        var keys = new Dictionary<string, string>(Config.Keys);
        foreach (var name in keys.Keys)
            Config.Keys[name] = "";   // whatever this box's .env has
        Is(Get("/api/admin")["providers"], """[{"name": "claude", "ready": true}, {"name": "anthropic", "ready": false, "key": "CLAUDE_API_KEY"}, """
            + """{"name": "deepseek", "ready": false, "key": "DEEPSEEK_API_KEY"}, {"name": "glm", "ready": false, "key": "ZAI_API_KEY"}]""", "providers, by their .env name");
        var user = view["users"]![0]!;
        Equal(string.Join(' ', new[] { "login", "logins", "first", "live", "repos" }.Select(k => Dump(user[k]))), "\"alice\" 2 1.0 true 1",
            "a second sign-in adds to logins and keeps first; repos counts the served ones");
        Status(Put("""{"owner": null, "provider": "glm"}"""), 422, "no key in .env, no setting");
        Status(Put("""{"owner": "acme", "provider": "nope"}"""), 422, "unknown");
        foreach (var bad in new[] { """{"owner": "o/x", "provider": "claude"}""", """{"owner": null, "provider": null}""", """{"provider": "claude"}""",
            """{"owner": "acme"}""", """{"owner": "acme", "provider": ["glm"]}""", """{"owner": 1, "provider": "glm"}""", """["acme"]""" })
            Status(Put(bad), 400, bad);
        Config.Keys["glm"] = "k";
        view = Body(Put("""{"owner": "acme", "provider": "glm"}"""));
        Check(Dump(view["overrides"]) == """{"acme": "glm"}""" && On("acme/x") == "glm" && On("o/r") == "claude", "one owner's override");
        Check(Dump(view["owners"]).Contains("""{"owner": "acme", "repos": 0, "own": false, "key": null, "pick": null}"""), "shown with no repo served");
        Check(S(Body(Put("""{"owner": null, "provider": "glm"}"""))["default"]) == "glm" && On("o/r") == "glm", "the default");
        Is(Body(Put("""{"owner": "acme", "provider": null}"""))["overrides"], "{}", "dropped");
        var refused = Put("""{"owner": "acme", "provider": "claude"}""");
        Check(refused.Status == 422 && S(Body(refused)["error"]).Contains("OWN"), "the subscription is not for acme");
        Is(Body(Put("""{"owner": "O", "provider": "claude"}"""))["overrides"], """{"O": "claude"}""", "o is in OWN");
        Put("""{"owner": "O", "provider": null}""");
        Equal(S(Body(Put(Claude))["default"]), "claude", "the default may stay claude");
        var installed = Providers.Installed;
        Reply Run(string data) => Req("POST", "/api/admin/harness", alice, csrf, data);
        Providers.Installed = h => h == "claude";
        Status(Run("""{"owner": null, "harness": "copilot"}"""), 422, "not on this box");
        Providers.Installed = h => h != "opencode";
        Status(Run("""{"owner": null, "harness": "codex"}"""), 422, "unknown");
        Status(Run("""{"owner": null, "harness": null}"""), 400, "the default is never dropped");
        Status(Req("POST", "/api/admin/harness", dave, CsrfOf(dave), """{"owner": null, "harness": "copilot"}"""), 404, "the admin only");
        Run("""{"owner": "acme", "harness": "claude"}""");
        view = Body(Run("""{"owner": null, "harness": "copilot"}"""));
        Is(view["harness"], """{"default": "copilot", "installed": ["claude", "copilot"], "overrides": {"acme": "claude"}}""", "the harness, default and one owner's");
        Check(Dump(view["overrides"]) == "{}" && Dump(view["owners"]).Contains("\"acme\""), "not a provider, but its owner is shown");
        Run("""{"owner": "acme", "harness": null}""");
        Is(Body(Run("""{"owner": null, "harness": "claude"}"""))["harness"], """{"default": "claude", "installed": ["claude", "copilot"], "overrides": {}}""", "and back");
        Providers.Installed = installed;
        foreach (var (name, key) in keys)
            Config.Keys[name] = key;
        Config.Admins = [];
        Status(Req("GET", "/api/admin", alice), 404, "no longer an admin");
        Config.Admins = admins;
    }

    // only the account itself manages its keys, and a key never comes back out
    private static void Keys()
    {
        Config.Repos["alice/app"] = "main";
        var (secret, seen) = (Config.KeySecret, new List<string>());
        Reply K(string method, string path, string? data = null, string? sid = null)
        {
            var r = Req(method, path, sid ?? alice, sid is null ? csrf : CsrfOf(sid), data);
            seen.Add(Text(r));
            return r;
        }
        static string With(params (string Key, JsonNode? Value)[] over)
        {
            var d = new JsonObject { ["owner"] = "alice", ["provider"] = "deepseek", ["label"] = " main ", ["key"] = "sk-alice-0123456789abcdef" };
            foreach (var (key, value) in over)
                d[key] = value;
            return Dump(d);
        }
        static string On() => Providers.For("alice/app").Name;
        var installed = Providers.Installed;
        Providers.Installed = h => h != "opencode";
        Config.KeySecret = "";
        Is(Body(K("GET", "/api/keys")), """{"enabled": false, "owners": [{"owner": "alice", "fallback": null, "selected": null, "harness": null, "harness_default": "claude", "keys": []}], "providers": ["anthropic", "deepseek", "glm"], "harnesses": ["claude", "copilot"]}""",
            "never claude, never o's");
        Status(K("POST", "/api/keys", With()), 503, "no KEY_SECRET, no key");
        Config.KeySecret = "master-test";
        Status(Req("POST", "/api/keys", alice, data: With()), 403, "no CSRF token");
        foreach (var owner in new JsonNode?[] { "o", "Alice", "dave" })
            Status(K("POST", "/api/keys", With(("owner", owner))), 404, $"{owner}'s keys are not alice's");
        foreach (var owner in new JsonNode?[] { new JsonArray("alice"), null })
            Status(K("POST", "/api/keys", With(("owner", owner))), 400, "an owner is a name");
        foreach (var (key, value) in new (string, JsonNode?)[] { ("provider", "claude"), ("provider", "nope"), ("provider", null), ("label", new string('x', 41)), ("label", 3), ("label", null),
            ("key", "short"), ("key", "sk has spaces 0123456789"), ("key", new string('x', 301)), ("key", 1234567890123456789), ("key", "sk-0123456789abcdefghij\n") })
            Status(K("POST", "/api/keys", With((key, value))), 422, $"{key} {value}");
        var r = K("POST", "/api/keys", With());
        var mine = Body(r)["owners"]![0]!;
        var first = mine["keys"]![0]!["id"]!.GetValue<long>();
        Check(r.Status == 201 && mine["selected"]!.GetValue<long>() == first, "the first key is selected");
        mine["keys"]![0]!.AsObject().Remove("added");
        Is(mine["keys"]![0], $$"""{"id": {{first}}, "provider": "deepseek", "label": "main", "last4": "cdef", "by": "alice"}""", "what is shown of it");
        Equal(Providers.For("alice/app"), ("deepseek", first, "sk-alice-0123456789abcdef"), "what a job gets");
        mine = Body(K("POST", "/api/keys", With(("provider", "glm"), ("key", "zai-alice-0123456789abcd"))))["owners"]![0]!;
        Check(mine["selected"]!.GetValue<long>() == first, "a second key is not selected by itself");
        var second = mine["keys"]![1]!["id"]!.GetValue<long>();
        Check(K("POST", "/api/keys/select", $$"""{"owner": "alice", "id": {{second}} }""").Status == 200 && On() == "glm", "selected");
        // the harness: the owner's own choice, saved apart from the admin's override and stronger than it
        string Runs() => Providers.Harness("alice/app", "glm", Providers.For("alice/app").Id is not null);
        Reply Pick(string data, string? sid = null) => K("POST", "/api/keys/harness", data, sid);
        const string Copilot = """{"owner": "alice", "harness": "copilot"}""";
        Status(Req("POST", "/api/keys/harness", alice, data: Copilot), 403, "no CSRF token");
        Status(Pick(Copilot, dave), 404, "not dave's to set");
        Status(Pick("""{"owner": "o", "harness": "copilot"}"""), 404, "nor o's alice's");
        foreach (var d in new[] { """{"owner": "alice"}""", """{"harness": "copilot"}""", """{"owner": "alice", "harness": 1}""", "[]" })
            Status(Pick(d), 400, d);
        Status(Pick("""{"owner": "alice", "harness": "codex"}"""), 422, "unknown");
        Status(Pick("""{"owner": "alice", "harness": "opencode"}"""), 422, "not on this box");
        Setting("harness:alice", "claude");
        mine = Body(Pick(Copilot))["owners"]![0]!;
        Check(S(mine["harness"]) == "copilot" && S(mine["harness_default"]) == "claude" && Runs() == "copilot", "hers beats the admin's");
        var admins = Config.Admins;
        Config.Admins = ["alice"];
        Check(Dump(Get("/api/admin")["owners"]).Contains("""{"owner": "alice", "repos": 1, "own": false, "key": "glm", "pick": "copilot"}"""), "the admin sees which provider and harness");
        Config.Admins = admins;
        Check(Body(Pick("""{"owner": "alice", "harness": null}"""))["owners"]![0]!["harness"] is null && Runs() == "claude", "back to the default");
        Setting("harness:alice", null);
        Pick(Copilot);
        foreach (var d in new[] { """{"owner": "alice", "id": 999}""", """{"owner": "alice", "id": true}""", $$"""{"owner": "alice", "id": "{{first}}"}""", """{"owner": "o", "id": null}""" })
            Status(K("POST", "/api/keys/select", d), 404, d);
        Status(K("DELETE", $"/api/keys/{second}", sid: dave), 404, "someone else's key is no key");
        Status(K("POST", "/api/keys/select", """{"owner": "alice", "id": null}""", dave), 404, "nor theirs to select");
        Is(Body(K("GET", "/api/keys", sid: dave))["owners"], "[]", "dave has none");
        Check(K("DELETE", $"/api/keys/{second}").Status == 200 && Body(K("GET", "/api/keys"))["owners"]![0]!["selected"] is null, "the selected key removed");
        Throws<NoKeyException>(() => On(), "no API key", "alice is not in OWN, so nothing runs");
        Setting("provider:alice", "deepseek");
        Equal(Runs(), "claude", "without a key of hers, her choice says nothing");
        Setting("provider:alice", null);
        Setting("pick:alice", null);
        Check(K("POST", "/api/keys/select", $$"""{"owner": "alice", "id": {{first}} }""").Status == 200 && On() == "deepseek", "the other one");
        Status(K("POST", "/api/keys/select", """{"owner": "alice", "id": null}"""), 200, "none");
        Throws<NoKeyException>(() => On(), "no API key", "none selected");
        using (var con = Db.Open())
        {
            seen.AddRange(con.Rows("SELECT * FROM keys").Concat(con.Rows("SELECT * FROM settings")).Select(row => string.Join(' ', row)));
            con.Exec("DELETE FROM keys");
        }
        Check(!seen.Any(x => x.Contains("0123456789")), "no key in any response or at rest");
        Config.Repos.TryRemove("alice/app", out _);
        Config.KeySecret = secret;
        Providers.Installed = installed;
    }

    private static void SignOut()
    {
        Status(Req("POST", "/auth/logout", alice), 403, "no CSRF token");
        Status(Req("POST", "/auth/logout", alice, "wrong"), 403, "a wrong one");
        Status(Req("POST", "/auth/logout", alice, csrf), 204, "signed out");
        Status(Req("GET", "/api/me", alice), 401, "on the server too");
        alice = Auth.NewSession("alice", ["o/r"]);
        using var con = Db.Open();
        con.Exec("UPDATE sessions SET expires = 1");
        Status(Req("GET", "/api/me", alice), 401, "expired");
        alice = Auth.NewSession("alice", ["o/r"]);
        Check(One("SELECT COUNT(*) FROM sessions") is 1L, "and swept");
        Status(Req("GET", "/api/nope", alice), 404, "no such endpoint");
        Status(Req("PUT", "/api/me", alice), 403, "nor any other method without the token");
    }

    private static void Pages()
    {
        var home = Req("GET", "/");
        Check(home.Status == 200 && Header(home, "Content-Type") == "text/html" && Text(home).Contains("class=\"hero\""), "/ is the landing page");
        foreach (var (file, type) in new[] { ("styles.css", "text/css"), ("flow.js", "text/javascript"), ("favicon.png", "image/png"), ("rookery.jpg", "image/jpeg"), ("portal.html?x=1#keys", "text/html") })
            Check(Req("GET", "/" + file) is { Status: 200 } r && Header(r, "Content-Type") == type, file);
        foreach (var bad in new[] { "/CLAUDE.md", "/../CLAUDE.md", "/%2e%2e/CLAUDE.md", "/.env", "/ui/portal.html", "/..\\CLAUDE.md", "/docs/../CLAUDE.md", "/docs/%2e%2e/CLAUDE.md",
            "/docs/..%2fCLAUDE.md", "/docs/nope.md", "/docs/overview.html", "/docs/", "/docs/nope", "/portal.html\n", "" })
            Status(Req("GET", bad), 404, "outside: " + bad);
        Status(Req("POST", "/styles.css"), 404, "GET only");
        var md = Req("GET", "/docs/overview.md");
        Check(md.Status == 200 && Text(md).Contains("# Overview"), "the markdown");
        var names = Regex.Matches(File.ReadAllText(Path.Combine(Home, "ui", "docs.html")), "\\[\"([\\w-]+)\", \"").Select(m => m.Groups[1].Value).ToList();
        var map = Text(Req("GET", "/sitemap.xml"));
        Check(names.Count > 5, "the menu");
        foreach (var name in names)
            Check(Req("GET", $"/docs/{name}.md").Status == 200 && map.Contains($"<loc>{Config.PublicUrl}/docs/{name}</loc>"), "listed: " + name);
        // each docs page is its own URL with its own title, canonical link and text; old links redirect
        var page = Req("GET", "/docs/workflow");
        var html = Text(page);
        Check(page.Status == 200 && html.Contains("<title>Rookery — Workflow</title>"), "its title");
        Check(html.Contains($"<link rel=\"canonical\" href=\"{Config.PublicUrl}/docs/workflow\">") && html.Contains("# Workflow"), "its URL and text");
        Check(!Regex.IsMatch(html, "%(TITLE|DESC|URL|MD)%") && Regex.IsMatch(html, "name=\"description\" content=\"[^\"]{20,160}\""), "its description");
        Check(Req("GET", "/docs.html").Status == 301 && Header(Req("GET", "/docs"), "Location") == "/docs/overview", "old links");
        Check(Text(Req("GET", "/robots.txt")).Contains("Sitemap: "), "robots");
        Check(Req("GET", "/healthz") is { Status: 200 } ok && Text(ok) == "ok", "a bare ok");
        Status(Req("POST", "/healthz"), 404, "GET only");
        var install = Req("GET", "/install");
        Check(install.Status == 302 && Header(install, "Location") == "https://github.com/apps/rookery-gha/installations/new", "this instance's own App");
        Status(Req("POST", "/install"), 404, "GET only");
    }

    // kills the running claude, refuses the next call, and ends like any failure
    private static void Cancel()
    {
        var said = new List<string>();
        GitHub.LabelsOf = (_, _) => ["rookery:awaiting-approval"];
        GitHub.Comment = (_, body) => said.Add(body);
        GitHub.CanWrite = (_, user) => user == "bob";
        Flows.Submit = _ => { };
        var (bob, carol) = (Auth.NewSession("bob", ["o/r"]), Auth.NewSession("carol", ["o/r"]));
        Db.Begin(new("o/r", 6, ".", "main"), "implement");
        var job = Shell.Active["o/r"].Id;
        var clock = Stopwatch.StartNew();
        string? end = null;
        var worker = new Thread(() =>
        {
            try
            {
                Shell.Sh(Child.Args("sleep"), track: "o/r");
            }
            catch (RookeryException e)
            {
                end = e.Message;
            }
        });
        worker.Start();
        while (Shell.Active["o/r"].Proc is null && clock.Elapsed.TotalSeconds < 10)
            Thread.Sleep(10);
        string Url(long id) => $"/api/runs/{id}/cancel";
        Status(Req("POST", Url(job), bob), 403, "no CSRF token");
        Status(Req("POST", Url(job), carol, CsrfOf(carol)), 403, "seeing is not steering");
        Status(Req("POST", Url(job + 1), bob, CsrfOf(bob)), 404, "no such run");
        Status(Req("GET", Url(job), bob), 404, "POST only");
        Status(Req("POST", Url(job), bob, CsrfOf(bob)), 202, "cancelled");
        Check(worker.Join(10_000) && end is not null, "killed, not waited out");
        Throws(() => Db.CheckCaps("o/r"), "Cancelled from the Rookery UI by @bob.", "the next claude call never starts");
        Db.Finish("o/r", "cancelled");
        Equal(S(Get($"/api/runs/{job}", bob)["status"]), "cancelled", "the log");
        Status(Req("POST", Url(job), bob, CsrfOf(bob)), 409, "no longer running");
    }

    // what Server adds: the cookie, the token and the body reach Route(), both cookies come back
    private static void Socket()
    {
        using var app = Server.Listen("127.0.0.1", 0);
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
        GitHub.CanWrite = (_, user) => user == "alice";
        HttpResponseMessage Send(string method, string path, string? token = null)
        {
            var rq = new HttpRequestMessage(new(method), path);
            rq.Headers.Add("Cookie", $"a=b; rookery_session={alice}");
            if (token is not null)
                rq.Headers.Add("X-CSRF-Token", token);
            if (method == "POST")
                rq.Content = new StringContent("""{"review_prs": true}""");
            return http.Send(rq);
        }
        alice = Auth.NewSession("alice", ["o/r"]);
        csrf = CsrfOf(alice);
        const string Url = "/api/repos/o/r/settings";
        Check((int)Send("POST", Url).StatusCode == 403 && (int)Send("POST", Url, csrf).StatusCode == 200 && Db.RepoSettings("o/r").ReviewPrs, "a POST");
        Check((int)Send("DELETE", "/api/repos/o/r/memory", csrf).StatusCode == 204, "a DELETE");
        var signIn = http.Send(new(HttpMethod.Get, "/auth/login"));
        Check(signIn.StatusCode == System.Net.HttpStatusCode.Found && signIn.Headers.GetValues("Set-Cookie").Single().StartsWith("rookery_state="), "a redirect and its cookie");
        var ended = Send("POST", "/auth/logout", csrf);
        Check((int)ended.StatusCode == 204 && ended.Headers.GetValues("Set-Cookie").Single().Contains("Max-Age=0"), "signed out");
        var home = Send("GET", "/");
        Check(home.Content.Headers.ContentType!.ToString() == "text/html" && home.Headers.CacheControl!.NoCache, "a page");
        Setting("repo:o/r", null);
    }

    // no session, totals only
    private static void Pulse()
    {
        var (asked, clock, now) = (new List<string>(), Stats.Clock, Db.Now + 1e6);
        Stats.Clock = () => now;
        GitHub.Token = _ => "t";
        GitHub.Api = (_, path, _, _) =>
        {
            asked.Add(Uri.UnescapeDataString(path));
            return Py.Loads("""{"total_count": 7}""")!;
        };
        Config.Repos["p/x"] = "main";
        long Count(string what) => (long)One($"SELECT COUNT(*) FROM steps WHERE what = '{what}'")!;
        var (ticks, reviews) = (Count("tick"), Count("posted"));
        Db.Begin(new("o/r", 90, ".", "main"), "implement");
        foreach (var what in new[] { "tick", "tick", "pr", "pr", "posted" })
            Db.Step("o/r", what, ("url", "u/9"));
        Db.Finish("o/r", "ok");
        var p = Body(Req("GET", "/api/pulse"));
        long N(string key) => p[key]!.GetValue<long>();
        Equal(string.Join('|', asked.Select(a => a[(a.IndexOf("author:") + 7)..]).Order()), "app/rookery-gha user:o|app/rookery-gha user:p", "one search per owner");
        Check(N("merged") == 14 && N("tasks") == ticks + 2 && N("reviews") == reviews + 1 && N("prs") == 1, Dump(p));
        Check(N("agents") == 4 && N("skills") == 5 && N("repos") == 3 && N("providers") == 4, Dump(p));
        Check(!p.AsObject().Any(x => x.Key is "repo" or "title" or "login" or "usd" || x.Value!.GetValueKind() != System.Text.Json.JsonValueKind.Number), "nothing that names a tenant");
        Req("GET", "/api/pulse");
        Equal(asked.Count, 2, "cached");
        now += 3601;
        GitHub.Api = (_, _, _, _) => throw new HttpRequestException("down");
        Equal(Dump(Body(Req("GET", "/api/pulse"))["merged"]), "14", "a failed search keeps the last count");
        Stats.Clock = clock;
    }
}
