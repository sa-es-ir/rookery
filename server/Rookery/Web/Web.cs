using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;

namespace Rookery;

/// <summary>Every page and API call but the webhook, as a function of the request: the tests drive it with no socket.</summary>
public static partial class Web
{
    public const string Cloning = "Rookery is still cloning this repo. Try again in a minute.";

    private static readonly (string, string) NoCache = ("Cache-Control", "no-cache");
    private static readonly string Ui = Path.Combine(Config.Here, "ui");
    private static readonly string Docs = Path.Combine(Config.Here, "docs");

    /// <summary>Where this instance's own App is installed.</summary>
    public static string InstallUrl => $"https://github.com/apps/{Config.Me.Replace("[bot]", "")}/installations/new";

    // a flat whitelist: no subdirectories, so no way out of ui/ and docs/
    [GeneratedRegex(@"^[\w-]+\.(html|css|png|jpg|js)\z")]
    private static partial Regex UiFile { get; }

    [GeneratedRegex(@"^/docs/([\w-]+)(\.md)?\z")]
    private static partial Regex DocPath { get; }

    [GeneratedRegex("^# (.+)", RegexOptions.Multiline)]
    private static partial Regex Heading { get; }

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex Blank { get; }

    [GeneratedRegex(@"^\s*(#|```|\||[-*] |\d+\. )")]
    private static partial Regex NotProse { get; }

    [GeneratedRegex(@"`|\*\*|\[([^\]]+)\]\([^)]*\)")]
    private static partial Regex Marks { get; }

    /// <summary>url is the raw request target; HEAD comes in as GET.</summary>
    public static Reply Route(string method, string url, string cookies = "", string csrf = "", byte[]? body = null)
    {
        var path = url.Split('?')[0];
        if (path.StartsWith("/api/", StringComparison.Ordinal) && (method, path) != ("GET", "/api/pulse") || path == "/auth/logout")
            return Api.Route(method, url, cookies, csrf, body ?? []);
        if (method != "GET")
            return Reply.Text(404, "not found");
        switch (path)
        {
            case "/auth/login":
                return Auth.Login();
            case "/auth/callback":
                return Auth.Callback(url, cookies);
            case "/api/pulse":   // the landing page's numbers: totals only, no session
                return Reply.Json(200, Stats.Pulse());
            case "/install":   // the landing page's button: this instance's own App
                return new(302, [("Location", InstallUrl)], []);
            case "/healthz":   // uptime checks: no session, db, gh or claude
                return Reply.Text(200, "ok");
            case "/docs" or "/docs.html":
                return new(301, [("Location", "/docs/overview")], []);
            case "/robots.txt":
                return Reply.Text(200, $"User-agent: *\nDisallow: /api/\nDisallow: /auth/\n\nSitemap: {Config.PublicUrl}/sitemap.xml\n");
            case "/sitemap.xml":
                var pages = Directory.GetFiles(Docs, "*.md").Select(f => $"/docs/{Path.GetFileNameWithoutExtension(f)}").Order(StringComparer.Ordinal);
                return new(200, [("Content-Type", "application/xml")], Encoding.UTF8.GetBytes(
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n"
                    + string.Concat(pages.Prepend("/about.html").Prepend("/").Select(p => $"<url><loc>{Config.PublicUrl}{p}</loc></url>\n")) + "</urlset>\n"));
        }
        if (DocPath.Match(path) is { Success: true } doc && Path.Combine(Docs, doc.Groups[1].Value + ".md") is var md && File.Exists(md))
        {
            return doc.Groups[2].Success ? new(200, [("Content-Type", "text/markdown; charset=utf-8"), NoCache], File.ReadAllBytes(md))
                : new(200, [("Content-Type", "text/html; charset=utf-8"), NoCache], Encoding.UTF8.GetBytes(DocPage(doc.Groups[1].Value, md)));
        }
        var name = path == "/" ? "index.html" : path.TrimStart('/');
        if (!UiFile.IsMatch(name) || !File.Exists(Path.Combine(Ui, name)))
            return Reply.Text(404, "not found");
        var type = Path.GetExtension(name) switch { ".html" => "text/html", ".css" => "text/css", ".js" => "text/javascript", ".png" => "image/png", _ => "image/jpeg" };
        return new(200, [("Content-Type", type), NoCache], File.ReadAllBytes(Path.Combine(Ui, name)));
    }

    /// <summary>name's first value in url's query, null when it has none or an empty one.</summary>
    public static string? Query(string url, string name) =>
        HttpUtility.ParseQueryString(url.Split('?', 2) is [_, var q] ? q : "").GetValues(name)?.FirstOrDefault(v => v != "");

    /// <summary>repo's effective workflow, from Steering.Steer(): the job's own validator, on a freshly fetched base, into a
    /// throwaway plugin directory. Null for a repo not in visible: its personas and instructions are that tenant's.</summary>
    public static JsonObject? Workflow(IReadOnlyCollection<string> visible, string repo)
    {
        if (!visible.Contains(repo))
            return null;
        var (branch, path) = (Config.Repos[repo], Config.CloneDir(repo));
        var view = new JsonObject { ["repo"] = repo, ["base"] = branch, ["error"] = null, ["agent_user"] = Config.AgentUser };
        if (branch == "" || !Directory.Exists(path))
        {
            view["error"] = Cloning;
            return view;
        }
        Steered? got = null;
        try
        {
            got = Steering.InTemp(plug => Steering.Steer(repo, path, branch, plug, null));
        }
        catch (Exception e)   // whatever would fail the next job at start
        {
            view["error"] = e.Message;
        }
        // the editor's starting point, even (above all) when the config does not validate
        view["config"] = new JsonObject
        {
            ["dir"] = Steering.ConfigDir(repo),
            ["files"] = new JsonObject(Steering.ConfigFiles(repo).Select(f => KeyValuePair.Create(f.Key, (JsonNode?)f.Value))),
        };
        if (got is null)
            return view;
        var (own, owners, builtIn) = (got.Workflow.ToJson(), (got.OrgWorkflow ?? Rookery.Workflow.BuiltIn).ToJson(), Rookery.Workflow.BuiltIn.ToJson());
        // which layer set it: the repo's own workflow.json, its owner's .rookery, or the built-in
        string From(string key) => !JsonNode.DeepEquals(own[key], owners[key]) ? "repo" : !JsonNode.DeepEquals(owners[key], builtIn[key]) ? "org" : "built-in";
        JsonObject Shown(Slot s, string from)
        {
            var o = Rookery.Workflow.Json(s);
            o["model"] = string.IsNullOrEmpty(s.Agent) ? "sonnet" : got.Agents[s.Agent].GetValueOrDefault("model");   // Claude.Run()'s choice
            o["from"] = from;
            return o;
        }
        view["sha"] = got.Sha;
        view["claude_md"] = Encoding.UTF8.GetByteCount(got.ClaudeMd);
        view["guide"] = got.Guide == "" ? "CLAUDE.md" : got.Guide;
        view["org"] = got.Org is { } org ? new JsonObject { ["repo"] = org.Repo, ["sha"] = org.Sha } : null;
        view["slots"] = new JsonObject(got.Workflow.Slots.Select(s => KeyValuePair.Create(s.Key, (JsonNode?)Shown(s.Value, From(s.Key)))));
        view["after"] = new JsonArray([.. got.Workflow.After.Select(s => Shown(s, From("after")))]);
        // what the repo's workflow.json falls back to, key by key: the builder's starting point. Never `with`
        owners.Remove("with");
        view["under"] = owners;
        view["with"] = own["with"]!.DeepClone();
        view["max_with"] = Steering.MaxWith;
        // the builder's shelf of companions: the owner's other repos that this session sees too
        view["repos"] = new JsonArray([.. visible.Where(r => r.Split('/')[0] == repo.Split('/')[0] && r != repo && !got.Workflow.With.Contains(r)
            && r.Split('/')[1] != Texts.Org).Select(r => JsonValue.Create(r))]);
        view["install"] = InstallUrl;
        view["skipped"] = new JsonArray([.. got.Skipped.Select(k => JsonValue.Create(k))]);
        view["agents"] = new JsonObject(got.Agents.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)new JsonObject
        {
            ["description"] = a.Value.GetValueOrDefault("description", ""),
            ["source"] = got.AgentSources[a.Key],
            ["model"] = a.Value.GetValueOrDefault("model"),
        })));
        view["skills"] = new JsonObject(got.Skills.Select(k => KeyValuePair.Create(k.Key, (JsonNode?)new JsonObject
        {
            ["source"] = got.Sources[k.Key],
            ["description"] = k.Value,
        })));
        return view;
    }

    // ui/docs.html with that page's title, description and canonical URL, and its markdown inline: each docs page is its own
    // URL to a search engine, readable without JS
    private static string DocPage(string name, string file)
    {
        var text = Py.ReadText(file);
        var title = Heading.Match(text) is { Success: true } h ? h.Groups[1].Value : name;
        // the first plain paragraph, markdown marks dropped, cut near the 160 characters a result shows
        var prose = Blank.Split(text).FirstOrDefault(p => Py.Strip(p) != "" && !NotProse.IsMatch(p)) ?? title;
        var about = Marks.Replace(string.Join(' ', Py.Split(prose)), m => m.Groups[1].Value);
        if (Py.Len(about) > 160)
        {
            about = Py.Head(about, 157);
            about = (about.LastIndexOf(' ') is > 0 and var at ? about[..at] : about) + "…";
        }
        var page = Py.ReadText(Path.Combine(Ui, "docs.html"));
        foreach (var (mark, value) in new[] { ("%TITLE%", $"Rookery — {title}"), ("%DESC%", about),
            ("%URL%", $"{Config.PublicUrl}/docs/{name}"), ("%MD%", text) })   // %MD% last: the text may hold the others
            page = page.Replace(mark, Py.Escape(value));
        return page;
    }
}
