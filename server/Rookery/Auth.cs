using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace Rookery;

/// <summary>Who is signed in. Repos is the list from sign-in; Visible is what of it we serve now.</summary>
public record Session(string Id, string Login, string[] Repos, string Csrf)
{
    public string[] Visible => [.. Repos.Where(Config.Repos.ContainsKey)];

    public bool IsAdmin => Config.Admins.Contains(Login.ToLowerInvariant());
}

/// <summary>Sign-in with GitHub, through the App's OAuth client, and the sessions. The user's token lists the repos of
/// their own installations once and is dropped; signing in again replaces the session with a fresh list.</summary>
public static class Auth
{
    /// <summary>Seconds: a session, and GitHub's own lifetime for a user token.</summary>
    public const int Ttl = 8 * 3600;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static readonly string Back = Config.PublicUrl + "/auth/callback";

    /// <summary>An OAuth code to the user's token.</summary>
    public static Func<string, string> Exchange { get; set; } = Trade;

    /// <summary>The cookie's value. The row is keyed by its hash: the agent can read rookery.db, so nothing in it may be
    /// replayable. Sweeps the expired rows too.</summary>
    public static string NewSession(string login, IEnumerable<string> repos)
    {
        var id = Random(32);
        using var con = Db.Open();
        con.Exec("DELETE FROM sessions WHERE expires < $1", Db.Now);
        con.Exec("INSERT INTO sessions VALUES ($1, $2, $3, $4, $5)", Hash(id), login,
            Py.Dumps(Py.List(repos.Order(StringComparer.Ordinal))), Random(24), Db.Now + Ttl);
        return id;
    }

    public static Session? Session(string cookies)
    {
        if (Cookie(cookies, "rookery_session") is not { Length: > 0 } id)
            return null;
        using var con = Db.Open();
        return con.Rows("SELECT login, repos, csrf FROM sessions WHERE id = $1 AND expires > $2", Hash(id), Db.Now) is [[string login, string repos, string csrf]]
            ? new(id, login, [.. Py.Loads(repos)!.AsArray().Select(r => (string)r!)], csrf) : null;
    }

    public static Reply Login()
    {
        var state = Random(24);
        return new(302, [("Location", "https://github.com/login/oauth/authorize?client_id=" + Uri.EscapeDataString(Config.ClientId)
            + $"&redirect_uri={Uri.EscapeDataString(Back)}&state={state}"), SetCookie("rookery_state", state, 600)], []);
    }

    public static Reply Callback(string url, string cookies)
    {
        if (Web.Query(url, "code") is not { } code || Cookie(cookies, "rookery_state") is not { Length: > 0 } want || !Same(Web.Query(url, "state") ?? "", want))
            return Reply.Text(400, "Sign-in failed: the login state did not match. Start again at /auth/login.");
        var token = Exchange(code);
        var login = (string)GitHub.Api("GET", "/user", token)["login"]!;
        var repos = GitHub.ApiAll("/user/installations", token, "installations")
            .SelectMany(i => GitHub.ApiAll($"/user/installations/{i["id"]}/repositories", token, "repositories"))
            .Select(r => (string)r["full_name"]!).ToHashSet();
        Shell.Log($"{login} signed in ({repos.Count} repos in their installations)");
        using (var con = Db.Open())
        {
            con.Exec("INSERT INTO users VALUES ($1, $2, $2, 1) ON CONFLICT(login) DO UPDATE SET last = excluded.last, logins = logins + 1", login, Db.Now);
        }
        if (Cookie(cookies, "rookery_session") is { } old)   // a refresh replaces the session, it doesn't add one
            End(old);
        return new(302, [("Location", "/portal.html"), SetCookie("rookery_session", NewSession(login, repos), Ttl), SetCookie("rookery_state", "", 0)], []);
    }

    public static Reply Logout(Session s)
    {
        End(s.Id);
        return new(204, [SetCookie("rookery_session", "", 0)], []);
    }

    /// <summary>Compares in constant time.</summary>
    public static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static void End(string id)
    {
        using var con = Db.Open();
        con.Exec("DELETE FROM sessions WHERE id = $1", Hash(id));
    }

    private static string Trade(string code)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = Config.ClientId,
                ["client_secret"] = Config.ClientSecret,
                ["code"] = code,
                ["redirect_uri"] = Back,
            }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = Http.Send(request);
        response.EnsureSuccessStatusCode();
        var body = Py.Loads(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
        return (string?)body["access_token"] ?? throw new RookeryException($"GitHub refused the code: {body["error_description"] ?? body["error"]}");
    }

    private static string Hash(string id) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private static string Random(int bytes) => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(bytes));

    private static string? Cookie(string header, string name) =>
        header.Split(';').Select(c => c.Trim().Split('=', 2)).LastOrDefault(c => c.Length == 2 && c[0] == name)?[1];

    private static (string Name, string Value) SetCookie(string name, string value, int age) =>
        ("Set-Cookie", $"{name}={value}; Path=/; Max-Age={age}; HttpOnly; SameSite=Lax" + (Config.PublicUrl.StartsWith("https://", StringComparison.Ordinal) ? "; Secure" : ""));
}
