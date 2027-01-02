using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Rookery;

/// <summary>One stage of the workflow: a slot, an after step (Mode), or the memory call (Model, Args).</summary>
public record Slot(string? Agent, string[] Skills, string Instructions, string? Mode = null, string? Model = null, string[]? Args = null);

/// <summary>A backend behind the claude CLI. All null: the CLI's own /login. Price is USD per million tokens: input, cache
/// read, output, and cache write where it is not billed as plain input. CopilotModels and CopilotPrice replace Models and
/// Price under Copilot and OpenCode, which know no aliases and report no USD (claude-haiku-5-5 is at its price above 100K tokens:
/// never under-counted).</summary>
public record Provider(string? Url = null, string? Key = null, OrderedDictionary<string, string>? Models = null,
    OrderedDictionary<string, double[]>? Price = null, OrderedDictionary<string, string>? CopilotModels = null,
    OrderedDictionary<string, double[]>? CopilotPrice = null);

/// <summary>prompts/defaults.json, shared with the local CLI. The verdict tables' order is best first.</summary>
public record Defaults(int MaxTasks, int MaxSteps, int ClaudeMdMax, int DiffCap, int SummaryCap, int MemoryCap, int MemoryRewrites,
    int DigestCap, OrderedDictionary<string, Slot> Workflow, OrderedDictionary<string, string[]> Modes, string[] FollowVerdicts,
    OrderedDictionary<string, string> PrVerdicts, OrderedDictionary<string, string> ReviewVerdicts,
    OrderedDictionary<string, string> CheckVerdicts, OrderedDictionary<string, string> Severity, Dictionary<string, int> ReviewCaps,
    string[] SkillKeys, string[] AgentKeys, string[] Models, Slot MemorySlot, OrderedDictionary<string, Provider> Providers);

/// <summary>One issue in one configured repo, threaded through everything. Pr: the job was asked for on that issue's PR, so
/// GitHub.Comment() answers there.</summary>
public record Ctx(string Repo, int N, string Path, string Base, int? Pr = null);

/// <summary>.env, the environment, and prompts/. What a test changes is settable.</summary>
public static class Config
{
    // Initialised in this order: Home() fills the environment from .env, so Here stays first.
    public static readonly string Here = Home();

    /// <summary>Our own JSON (defaults.json, a settings row): snake_case, nothing required missing.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    public static readonly Defaults Defaults = JsonSerializer.Deserialize<Defaults>(Prompt("defaults.json"), Json)!;

    // Secrets leave the environment here: the claude process inherits it, and gets the one it needs through its own env.
    // GH_TOKEN and ANTHROPIC_API_KEY are never ours to use: a stale one would beat the App's token or the /login.
    public static readonly string Secret = Pop("GH_TOKEN", "GITHUB_TOKEN", "ANTHROPIC_API_KEY", "WEBHOOK_SECRET") is { Length: > 0 } s ? s
        : throw new RookeryException("WEBHOOK_SECRET is not set: add it to .env");

    public static readonly string ClientId = Env("CLIENT_ID");

    public static readonly string ClientSecret = Pop("CLIENT_SECRET");

    // every provider's key, used or not
    public static readonly Dictionary<string, string> Keys = Defaults.Providers.Where(p => p.Value.Key is not null)
        .ToDictionary(p => p.Key, p => Pop(p.Value.Key!));

    public static readonly string ProviderName = Env("PROVIDER", "claude");
    public static readonly string AgentUser = Env("AGENT_USER", "rookery-agent");
    public static readonly int Port = int.Parse(Env("PORT", "8787"), CultureInfo.InvariantCulture);
    public static readonly string Host = Env("HOST", "127.0.0.1");
    public static readonly string PublicUrl = Env("PUBLIC_URL", $"http://127.0.0.1:{Port}").TrimEnd('/');

    /// <summary>The App's bot login: filtered out, so we never answer ourselves.</summary>
    public const string Me = "rookery-gha[bot]";

    /// <summary>"owner/name" to base branch: rebuilt by Sync(), "" until Onboard() has run. Webhooks, workers and pages
    /// all use it at once, and its order means nothing.</summary>
    public static ConcurrentDictionary<string, string> Repos { get; set; } = [];

    public static string Workspace { get; set; } = Env("WORKSPACE", Path.Combine(Here, "work"));

    /// <summary>Owners the operator's subscription may run for; unset, the ADMINS logins.</summary>
    public static HashSet<string> Own { get; set; } = [.. Names(Env("OWN") is { Length: > 0 } own ? own : Env("ADMINS")).Select(o => o.ToLowerInvariant())];

    /// <summary>GitHub logins, lower-cased, that may open /admin.html's API.</summary>
    public static HashSet<string> Admins { get; set; } = [.. Names(Env("ADMINS")).Select(a => a.ToLowerInvariant())];

    /// <summary>Serve only these repos of the App's; empty = all.</summary>
    public static HashSet<string> Only { get; set; } = [.. Names(Env("REPOS_ONLY"))];

    /// <summary>Never these: another instance on the same App has them.</summary>
    public static HashSet<string> Skip { get; set; } = [.. Names(Env("REPOS_SKIP"))];

    public static string AppId { get; set; } = Env("APP_ID");

    /// <summary>Path of the App's private key, a .pem.</summary>
    public static string AppKey { get; set; } = Env("APP_KEY", Path.Combine(Here, "app.pem"));

    /// <summary>The operator's switch: while this file exists, no claude call starts.</summary>
    public static string Paused { get; set; } = Path.Combine(Here, "PAUSED");

    /// <summary>Seals the owners' own keys in rookery.db. Unset, none can be added or read.</summary>
    public static string KeySecret { get; set; } = Pop("KEY_SECRET");

    /// <summary>Repo notes, read and written; MEMORY=0 turns off both.</summary>
    public static bool Memory { get; set; } = Env("MEMORY", "1") != "0";

    public static int RunCap { get; set; } = int.Parse(Env("RUN_CAP", "30"), CultureInfo.InvariantCulture);

    public static double UsdCap { get; set; } = double.Parse(Env("USD_CAP", "20"), CultureInfo.InvariantCulture);

    /// <summary>Characters of a PR's diff that go into its review prompt.</summary>
    public static int DiffCap { get; set; } = Defaults.DiffCap;

    /// <summary>Characters of a job's digest that go into the memory prompt.</summary>
    public static int DigestCap { get; set; } = Defaults.DigestCap;

    /// <summary>The OS user every claude call runs as (DEPLOY.md §5b); "" = this one.</summary>
    public static string RunAs { get; set; } = Env("RUN_AS");

    /// <summary>Where the CLI writes session transcripts, &lt;sid&gt;.jsonl under projects/&lt;cwd&gt;/.</summary>
    public static string ClaudeHome { get; set; } =
        Env("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir ? dir : Path.Combine(HomeOf(RunAs), ".claude");

    /// <summary>The home of the user the agent runs as.</summary>
    public static string AgentHome => HomeOf(RunAs);

    /// <summary>owner/name our own bugs are filed on (Bugs.Report); the App must be installed there. "" = off.</summary>
    public static string BugRepo { get; set; } = Env("BUG_REPO");

    /// <summary>A file in prompts/, byte for byte.</summary>
    public static string Prompt(string file) => Py.ReadText(Path.Combine(Here, "prompts", file));

    public static Ctx Ctx(string repo, int n) => new(repo, n, CloneDir(repo), Repos[repo]);

    public static string CloneDir(string repo) => Path.Combine(Workspace, "repos", repo.Replace('/', '_'));

    /// <summary>Where repo's per-issue worktrees live.</summary>
    public static string WtRoot(string repo) => Path.Combine(Workspace, repo.Replace('/', '_'));

    /// <summary>repo's notes: on this box only, never in the target repo.</summary>
    public static string MemoryFile(string repo) => Path.Combine(Workspace, "memory", repo.Replace('/', '_') + ".md");

    /// <summary>repo's COPILOT_HOME: its sessions, never another repo's.</summary>
    public static string CopilotHome(string repo) => Path.Combine(Path.GetFullPath(Workspace), "copilot", repo.Replace('/', '_'));

    /// <summary>repo's OpenCode home: its sessions, never another repo's.</summary>
    public static string OpenCodeHome(string repo) => Path.Combine(Path.GetFullPath(Workspace), "opencode", repo.Replace('/', '_'));

    /// <summary>Per-issue state, inside the target repo.</summary>
    public static string PlanDir(int n) => $"agent-plans/{n}";

    /// <summary>.env's lines as (key, value): comments and lines with no = are skipped, quotes dropped.</summary>
    public static IEnumerable<(string Key, string Value)> ParseEnv(string text) =>
        from line in Py.SplitLines(text)
        where !line.StartsWith('#') && line.Contains('=')
        let at = line.IndexOf('=')
        select (Py.Strip(line[..at]), Py.Strip(line[(at + 1)..]).Trim('"'));

    // the folder of the binary; ROOKERY_HOME points a dev run and the tests at the repo root
    private static string Home()
    {
        var home = Path.GetFullPath(Environment.GetEnvironmentVariable("ROOKERY_HOME") ?? AppContext.BaseDirectory);
        var env = Path.Combine(home, ".env");
        foreach (var (key, value) in File.Exists(env) ? ParseEnv(Py.ReadText(env)) : [])
        {
            if (key != "" && Environment.GetEnvironmentVariable(key) is null)
                Environment.SetEnvironmentVariable(key, value);
        }
        return home;
    }

    private static string HomeOf(string user) => user == "" ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        : File.ReadLines("/etc/passwd").Select(l => l.Split(':')).FirstOrDefault(l => l[0] == user)?[5]
            ?? throw new RookeryException($"RUN_AS names {user}, but there is no such user");

    private static string Env(string name, string otherwise = "") => Environment.GetEnvironmentVariable(name) ?? otherwise;

    // takes all of them out of the environment; the last one's value
    private static string Pop(params string[] names)
    {
        var value = "";
        foreach (var name in names)
        {
            value = Env(name);
            Environment.SetEnvironmentVariable(name, null);
        }
        return value;
    }

    private static IEnumerable<string> Names(string list) => list.Split(',').Select(Py.Strip).Where(n => n != "");
}
