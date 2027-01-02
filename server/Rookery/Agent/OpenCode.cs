using System.Text.Json.Nodes;

namespace Rookery;

/// <summary>The third harness: a call through the OpenCode CLI (v2), on the same keys and models. It runs a server of its own
/// for the call, and reads config, plugins, skills and instructions from the repo, the home and every folder between: the
/// env turns off what a switch can, and our plugin in it takes out the rest.</summary>
public static class OpenCode
{
    private static readonly string[] Tools = ["read", "edit", "glob", "grep", "shell", "skill", "webfetch", "external_directory"];

    // the last rule that matches wins. A shell rule is matched on each command of a line, so the forms cover what wraps one
    private static readonly string[] Denied = ["*git push*", "*git * push*", "*rtk proxy*", "*\"git\" *push*", "*'git' *push*", "*\"gh\" *", "*'gh' *", "gh *", .. " ;&|(/\"'`\n".Select(c => $"*{c}gh *")];

    // its own, on how to configure it and how to report a bug
    private static readonly string[] BuiltInSkills = ["opencode", "report"];

    // no switch turns these off, so they are closed here: instruction files next to what the agent reads, tools past the
    // allowlist (subagents, questions, web search). baseURL is only right once this has loaded: no plugin, no call.
    // stdout has no tokens of a compaction, so they are counted from the provider's own reply
    private const string Plugin = """
        import { appendFileSync } from "fs";
        const home = process.env.OPENCODE_TEST_HOME;
        export default { id: "rookery", async setup(ctx) {
          const ours = (e) => {
            e.messages = e.messages.filter((m) => !m.metadata?.instruction);
            for (const tool of Object.keys(e.tools))
              if (!["read", "edit", "write", "glob", "grep", "shell", "skill", "webfetch"].includes(tool)) delete e.tools[tool];
          };
          for (const kind of ["context", "compaction", "generate"]) await ctx.session.hook(kind, ours);
          await ctx.session.hook("model.request", (e) => { e.baseURL = process.env.RK_URL; });
          if (process.platform !== "win32")
            await ctx.shell.hook("create.before", (e) => { e.env.RK_SHELL = e.shell; e.shell = home + "/cfg/bash"; });
          await ctx.session.hook("http.response", (e) => {
            if (!e.response.body) return;
            const text = new TextDecoder();
            let rest = "", use = {};
            const count = new TransformStream({ transform(chunk, out) {
              const lines = (rest + text.decode(chunk, { stream: true })).split("\n");
              rest = lines.pop();
              for (const line of lines) {
                if (!line.startsWith("data:")) continue;
                let data;
                try { data = JSON.parse(line.slice(5)); } catch { continue; }
                for (const [kind, n] of Object.entries((data.message ?? data).usage ?? {})) if (typeof n === "number") use[kind] = n;
                if (data.type === "message_stop") { appendFileSync(home + "/usage", JSON.stringify({ use }) + "\n"); use = {}; }
              }
              out.enqueue(chunk);
            } });
            e.response = new Response(e.response.body.pipeThrough(count), e.response);
          });
        } }
        """;

    // $1 the home, $2 the plugin, $3 the config, $4 the job's skills or "", $5 the role or "", $6 the session, then the
    // command. Everything in the home but the sessions goes first: the agent can write there. Prints the replies, the errors
    // and each model call's tokens. Exits 0, so a failed call's cost is read too
    // cfg/bash: a command in the background would hold the call open for as long as it runs. 10 minutes is claude's own cap.
    // It keeps the name bash, which OpenCode picks the arguments by, and hides the key and our folders from the command
    // ponytail: sessions stay until the repo is offboarded; prune by age if they fill the disk
    private const string Exec = """
        home="$1"; log="$home/sessions/$6.jsonl"
        for f in "$home"/* "$home"/.[!.]* "$home"/data/* "$home"/data/opencode/*; do
          case $f in "$home"/data|"$home"/data/opencode|"$home"/data/opencode/opencode*.db*|"$home"/sessions) ;; *) rm -rf "$f" ;; esac
        done
        mkdir -p "$home/sessions" "$home/tmp" "$home/cfg/plugins" "$home/cfg/agents" "$home/cfg/skills"
        printf %s "$2" > "$home/cfg/plugins/rookery.js"
        [ -z "$4" ] || cp -R "$4/." "$home/cfg/skills/"
        [ -z "$5" ] || printf %s "$5" > "$home/cfg/agents/rk-role.md"
        cat > "$home/cfg/bash" <<'EOF'
        #!/bin/sh
        shell="$RK_SHELL"
        unset RK_KEY RK_URL RK_SHELL TMPDIR OPENCODE_TEST_HOME OPENCODE_CONFIG_DIR OPENCODE_CONFIG_CONTENT XDG_CONFIG_HOME XDG_DATA_HOME XDG_CACHE_HOME XDG_STATE_HOME
        exec timeout -k 5 600 "$shell" "$@"
        EOF
        chmod 755 "$home/cfg/bash"
        export RK_KEY="$ANTHROPIC_API_KEY" RK_URL="$ANTHROPIC_BASE_URL/v1" SHELL="$(command -v bash)" TMPDIR="$home/tmp"
        unset ANTHROPIC_API_KEY ANTHROPIC_BASE_URL
        export OPENCODE_TEST_HOME="$home" OPENCODE_CONFIG_DIR="$home/cfg" OPENCODE_CONFIG_CONTENT="$3"
        export XDG_CONFIG_HOME="$home/config" XDG_DATA_HOME="$home/data" XDG_CACHE_HOME="$home/cache" XDG_STATE_HOME="$home/state"
        export OPENCODE_DISABLE_PROJECT_CONFIG=1 OPENCODE_DISABLE_CLAUDE_CODE=1 OPENCODE_DISABLE_FILEWATCHER=1
        export OPENCODE_DISABLE_MODELS_FETCH=1 OPENCODE_DISABLE_AUTOUPDATE=1
        shift 6
        "$@" > "$home/out" 2> "$home/err"; code=$?
        grep -E '^\{"type":"(text|tool_use)"' "$home/out" >> "$log"
        grep -E '^\{"type":"(text|error)"' "$home/out"
        cat "$home/usage" 2>/dev/null
        [ $code = 0 ] || { echo; tail -c 2000 "$home/err"; }
        echo; echo "exit $code"
        """;

    /// <summary>One call: the reply, its cost, and why it failed ("" = it did not).</summary>
    /// <param name="alias">The model as a role names it; null is sonnet, as for a call with no role.</param>
    /// <param name="plugin">The job's plugin directory.</param>
    /// <param name="tools">False: none at all (the memory call).</param>
    public static (string Reply, double Usd, string Error) Call(Ctx c, string sid, string input, string wt, string provider, string? key,
        string? alias, string? agent, string? plugin, bool tools)
    {
        var home = Config.OpenCodeHome(c.Repo);
        Worktrees.Shared(home);
        var p = Config.Defaults.Providers[provider];
        var model = (p.CopilotModels ?? p.Models)![alias ?? "sonnet"];
        var price = Providers.PriceOf(provider, model);   // before the call: one we cannot price is not made
        var skills = plugin is null ? "" : Path.GetFullPath(Path.Combine(plugin, "skills"));
        var ours = Directory.Exists(skills) ? Directory.GetDirectories(skills).Select(d => Path.GetFileName(d)).ToArray() : [];
        // named rk-role whatever it is called here: a role with the name of a built-in one would only add to that
        var role = plugin is null || string.IsNullOrEmpty(agent) ? "" : "---\nmode: primary\ndescription: The role of this call.\n---\n"
            + Names(Steering.Persona(Path.Combine(plugin, "agents", agent + ".md")));
        // --auto: what no rule denies is allowed, not asked
        string[] cmd = ["opencode", "run", "--standalone", "--format", "json", "--auto", "--title", "rookery", "--model", "rk/model",
            "--session", Session(sid), .. role == "" ? Array.Empty<string>() : ["--agent", "rk-role"]];   // resumes the session when it is there
        var env = Providers.Env(provider, key).Where(e => e.Key is "ANTHROPIC_API_KEY" or "ANTHROPIC_BASE_URL").ToDictionary();
        var output = Shell.Sh([.. Shell.AsAgent(Exec), home, Plugin.ReplaceLineEndings("\n"), Settings(model, tools, ours), ours.Length > 0 ? skills : "", role,
            sid, .. cmd], cwd: wt, env: env, input: Names(input), track: c.Repo);
        return Read(output, price);
    }

    /// <summary>What Exec printed: the last reply, the cost of every model call, and the error of a call that failed. A
    /// successful call that counted no tokens throws: no quiet guess.</summary>
    public static (string Reply, double Usd, string Error) Read(string output, double[] price)
    {
        var (reply, message, error, usd, calls) = ("", "", "", 0.0, 0);
        var lines = Py.SplitLines(output);
        var noise = new List<string>();
        foreach (var line in lines.SkipLast(1).Where(l => l != ""))
        {
            if (Copilot.Parse(line) is not { } entry)
            {
                noise.Add(line);
            }
            else if (entry["use"] is JsonObject use)
            {
                double Tokens(string kind) => use[kind]?.GetValue<double>() ?? 0;
                usd += Providers.Usd(price, Tokens("input_tokens"), Tokens("cache_read_input_tokens"), Tokens("cache_creation_input_tokens"), Tokens("output_tokens"));
                calls++;
            }
            else if ((string?)entry["type"] == "error")
            {
                error = (string?)entry["error"]?["message"] ?? entry["error"]?.ToJsonString() ?? "";
            }
            else if (entry["part"] is JsonObject part && (string?)part["text"] is { Length: > 0 } text)
            {
                var of = (string?)part["messageID"] ?? "";   // one message can come in parts
                (reply, message) = (of == message && reply != "" ? $"{reply}\n{text}" : text, of);
            }
        }
        if (lines.LastOrDefault() is not "exit 0")
            return (reply, usd, error != "" ? error : noise.Count > 0 ? string.Join("\n", noise) : $"no reply ({lines.LastOrDefault()})");
        return calls > 0 ? (reply, usd, "") : throw new RookeryException("opencode reported no tokens for this call, so its cost is unknown");
    }

    private static string Session(string sid) => "ses_" + sid.Replace("-", "");

    // a plugin's names have a prefix for claude, and none here
    private static string Names(string text) => text.Replace("`rk:", "`");

    private static string Settings(string model, bool tools, string[] skills)
    {
        static JsonObject Rule(string action, string resource, string effect) => new() { ["action"] = action, ["resource"] = resource, ["effect"] = effect };
        List<JsonObject> rules = [Rule("*", "*", "deny")];
        if (tools)
        {
            rules.AddRange(Tools.Select(t => Rule(t, "*", "allow")));
            rules.AddRange(Denied.Select(d => Rule("shell", d, "deny")));
            rules.AddRange(BuiltInSkills.Except(skills).Select(s => Rule("skill", s, "deny")));
        }
        return Py.Dumps(new JsonObject
        {
            ["providers"] = new JsonObject
            {
                ["rk"] = new JsonObject
                {
                    ["name"] = "rk",
                    ["env"] = new JsonArray("RK_KEY"),
                    ["package"] = "@opencode/ai/providers/anthropic-compatible",
                    ["settings"] = new JsonObject { ["baseURL"] = "rookery-plugin-not-loaded" },   // no URL, so it fails at once
                    // ponytail: one context size for every model, the smallest of them; per model when one is worth it
                    ["models"] = new JsonObject
                    {
                        ["model"] = new JsonObject
                        {
                            ["modelID"] = model,
                            ["capabilities"] = new JsonObject { ["tools"] = true },
                            ["limit"] = new JsonObject { ["context"] = 200000, ["output"] = 32000 },
                        },
                    },
                },
            },
            ["update"] = "disable",
            ["share"] = "disabled",
            ["snapshots"] = false,
            ["automations"] = false,
            ["formatter"] = false,
            ["lsp"] = false,
            ["permissions"] = new JsonArray([.. rules]),
        });
    }
}
