using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>JSON for ui/portal.html and ui/admin.html. Someone else's repo, run or key is a 404, and so is every admin route
/// to anyone not in ADMINS. What steers a repo needs CanWrite(). There is no approve here, by design.</summary>
public static partial class Api
{
    private const string Job = "SELECT id, repo, n, act, COALESCE(title, (SELECT title FROM jobs t WHERE t.repo = j.repo "
        + "AND t.n = j.n AND t.title IS NOT NULL ORDER BY t.id DESC LIMIT 1)), started, ended, status FROM jobs j";

    private static Reply NoEndpoint => Error(404, "no such endpoint");

    [GeneratedRegex(@"^/api/repos/([\w.-]+/[\w.-]+)/(\w+)\z")]
    private static partial Regex RepoPath { get; }

    [GeneratedRegex(@"^/api/runs/([0-9]{1,18})(/cancel)?\z")]
    private static partial Regex RunPath { get; }

    [GeneratedRegex(@"^/api/keys/([0-9]{1,18})\z")]
    private static partial Regex KeyPath { get; }

    [GeneratedRegex(@"^[\w.-]+\z")]
    private static partial Regex Owner { get; }

    [GeneratedRegex(@"^[\x21-\x7e]{20,300}\z")]
    private static partial Regex Key { get; }

    [GeneratedRegex(@"^\| `([\w-]+)` \| (\w+) \| (.+?) \|$", RegexOptions.Multiline)]
    private static partial Regex CatalogRow { get; }

    [GeneratedRegex(@"\[([^]]+)]\((https://[^)]+)\)")]
    private static partial Regex Link { get; }

    /// <summary>/api/* and /auth/logout: a session first, and its CSRF token for anything that changes something.</summary>
    public static Reply Route(string method, string url, string cookies, string csrf, byte[] body)
    {
        var (path, session) = (url.Split('?')[0], Auth.Session(cookies));
        if (path.StartsWith("/api/admin", StringComparison.Ordinal) && session?.IsAdmin != true)
            return NoEndpoint;   // not even "sign in": the page is unlinked
        if (session is not { } s)
            return Error(401, "not signed in");
        if (method != "GET" && !Auth.Same(csrf, s.Csrf))
            return Error(403, "missing or wrong X-CSRF-Token");
        if (RepoPath.Match(path) is { Success: true } r)
            return ForRepo(method, r.Groups[1].Value, r.Groups[2].Value, url, s, body);
        if (RunPath.Match(path) is { Success: true } j)
            return ForRun(method, long.Parse(j.Groups[1].Value, CultureInfo.InvariantCulture), j.Groups[2].Success, s);
        if (method == "DELETE" && KeyPath.Match(path) is { Success: true } k)
            return RemoveKey(s.Login, long.Parse(k.Groups[1].Value, CultureInfo.InvariantCulture));
        return (method, path) switch
        {
            ("POST", "/auth/logout") => Auth.Logout(s),
            ("GET", "/api/me") => Reply.Json(200, new JsonObject
            {
                ["login"] = s.Login,
                ["csrf"] = s.Csrf,
                ["app"] = Config.Me.Replace("[bot]", ""),
                ["agent"] = Config.AgentUser,
            }),
            ("GET", "/api/repos") => Reply.Json(200, ReposOf(s)),
            ("GET", "/api/runs") => Reply.Json(200, new JsonObject { ["runs"] = Runs(s, Web.Query(url, "repo")) }),
            ("GET", "/api/skills") => Reply.Json(200, new JsonObject { ["skills"] = Catalog() }),
            ("GET", "/api/admin") => Reply.Json(200, Admin()),
            ("POST", "/api/admin/provider") => SetFor("provider", s.Login, Read(body)),
            ("POST", "/api/admin/harness") => SetFor("harness", s.Login, Read(body)),
            ("GET", "/api/keys") => Reply.Json(200, Keys(s.Login)),
            ("POST", "/api/keys") => AddKey(s.Login, Read(body)),
            ("POST", "/api/keys/select") => SelectKey(s.Login, Read(body)),
            ("POST", "/api/keys/harness") => PickHarness(s.Login, Read(body)),
            _ => NoEndpoint,
        };
    }

    /// <summary>The catalog's skills/&lt;name&gt;/SKILL.md, by name.</summary>
    public static IEnumerable<string> SkillFiles() => Directory.GetDirectories(Path.Combine(Config.Here, "skills"))
        .Select(d => Path.Combine(d, "SKILL.md")).Where(File.Exists).Order(StringComparer.Ordinal);

    private static Reply Error(int status, string message) => Reply.Json(status, new JsonObject { ["error"] = message });

    private static Reply ForRepo(string method, string repo, string what, string url, Session s, byte[] body)
    {
        if (!s.Visible.Contains(repo))
            return Error(404, "no such repo");
        // seeing a repo is not steering it: these need what `approve` needs
        Reply? Refused(string doing) => GitHub.CanWrite(repo, s.Login) ? null : Error(403, $"{doing} needs write access to {repo}");
        switch (method, what)
        {
            case ("GET", "workflow"):
                return Reply.Json(200, Web.Workflow(s.Visible, repo));
            case ("GET", "stats"):
                var days = Web.Query(url, "days") ?? "30";
                return days is "30" or "90" or "365" ? Reply.Json(200, Stats.Repo(repo, int.Parse(days, CultureInfo.InvariantCulture)))
                    : Error(400, "days: 30, 90 or 365");
            case ("POST", "config"):
                return Refused("changing the config") ?? Propose(repo, s.Login, Read(body));
            case ("GET", "settings"):
                return Reply.Json(200, Settings(repo));
            case ("POST", "settings"):
                return Refused("changing the settings") ?? Set(repo, s.Login, Read(body));
            case ("GET", "memory"):
                return Reply.Json(200, Memory(repo));
            case ("DELETE", "memory"):
                if (Refused("clearing the notes") is { } no)
                    return no;
                if (File.Exists(Config.MemoryFile(repo)))
                    File.Delete(Config.MemoryFile(repo));
                Shell.Log($"{repo} notes cleared by {s.Login}");
                return new(204, [], []);
            default:
                return NoEndpoint;
        }
    }

    // what steers a repo is changed only by a PR its writers merge
    private static Reply Propose(string repo, string login, JsonObject? asked)
    {
        if (asked?["files"] is not JsonObject given || !given.All(f => f.Value is null || Text(f.Value) is not null))
            return Error(400, """expected {"files": {"<path>": "<text>" or null}}""");
        try
        {
            return Reply.Json(201, new JsonObject { ["url"] = Steering.Propose(repo, new(given.Select(f => KeyValuePair.Create(f.Key, Text(f.Value)))), login) });
        }
        catch (Exception e)   // the check the next job would fail, or git/gh saying no
        {
            return Error(422, e.Message);
        }
    }

    private static JsonObject Settings(string repo) => JsonSerializer.SerializeToNode(Db.RepoSettings(repo), Config.Json)!.AsObject();

    private static Reply Set(string repo, string login, JsonObject? asked)
    {
        var all = Settings(repo);
        if (asked is null || asked.Count == 0 || !asked.All(a => all.ContainsKey(a.Key) && a.Value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False))
            return Error(400, "expected one or more of " + string.Join(", ", all.Select(a => $"\"{a.Key}\": true or false")));
        foreach (var (key, value) in asked)
            all[key] = value!.DeepClone();
        Save($"repo:{repo}", Py.Dumps(all));
        Shell.Log($"{repo} settings {Py.Dumps(asked)} by {login}");
        return Reply.Json(200, all);
    }

    // the notes, their size, and the run that last wrote them
    private static JsonObject Memory(string repo)
    {
        var notes = File.Exists(Config.MemoryFile(repo)) ? Py.ReadText(Config.MemoryFile(repo)) : "";
        using var con = Db.Open();
        var last = con.Rows("SELECT j.id, j.ended FROM jobs j JOIN steps s ON s.job = j.id WHERE j.repo = $1 AND s.what = 'remembered' "
            + "ORDER BY j.id DESC LIMIT 1", repo);
        return new()
        {
            ["repo"] = repo,
            ["enabled"] = Config.Memory,
            ["notes"] = notes,
            ["chars"] = Py.Len(notes),
            ["cap"] = Config.Defaults.MemoryCap,
            ["run"] = notes != "" && last is [var row] ? new JsonObject { ["id"] = Value(row[0]), ["at"] = Value(row[1]) } : null,
        };
    }

    private static JsonObject ReposOf(Session s) => new()
    {
        ["repos"] = new JsonArray([.. s.Visible.Select(r =>
        {
            var (runs, usd) = Db.Usage(r);
            return new JsonObject
            {
                ["repo"] = r,
                ["base"] = Config.Repos.GetValueOrDefault(r),
                ["runs"] = runs,
                ["usd"] = Math.Round(usd, 4),
                ["run_cap"] = Config.RunCap,
                ["usd_cap"] = Config.UsdCap,
            };
        })]),
        ["paused"] = File.Exists(Config.Paused),
    };

    private static JsonArray Runs(Session s, string? repo)
    {
        using var con = Db.Open();
        var rows = con.Rows($"{Job} WHERE repo IN (SELECT value FROM json_each($1)) ORDER BY id DESC LIMIT 100",
            Py.Dumps(Py.List(s.Visible.Where(r => repo is null || r == repo))));
        var steps = con.Rows("SELECT job, what, detail FROM steps WHERE job IN (SELECT value FROM json_each($1)) ORDER BY rowid",
            $"[{string.Join(",", rows.Select(r => r[0]))}]").ToLookup(r => r[0], r => ((string)r[1]!, Detail(r[2])));
        return [.. rows.Select(r => Summary(r, steps[r[0]]))];
    }

    // null for someone else's: indistinguishable from no run
    private static JsonObject? Run(Session s, long job)
    {
        using var con = Db.Open();
        if (con.Rows($"{Job} WHERE id = $1", job) is not [var row] || !s.Visible.Contains((string)row[1]!))
            return null;
        var steps = con.Rows("SELECT at, what, detail FROM steps WHERE job = $1 ORDER BY rowid", job);
        var run = Summary(row, steps.Select(x => ((string)x[1]!, Detail(x[2]))));
        run["steps"] = new JsonArray([.. steps.Select(x =>
        {
            var step = new JsonObject { ["at"] = Value(x[0]), ["what"] = Value(x[1]) };
            foreach (var (key, value) in Detail(x[2]))
                step[key] = value?.DeepClone();
            return step;
        })]);
        return run;
    }

    // a job plus what its steps say: the task it reached, its cost, its last error, the last phase label it set
    private static JsonObject Summary(object?[] row, IEnumerable<(string What, JsonObject Detail)> steps)
    {
        string[] names = ["id", "repo", "n", "act", "title", "started", "ended", "status"];
        var run = new JsonObject(names.Select((name, i) => KeyValuePair.Create(name, Value(row[i])))) { ["task"] = null, ["usd"] = 0.0, ["error"] = null, ["phase"] = null };
        var usd = 0.0;
        foreach (var (what, d) in steps)
        {
            switch (what)
            {
                case "task":
                    run["task"] = d.DeepClone();
                    break;
                case "phase":
                    run["phase"] = d["label"]?.DeepClone();
                    break;
                case "claude":
                    run["usd"] = usd = Math.Round(usd + ((double?)d["usd"] ?? 0), 4);
                    break;
                case "error":
                    run["error"] = d["message"]?.DeepClone();
                    break;
            }
        }
        return run;
    }

    private static Reply ForRun(string method, long job, bool cancel, Session s)
    {
        if (method != (cancel ? "POST" : "GET"))
            return NoEndpoint;
        if (Run(s, job) is not { } run)
            return Error(404, "no such run");
        var repo = (string)run["repo"]!;
        if (cancel)
        {
            // seeing a repo is not steering it
            return !GitHub.CanWrite(repo, s.Login) ? Error(403, $"cancelling needs write access to {repo}")
                : Shell.Cancel(repo, job, s.Login) ? Reply.Json(202, new JsonObject { ["cancelled"] = job }) : Error(409, "that run is not running");
        }
        // a trace holds worktree paths and the tenant's git/gh stderr: for its writers only
        var traced = run["steps"]!.AsArray().Select(x => x!.AsObject()).Where(x => x.ContainsKey("trace")).ToList();
        if (traced.Count > 0 && !GitHub.CanWrite(repo, s.Login))
            traced.ForEach(x => x.Remove("trace"));
        return Reply.Json(200, run);
    }

    // skills/: each one's description, plus slot and source from the README's table, where the pinned upstream commit is
    // written down. "same" repeats the row above
    private static JsonArray Catalog()
    {
        var (table, source) = (new Dictionary<string, (string Slot, string Source, string? Url)>(), "");
        foreach (Match m in CatalogRow.Matches(Py.ReadText(Path.Combine(Config.Here, "skills", "README.md"))))
        {
            source = m.Groups[3].Value == "same" ? source : m.Groups[3].Value;
            var link = Link.Match(source);
            table[m.Groups[1].Value] = (m.Groups[2].Value, link.Success ? link.Groups[1].Value : source, link.Success ? link.Groups[2].Value : null);
        }
        return [.. SkillFiles().Select(file =>
        {
            var name = Path.GetFileName(Path.GetDirectoryName(file))!;
            var row = table.GetValueOrDefault(name);
            return new JsonObject
            {
                ["name"] = name,
                ["slot"] = row.Slot,
                ["source"] = row.Source,
                ["url"] = row.Url,
                ["description"] = Steering.Frontmatter(file, Config.Defaults.SkillKeys, name).GetValueOrDefault("description", ""),
            };
        })];
    }

    // everything /admin.html shows: our own bugs, providers, the default, the overrides, who signed in
    private static JsonObject Admin()
    {
        using var con = Db.Open();
        var stored = con.Rows("SELECT key, value FROM settings WHERE key LIKE 'provider%' OR key LIKE 'harness%' OR key LIKE 'pick:%'").ToDictionary(r => (string)r[0]!, r => (string)r[1]!);
        Dictionary<string, string> Per(string what) =>
            stored.Where(r => r.Key.StartsWith(what + ":", StringComparison.Ordinal)).ToDictionary(r => r.Key.Split(':', 2)[1], r => r.Value);
        var (overrides, harnesses) = (Per("provider"), Per("harness"));
        // each login's newest session, swept 8 h after it ends: its repo list and whether it is live
        var newest = new Dictionary<string, (string Repos, double Expires)>();
        foreach (var row in con.Rows("SELECT login, repos, expires FROM sessions ORDER BY expires"))
            newest[(string)row[0]!] = ((string)row[1]!, (double)row[2]!);
        // owners running on their own selected key: that beats any override set here
        var keyed = con.Rows("SELECT k.owner, k.provider FROM settings s JOIN keys k ON k.id = s.value AND s.key = 'key:' || k.owner")
            .ToDictionary(r => (string)r[0]!, r => (string)r[1]!);
        // only our own bugs carry a frame
        var bugs = con.Rows("SELECT s.job, s.at, j.repo, j.act, s.detail FROM steps s JOIN jobs j ON j.id = s.job "
            + "WHERE s.what = 'error' AND s.detail LIKE '%\"frame\":%' ORDER BY s.rowid DESC LIMIT 50");
        var count = Config.Repos.Keys.CountBy(r => r.Split('/')[0]).ToDictionary();
        return new()
        {
            ["failures"] = new JsonArray([.. bugs.Select(b =>
            {
                var bug = new JsonObject { ["job"] = Value(b[0]), ["at"] = Value(b[1]), ["repo"] = Value(b[2]), ["act"] = Value(b[3]) };
                foreach (var key in new[] { "type", "frame", "message", "trace" })
                    bug[key] = Detail(b[4])[key]?.DeepClone();
                return bug;
            })]),
            ["default"] = stored.GetValueOrDefault("provider", Config.ProviderName),
            ["providers"] = new JsonArray([.. Config.Defaults.Providers.Select(p =>
            {
                var one = new JsonObject { ["name"] = p.Key, ["ready"] = Providers.Ready(p.Key) };
                if (p.Value.Key is { } key)
                    one["key"] = key;
                return one;
            })]),
            ["overrides"] = new JsonObject(overrides.Select(o => KeyValuePair.Create(o.Key, (JsonNode?)o.Value))),
            ["harness"] = new JsonObject
            {
                ["default"] = stored.GetValueOrDefault("harness", "claude"),
                ["installed"] = Py.List(Providers.Harnesses.Where(Providers.Installed)),
                ["overrides"] = new JsonObject(harnesses.Select(o => KeyValuePair.Create(o.Key, (JsonNode?)o.Value))),
            },
            ["owners"] = new JsonArray([.. count.Keys.Union(overrides.Keys).Union(harnesses.Keys).Order(StringComparer.Ordinal).Select(o => new JsonObject
            {
                ["owner"] = o,
                ["repos"] = count.GetValueOrDefault(o),
                ["own"] = Config.Own.Contains(o.ToLowerInvariant()),
                ["key"] = keyed.GetValueOrDefault(o),
                ["pick"] = keyed.ContainsKey(o) ? stored.GetValueOrDefault($"pick:{o}") : null,   // no key of its own, no say
            })]),
            ["users"] = new JsonArray([.. con.Rows("SELECT login, first, last, logins FROM users ORDER BY last DESC").Select(u =>
            {
                var known = newest.TryGetValue((string)u[0]!, out var last);
                return new JsonObject
                {
                    ["login"] = Value(u[0]),
                    ["first"] = Value(u[1]),
                    ["last"] = Value(u[2]),
                    ["logins"] = Value(u[3]),
                    ["live"] = known && last.Expires > Db.Now,
                    ["repos"] = known ? Py.Loads(last.Repos)!.AsArray().Count(r => Config.Repos.ContainsKey((string)r!)) : null,
                };
            })]),
        };
    }

    // what: provider or harness. owner null is the default, which is never dropped; what null drops the owner's override
    private static Reply SetFor(string what, string login, JsonObject? asked)
    {
        var (owner, name) = (Text(asked?["owner"]), Text(asked?[what]));
        if (asked is null || !asked.ContainsKey("owner") || !asked.ContainsKey(what) || owner is null != asked["owner"] is null
            || name is null != asked[what] is null || owner is not null && !Owner.IsMatch(owner) || owner is null && name is null)
            return Error(400, $$"""expected {"owner": null or "<owner>", "{{what}}": "<name>", or null to drop an owner's override}""");
        if (what == "harness" && Unusable(name) is { } no)
            return no;
        if (what == "provider" && name is not null && !Providers.Ready(name))
            return Error(422, $"{name} cannot run: unknown, or its key is not in .env");
        if (what == "provider" && name == "claude" && owner is not null && !Config.Own.Contains(owner.ToLowerInvariant()))
            return Error(422, $"the subscription runs only the owners in OWN, and {owner} is not one");
        Save(owner is null ? what : $"{what}:{owner}", name);
        Shell.Log($"{what} for {owner ?? "default"} -> {name ?? "default"} by {login}");
        return Reply.Json(200, Admin());
    }

    // why name, if any, cannot be a harness here
    private static Reply? Unusable(string? name) => name is null ? null
        : !Providers.Harnesses.Contains(name) ? Error(422, $"{name} is not one of {string.Join(", ", Providers.Harnesses)}")
        : !Providers.Installed(name) ? Error(422, $"the {name} CLI is not installed on this Rookery") : null;

    // an owner's keys are that account's own: personal accounts only, an org runs on the operator's choice. owner as
    // Config.Repos spells it
    private static bool CanManage(string login, string owner) =>
        login.Equals(owner, StringComparison.OrdinalIgnoreCase) && Config.Repos.Keys.Any(r => r.Split('/')[0] == owner);

    // the keys of each owner login manages: never a key itself, only its last 4 characters. fallback is what runs with none
    // selected: the operator's choice, or nothing
    private static JsonObject Keys(string login)
    {
        using var con = Db.Open();
        string[] names = ["id", "provider", "label", "last4", "added", "by"];
        return new()
        {
            ["enabled"] = Config.KeySecret != "",
            ["owners"] = new JsonArray([.. Config.Repos.Keys.Select(r => r.Split('/')[0]).Distinct().Where(o => CanManage(login, o))
                .Order(StringComparer.Ordinal).Select(o => new JsonObject
                {
                    ["owner"] = o,
                    ["fallback"] = Providers.Fallback(o),
                    ["selected"] = con.Rows("SELECT CAST(value AS INTEGER) FROM settings WHERE key = $1", $"key:{o}") is [[long id]] ? id : null,
                    ["harness"] = con.Rows("SELECT value FROM settings WHERE key = $1", $"pick:{o}") is [[string pick]] ? pick : null,
                    ["harness_default"] = Providers.Harness($"{o}/", KeyProviders().First(), false),
                    ["keys"] = new JsonArray([.. con.Rows("SELECT id, provider, label, last4, added, by FROM keys WHERE owner = $1 ORDER BY id", o)
                        .Select(k => new JsonObject(names.Select((name, i) => KeyValuePair.Create(name, Value(k[i])))))]),
                })]),
            ["providers"] = Py.List(KeyProviders()),
            ["harnesses"] = Py.List(Providers.Harnesses.Where(Providers.Installed)),
        };
    }

    // never claude: there is no key to give
    private static IEnumerable<string> KeyProviders() => Config.Defaults.Providers.Where(p => p.Value.Key is not null).Select(p => p.Key);

    private static Reply AddKey(string login, JsonObject? asked)
    {
        if (Text(asked?["owner"]) is not { } owner)
            return Error(400, """expected {"owner": "<owner>", …}""");
        if (!CanManage(login, owner))
            return Error(404, "no such owner");
        if (Config.KeySecret == "")
            return Error(503, "keys are off on this Rookery: the operator has not set KEY_SECRET");
        if (Text(asked!["provider"]) is not { } provider || !KeyProviders().Contains(provider))
            return Error(422, "provider: one of " + string.Join(", ", KeyProviders()));
        if ((asked.ContainsKey("label") ? Text(asked["label"]) : "") is not { } label || Py.Len(label = Py.Strip(label)) > 40)
            return Error(422, "label: at most 40 characters");
        if (Text(asked["key"]) is not { } key || !Key.IsMatch(key))
            return Error(422, "key: 20 to 300 printable characters, no spaces");
        var secret = Providers.Seal(key);
        long id;
        using (var con = Db.Open())
        {
            id = (long)con.Rows("INSERT INTO keys (owner, provider, label, secret, last4, added, by) VALUES ($1, $2, $3, $4, $5, $6, $7) RETURNING id",
                owner, provider, label, secret, key[^4..], Db.Now, login)[0][0]!;
            // the first key is selected: added and not selected, the jobs would still fail
            con.Exec("INSERT OR IGNORE INTO settings VALUES ($1, $2)", $"key:{owner}", $"{id}");
        }
        Shell.Log($"key {id} ({provider}) added for {owner} by {login}");
        return Reply.Json(201, Keys(login));
    }

    // id null: none, so the operator's choice
    private static Reply SelectKey(string login, JsonObject? asked)
    {
        if (Text(asked?["owner"]) is not { } owner)
            return Error(400, """expected {"owner": "<owner>", …}""");
        if (!CanManage(login, owner))
            return Error(404, "no such owner");
        long? id = null;
        if (asked!["id"] is { } given)
        {
            using var con = Db.Open();
            if (given.GetValueKind() != JsonValueKind.Number || !given.AsValue().TryGetValue(out long n)
                || con.Rows("SELECT 1 FROM keys WHERE id = $1 AND owner = $2", n, owner).Count == 0)
                return Error(404, "no such key");
            id = n;
        }
        Save($"key:{owner}", id?.ToString(CultureInfo.InvariantCulture));
        Shell.Log($"key {id?.ToString(CultureInfo.InvariantCulture) ?? "none"} selected for {owner} by {login}");
        return Reply.Json(200, Keys(login));
    }

    // what the owner's runs go through while its own key pays; harness null: the operator's choice
    private static Reply PickHarness(string login, JsonObject? asked)
    {
        if (Text(asked?["owner"]) is not { } owner || !asked!.ContainsKey("harness") || Text(asked["harness"]) is var name && name is null != asked["harness"] is null)
            return Error(400, """expected {"owner": "<owner>", "harness": "<name>" or null}""");
        if (!CanManage(login, owner))
            return Error(404, "no such owner");
        if (Unusable(name) is { } no)
            return no;
        Save($"pick:{owner}", name);
        Shell.Log($"harness for {owner} -> {name ?? "default"} by {login}, its owner");
        return Reply.Json(200, Keys(login));
    }

    private static Reply RemoveKey(string login, long id)
    {
        using (var con = Db.Open())
        {
            if (con.Rows("SELECT owner, provider FROM keys WHERE id = $1", id) is not [[string owner, string provider]] || !CanManage(login, owner))
                return Error(404, "no such key");
            con.Exec("DELETE FROM settings WHERE key = $1 AND value = $2", $"key:{owner}", $"{id}");
            con.Exec("DELETE FROM keys WHERE id = $1", id);
            Shell.Log($"key {id} ({provider}) removed for {owner} by {login}");
        }
        return Reply.Json(200, Keys(login));
    }

    private static void Save(string key, string? value)
    {
        using var con = Db.Open();
        if (value is null)
            con.Exec("DELETE FROM settings WHERE key = $1", key);
        else
            con.Exec("INSERT OR REPLACE INTO settings VALUES ($1, $2)", key, value);
    }

    // a request's JSON object; null for anything else
    private static JsonObject? Read(byte[] body)
    {
        try
        {
            return Py.Loads(Py.Decode(body, "the body")) as JsonObject;
        }
        catch (Exception e) when (e is JsonException or RookeryException)
        {
            return null;
        }
    }

    // null for anything but a string
    private static string? Text(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? (string)node! : null;

    private static JsonObject Detail(object? json) => Py.Loads((string)json!)!.AsObject();

    private static JsonNode? Value(object? cell) => cell switch { long n => n, double d => d, string s => s, _ => null };
}
