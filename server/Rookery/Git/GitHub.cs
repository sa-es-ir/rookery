using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Rookery;

public delegate string GhCall(string repo, string[] args, bool check = true, string? input = null);

public delegate JsonNode ApiCall(string method, string path, string bearer, JsonNode? data = null);

/// <summary>GitHub as the App: its tokens, `gh`, the REST API, labels and comments. A token reaches a child process only
/// through that call's env.</summary>
public static class GitHub
{
    /// <summary>The labels that are the state machine; never one on a PR.</summary>
    public static readonly string[] Phases = ["rookery:planning", "rookery:awaiting-input", "rookery:awaiting-approval",
        "rookery:implementing", "rookery:reviewing", "rookery:done", "rookery:changes-wanted", "rookery:error"];

    /// <summary>On an issue: plan it. ReviewLabel, on a PR: review it.</summary>
    public const string Trigger = "rookery:trigger";

    public const string ReviewLabel = "rookery:pr-review";

    // redirects are followed in Request(): HttpClient would drop the Authorization header on one
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };

    public static Uri Root { get; set; } = new("https://api.github.com");

    /// <summary>repo to its installation token.</summary>
    public static ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> Tokens { get; } = [];

    public static ApiCall Api { get; set; } = Request;

    /// <summary>Every comment, review and PR body is its input: the one place this box's paths are taken out.</summary>
    public static GhCall Gh { get; set; } = (repo, args, check, input) =>
        Shell.Sh(["gh", .. args, "--repo", repo], check: check, env: Auth(repo), input: input is null ? null : Texts.Public(input));

    public static Func<string, string> Token { get; set; } = Mint;

    public static Func<string, string, bool> CanWrite { get; set; } = HasWrite;

    public static Func<string, int, HashSet<string>> LabelsOf { get; set; } = (repo, n) =>
        [.. Py.Loads(Gh(repo, ["issue", "view", $"{n}", "--json", "labels"]))!["labels"]!.AsArray().Select(l => (string)l!["name"]!)];

    public static Action<Ctx, string> Comment { get; set; } = (c, body) =>
    {
        Shell.Log($"#{c.N} commenting{(c.Pr is null ? "" : $" on PR #{c.Pr}")} ({Py.Len(body)} chars)");
        Gh(c.Repo, [c.Pr is null ? "issue" : "pr", "comment", $"{c.Pr ?? c.N}", "--body-file", "-"], input: body);
    };

    public static Action<Ctx, string> SetPhase { get; set; } = Move;

    /// <summary>The App's RS256 JWT, signed by openssl.</summary>
    public static string Jwt()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var claims = Py.Dumps(new JsonObject { ["iat"] = now - 60, ["exp"] = now + 540, ["iss"] = Config.AppId });
        var head = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8) + "." + Base64Url(Encoding.UTF8.GetBytes(claims));
        var signed = Shell.Sh(["openssl", "dgst", "-sha256", "-hex", "-sign", Config.AppKey], input: head);   // "…= <hex>"
        return head + "." + Base64Url(Convert.FromHexString(signed[(signed.LastIndexOf(' ') + 1)..]));
    }

    /// <summary>Every page of a list endpoint; key names the list in a wrapped response.</summary>
    public static List<JsonNode> ApiAll(string path, string bearer, string? key = null)
    {
        var all = new List<JsonNode>();
        for (var page = 1; ; page++)
        {
            var r = Api("GET", $"{path}?per_page=100&page={page}", bearer);
            var items = (key is null ? r : r[key]!).AsArray();
            all.AddRange(items.Select(i => i!));
            if (items.Count < 100)
                return all;
        }
    }

    /// <summary>What one gh or git call adds to its env: GH_TOKEN for gh, an https auth header for git. GIT_CONFIG_*
    /// keeps the header out of argv and out of the clone's .git/config.</summary>
    public static Dictionary<string, string> Auth(string repo)
    {
        var token = Token(repo);
        return new()
        {
            ["GH_TOKEN"] = token,
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraheader",
            ["GIT_CONFIG_VALUE_0"] = "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"x-access-token:{token}")),
        };
    }

    /// <summary>👀 on issues/… ("picked up", or "queued and running"). Cosmetic, so never fatal.</summary>
    public static void Eyes(Ctx c, string on)
    {
        try
        {
            Api("POST", $"/repos/{c.Repo}/{on}/reactions", Token(c.Repo), new JsonObject { ["content"] = "eyes" });
        }
        catch (Exception e)
        {
            Shell.Log($"#{c.N} 👀 failed: {e.Message}");
        }
    }

    /// <summary>Takes a label off an issue or a PR. REST, never `gh pr edit`: gh 2.45 (Ubuntu's) asks for classic Projects
    /// there, which GitHub now refuses. Never throws.</summary>
    public static void Unlabel(string repo, int n, string label)
    {
        try
        {
            Api("DELETE", $"/repos/{repo}/issues/{n}/labels/{Uri.EscapeDataString(label)}", Token(repo));
        }
        catch (Exception e)
        {
            Shell.Log($"{repo}#{n} removing {label} failed: {e.Message}");
        }
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);

    private static JsonNode Request(string method, string path, string bearer, JsonNode? data)
    {
        var url = new Uri(Root, path);
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(new(method), url);
            request.Headers.Authorization = new("Bearer", bearer);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.UserAgent.ParseAdd("rookery");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            if (data is not null)
                request.Content = new StringContent(Py.Dumps(data), Encoding.UTF8, "application/json");
            using var response = Http.Send(request);
            // a renamed repo; the token goes to no other host
            if (method == "GET" && hop < 5 && response.Headers.Location is { } to && (int)response.StatusCode is 301 or 302 or 307 or 308
                && new Uri(url, to) is var next && next.Authority == Root.Authority && next.Scheme == Root.Scheme)
            {
                url = next;
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP Error {(int)response.StatusCode}: {response.ReasonPhrase}", null, response.StatusCode);
            return Py.Loads(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
        }
    }

    // re-minted when under 10 minutes remain: an implementation outlives the 1h token, so every gh/git call asks again
    private static string Mint(string repo)
    {
        if (Tokens.TryGetValue(repo, out var t) && t.Expires - DateTimeOffset.UtcNow >= TimeSpan.FromMinutes(10))
            return t.Token;
        var jwt = Jwt();
        var installation = Api("GET", $"/repos/{repo}/installation", jwt)["id"];
        var r = Api("POST", $"/app/installations/{installation}/access_tokens", jwt);
        t = ((string)r["token"]!, DateTimeOffset.Parse((string)r["expires_at"]!, CultureInfo.InvariantCulture));
        Tokens[repo] = t;
        Shell.Log($"{repo} minted installation token");
        return t.Token;
    }

    // write, maintain or admin on this repo: the only people who may steer it. maintain reports as "write"; a
    // non-collaborator gets read or none
    private static bool HasWrite(string repo, string user)
    {
        try
        {
            return (string?)Api("GET", $"/repos/{repo}/collaborators/{user}/permission", Token(repo))["permission"] is "admin" or "write";
        }
        catch (HttpRequestException e) when (e.StatusCode is not null)
        {
            Shell.Log($"{repo} permission lookup for {user} failed: {e.Message}");
            return false;
        }
    }

    private static void Move(Ctx c, string phase)
    {
        string[] args = ["issue", "edit", $"{c.N}", "--add-label", phase,
            .. Phases.Where(p => p != phase).Intersect(LabelsOf(c.Repo, c.N)).SelectMany(p => new[] { "--remove-label", p })];
        // GitHub's GraphQL 500s now and then, and a lost label strands the issue. The edit is idempotent, so it is
        // retried; a comment never is, since a retry could post it twice.
        foreach (var wait in new[] { 5, 20, 0 })
        {
            try
            {
                Gh(c.Repo, args);
                break;
            }
            catch (RookeryException) when (wait > 0)
            {
                Shell.Log($"#{c.N} phase {phase} failed — retrying in {wait}s");
                Shell.Sleep(wait);
            }
        }
        Db.Step(c.Repo, "phase", ("label", phase));
        Shell.Log($"#{c.N} phase: {phase}");
    }
}
