using System.Text;
using System.Text.Json.Nodes;

namespace Rookery;

/// <summary>What the portal shows. The routes come with phase 6.</summary>
public static class Web
{
    /// <summary>Where this instance's own App is installed.</summary>
    public static string InstallUrl => $"https://github.com/apps/{Config.Me.Replace("[bot]", "")}/installations/new";

    /// <summary>Every page and API call but the webhook. url is the raw request target.</summary>
    public static Reply Route(string method, string url) => (method, url.Split('?')[0]) switch
    {
        ("GET", "/healthz") => Reply.Text(200, "ok"),   // uptime checks: no session, db, gh or claude
        _ => Reply.Text(404, "not found"),
    };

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
            view["error"] = "Rookery is still cloning this repo. Try again in a minute.";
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
}
