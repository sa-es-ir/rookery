using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rookery;

/// <summary>The second harness: a call through the GitHub Copilot CLI, on the same keys and models. Copilot reads far more
/// from the repo than claude does, so what is closed here is the same promise kept: nothing in the worktree steers the
/// agent or runs on the box, and it never publishes.</summary>
public static class Copilot
{
    // what the claude CLI's default set does, and no subagents or session store. On Windows its shell is PowerShell
    private const string Tools = "bash,read_bash,stop_bash,list_bash,powershell,read_powershell,stop_powershell,list_powershell,view,create,edit,apply_patch,grep,glob,web_fetch,skill,update_todo";

    private static readonly string[] Denied = ["shell(git push:*)", "shell(gh:*)", "shell(rtk git push:*)", "shell(rtk gh:*)", "shell(rtk proxy:*)"];

    // $1 COPILOT_HOME, $2 settings.json, $3 the call's cwd. Everything but the sessions goes: the agent can write there, and
    // a config.json that trusts the worktree would turn its hooks and MCP servers on
    // ponytail: sessions stay until the repo is offboarded; prune by age if they fill the disk
    private const string Fresh = """
        export COPILOT_HOME="$1"
        for f in "$1"/* "$1"/.[!.]*; do case $f in */session-state) ;; *) rm -rf "$f" ;; esac; done
        printf %s "$2" > "$1/settings.json"
        cd "$3" && exec copilot skill list --json
        """;

    // $1 COPILOT_HOME, $2 settings.json, $3 the session, then the command. Prints what this call added to the session's log,
    // which has the replies and each model call's tokens; stdout has no tokens. Exits 0, so a failed call's cost is read too
    private const string Exec = """
        export COPILOT_HOME="$1"; log="$1/session-state/$3/events.jsonl"
        printf %s "$2" > "$1/settings.json"; shift 3
        n=$(cat "$log" 2>/dev/null | wc -l)
        "$@" > "$COPILOT_HOME/out" 2>&1; code=$?
        tail -n "+$((n + 1))" "$log" 2>/dev/null | grep -E '^\{"type":"(assistant\.message|session\.error|session\.usage_record)"'
        [ $code = 0 ] || { echo; tail -c 2000 "$COPILOT_HOME/out"; }
        echo; echo "exit $code"
        """;

    /// <summary>The CLI is on this box, for the user the agent runs as.</summary>
    public static Func<bool> Installed { get; set; } = () =>
    {
        try
        {
            return Shell.Sh(Shell.AsAgent("command -v copilot"), check: false) != "";
        }
        catch (System.ComponentModel.Win32Exception)   // no sh: a Windows box without Git's
        {
            return false;
        }
    };

    /// <summary>One call: the reply, its cost, and why it failed ("" = it did not).</summary>
    /// <param name="alias">The model as a role names it; null is sonnet, as for a call with no role.</param>
    /// <param name="plugin">The job's plugin directory.</param>
    /// <param name="closed">The other worktrees the call can reach: their skills are the repo's, not the plugin's.</param>
    /// <param name="tools">False: none at all (the memory call).</param>
    public static (string Reply, double Usd, string Error) Call(Ctx c, string sid, string input, string wt, string provider, string? key,
        string? alias, string? agent, string? plugin, IEnumerable<string> closed, bool tools)
    {
        var home = Config.CopilotHome(c.Repo);
        Worktrees.Shared(home);
        // new every call: a repo's .github/agents file can declare any name, and one that guessed ours would replace the role
        var name = "rk-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var ours = Array.Empty<string>();
        if (plugin is not null)
        {
            Py.WriteText(Path.Combine(plugin, ".claude-plugin", "plugin.json"), $$"""{"name": "{{name}}"}""");
            var skills = Path.Combine(plugin, "skills");
            ours = Directory.Exists(skills) ? [.. Directory.GetDirectories(skills).Select(d => Path.GetFileName(d))] : [];
        }
        string[] ignored = [Path.GetFullPath(wt), .. closed, Path.Combine(Config.AgentHome, ".agents", "skills")];
        string Settings(IEnumerable<string> disabled) => Py.Dumps(new JsonObject
        {
            ["disableAllHooks"] = true,
            ["customAgents"] = new JsonObject { ["defaultLocalOnly"] = true },
            ["ignoredSkillsLocations"] = Py.List(ignored),
            ["disabledSkills"] = Py.List(disabled),
        }).Replace(@"\\", @"\u005c");   // Git's sh on Windows halves a double backslash, and copilot runs on with no settings when they do not parse
        // the repo's .claude/commands load as skills that no location setting hides: every name that is not ours is off
        var listed = Py.Loads(Shell.Sh([.. Shell.AsAgent(Fresh), home, Settings([]), Path.GetFullPath(wt)], cwd: wt, track: c.Repo))!.AsArray();
        var others = listed.Select(s => (string)s!["name"]!).Where(s => !ours.Contains(s, StringComparer.OrdinalIgnoreCase)).Distinct();

        // no --add-dir: it trusts what it adds. No --trust-folder and no -p; the prompt goes on stdin, as for claude
        List<string> cmd = ["copilot", "--output-format", "json", "--stream", "off", "--allow-all-tools", "--allow-all-paths", "--allow-all-urls",
            "--disable-builtin-mcps", "--no-custom-instructions", "--no-ask-user", "--no-auto-update", "--no-remote-export", "--disable-client-telemetry",
            "--secret-env-vars=COPILOT_PROVIDER_API_KEY", $"--available-tools={(tools ? Tools : "none")}", .. Denied.Select(d => $"--deny-tool={d}"),
            "--session-id", sid];   // resumes it when it is there. "none" is no tool's name: an empty list would allow them all
        if (plugin is not null)
            cmd.Add($"--plugin-dir={Path.GetFullPath(plugin)}");
        if (!string.IsNullOrEmpty(agent))
            cmd.AddRange(["--agent", $"{name}:{agent}"]);
        var output = Shell.Sh([.. Shell.AsAgent(Exec), home, Settings(others), sid, .. cmd], cwd: wt, env: Env(provider, key, alias),
            input: input.Replace("`rk:", $"`{name}:"), track: c.Repo);
        return Read(output, provider);
    }

    /// <summary>What Exec printed: the last reply, the cost of every model call, and the error of a call that failed. A
    /// successful call with no tokens in its log throws: no quiet guess.</summary>
    public static (string Reply, double Usd, string Error) Read(string output, string provider)
    {
        var (reply, error, usd, calls) = ("", "", 0.0, 0);
        var lines = Py.SplitLines(output);
        var noise = new List<string>();
        foreach (var line in lines.SkipLast(1).Where(l => l != ""))
        {
            if (Parse(line) is not { } entry)
            {
                noise.Add(line);
                continue;
            }
            var data = entry["data"] as JsonObject ?? [];
            switch ((string?)entry["type"])
            {
                case "assistant.message" when (string?)data["content"] is { Length: > 0 } text:
                    reply = text;
                    break;
                case "session.error":
                    error = (string?)data["message"] ?? "";
                    break;
                case "session.usage_record":
                    usd += Cost(data["usage"]!, provider);
                    calls++;
                    break;
            }
        }
        if (lines.LastOrDefault() is not "exit 0")
            return (reply, usd, error != "" ? error : noise.Count > 0 ? string.Join("\n", noise) : $"no reply ({lines.LastOrDefault()})");
        return calls > 0 ? (reply, usd, "") : throw new RookeryException("copilot reported no tokens for this call, so its cost is unknown");
    }

    /// <summary>One line of a session's log; null when it is not a JSON object.</summary>
    public static JsonObject? Parse(string line)
    {
        try
        {
            return Py.Loads(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // the provider and its key in the env, as for claude. Through sudo each name needs the env_keep line (DEPLOY.md §5b)
    private static Dictionary<string, string> Env(string provider, string? key, string? alias)
    {
        var env = Providers.Env(provider, key);
        var p = Config.Defaults.Providers[provider];
        return new()
        {
            ["COPILOT_PROVIDER_TYPE"] = "anthropic",
            ["COPILOT_PROVIDER_BASE_URL"] = env["ANTHROPIC_BASE_URL"],
            ["COPILOT_PROVIDER_API_KEY"] = env["ANTHROPIC_API_KEY"],
            ["COPILOT_MODEL"] = (p.CopilotModels ?? p.Models)![alias ?? "sonnet"],
        };
    }

    private static double Cost(JsonNode use, string provider)
    {
        var p = Config.Defaults.Providers[provider];
        var model = (string)use["model"]!;
        if ((p.CopilotPrice ?? p.Price)?.GetValueOrDefault(model) is not { } price)
            throw new RookeryException($"no {provider} price for model '{model}': add it to providers in prompts/defaults.json");
        double Tokens(string kind) => use[kind]?.GetValue<double>() ?? 0;
        var (read, write) = (Tokens("cacheReadTokens"), Tokens("cacheWriteTokens"));
        // its inputTokens count the cached ones too
        return ((Tokens("inputTokens") - read - write) * price[0] + read * price[1] + write * (price.Length > 3 ? price[3] : price[0])
            + Tokens("outputTokens") * price[2]) / 1e6;
    }
}
