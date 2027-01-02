using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rookery;

/// <summary>Nothing to run an owner's calls on: no selected key, no override, not in OWN; or the selected key cannot
/// be read. The comment about it links the keys page.</summary>
public class NoKeyException(string owner, string why = "no API key") : RookeryException($"{why} for {owner}")
{
    public string Owner => owner;

    public string Why => why;
}

/// <summary>The backend and the harness behind each owner's calls, the owners' own keys, and what a call cost.</summary>
public static class Providers
{
    /// <summary>Each is its CLI's own command name.</summary>
    public static readonly string[] Harnesses = ["claude", "copilot", "opencode"];

    /// <summary>The harness's CLI is on this box, for the user the agent runs as.</summary>
    public static Func<string, bool> Installed { get; set; } = harness =>
    {
        try
        {
            return harness == "claude" || Shell.Sh([.. Shell.AsAgent("command -v \"$1\""), harness], check: false) != "";
        }
        catch (System.ComponentModel.Win32Exception)   // no sh: a Windows box without Git's
        {
            return false;
        }
    };

    /// <summary>A provider a call could run on: known, and its key (if it needs one) is in .env.</summary>
    public static bool Ready(string name) =>
        Config.Defaults.Providers.TryGetValue(name, out var p) && (p.Key is null || Config.Keys[name] != "");

    /// <summary>What one claude call on name adds to its env, with key (an owner's own) or else the operator's; empty
    /// for the CLI's own login. A backend that cannot run throws: it must never fall back to the operator's login.</summary>
    public static Dictionary<string, string> Env(string name, string? key = null)
    {
        if (!Config.Defaults.Providers.TryGetValue(name, out var p))
            throw new RookeryException($"provider '{name}' is not one of {string.Join(", ", Config.Defaults.Providers.Keys)}");
        if (p.Key is null)
            return [];
        if (string.IsNullOrEmpty(key))
            key = Config.Keys[name];
        if (key == "")
            throw new RookeryException($"provider {name} needs {p.Key} in .env");
        var env = new Dictionary<string, string> { ["ANTHROPIC_BASE_URL"] = p.Url!, ["ANTHROPIC_API_KEY"] = key };
        foreach (var (alias, model) in p.Models ?? [])
            env[$"ANTHROPIC_DEFAULT_{alias.ToUpperInvariant()}_MODEL"] = model;
        return env;
    }

    /// <summary>`&lt;base64 ciphertext&gt;.&lt;hex HMAC&gt;` of an owner's key, encrypt-then-MAC. The key goes in on stdin and
    /// KEY_SECRET in that one call's env, never argv.</summary>
    public static string Seal(string plain)
    {
        var ct = Shell.Sh(["openssl", "enc", "-aes-256-cbc", "-pbkdf2", "-pass", "env:K", "-a", "-A"],
            env: new Dictionary<string, string> { ["K"] = Config.KeySecret }, input: plain);
        return $"{ct}.{Mac(ct)}";
    }

    /// <summary>The key. Throws with no KEY_SECRET, or on a blob changed, or sealed under another one.</summary>
    public static string Unseal(string blob)
    {
        var at = blob.LastIndexOf('.');
        var ct = at < 0 ? "" : blob[..at];
        if (Config.KeySecret == "" || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(blob[(at + 1)..]), Encoding.UTF8.GetBytes(Mac(ct))))
            throw new RookeryException("the stored key does not match KEY_SECRET");
        return Shell.Sh(["openssl", "enc", "-d", "-aes-256-cbc", "-pbkdf2", "-pass", "env:K", "-a", "-A"],
            env: new Dictionary<string, string> { ["K"] = Config.KeySecret }, input: ct + "\n");
    }

    /// <summary>Its key is derived, so it is not the cipher's password.</summary>
    public static string Mac(string ct) => Convert.ToHexStringLower(HMACSHA256.HashData(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(Config.KeySecret), "mac"u8), Encoding.UTF8.GetBytes(ct)));

    /// <summary>The operator's provider for owner: its `provider:&lt;owner&gt;` override, else (only for an owner in OWN) the
    /// stored default, else PROVIDER. Null: the operator pays for none of its calls. Never the subscription
    /// (`claude`) for an owner outside OWN.</summary>
    public static string? Fallback(string owner)
    {
        using var con = Db.Open();
        var stored = con.Rows("SELECT key, value FROM settings WHERE key IN ($1, 'provider')", $"provider:{owner}")
            .ToDictionary(r => (string)r[0]!, r => (string)r[1]!);
        var name = stored.GetValueOrDefault($"provider:{owner}");
        if (Config.Own.Contains(owner.ToLowerInvariant()))
            return name ?? stored.GetValueOrDefault("provider", Config.ProviderName);
        return name == "claude" ? null : name;
    }

    /// <summary>What repo's owner runs on: its selected key (who pays, chooses), else Fallback(), else NoKeyException.
    /// Id and Key are null on the operator's own keys. Per owner, never per actor: one issue has several, and must
    /// stay on one backend.</summary>
    public static (string Name, long? Id, string? Key) For(string repo)
    {
        var owner = repo.Split('/')[0];
        List<object?[]> selected;
        using (var con = Db.Open())
        {
            selected = con.Rows("SELECT k.id, k.provider, k.secret FROM settings s JOIN keys k ON k.id = s.value "
                + "WHERE s.key = $1 AND k.owner = $2", $"key:{owner}", owner);
        }
        if (selected is [[long id, string provider, string secret]])
        {
            try
            {
                return (provider, id, Unseal(secret));
            }
            catch (RookeryException)
            {
                throw new NoKeyException(owner, "the selected API key cannot be read");
            }
        }
        return (Fallback(owner) ?? throw new NoKeyException(owner), null, null);
    }

    /// <summary>The CLI repo's calls on provider go through: the owner's own `pick:&lt;owner&gt;` when its own key pays, else the
    /// operator's `harness:&lt;owner&gt;` override, else the `harness` default, else claude. The subscription is Claude Code's
    /// own login, so it runs on nothing else.</summary>
    public static string Harness(string repo, string provider, bool ownKey)
    {
        if (Config.Defaults.Providers.GetValueOrDefault(provider)?.Key is null)
            return "claude";
        var owner = repo.Split('/')[0];
        using var con = Db.Open();
        var stored = con.Rows("SELECT key, value FROM settings WHERE key IN ($1, $2, 'harness')", $"pick:{owner}", $"harness:{owner}")
            .ToDictionary(r => (string)r[0]!, r => (string)r[1]!);
        return (ownKey ? stored.GetValueOrDefault($"pick:{owner}") : null) ?? stored.GetValueOrDefault($"harness:{owner}")
            ?? stored.GetValueOrDefault("harness", "claude");
    }

    /// <summary>The harness that last ran session sid: the other one has no such session to resume. Null: never run.</summary>
    public static string? HarnessOf(string sid)
    {
        using var con = Db.Open();
        return con.Rows("SELECT json_extract(detail, '$.harness') FROM steps WHERE what = 'claude' AND json_extract(detail, '$.sid') = $1 "
            + "ORDER BY rowid DESC LIMIT 1", sid) is [[var harness]] ? harness as string ?? "claude" : null;
    }

    /// <summary>USD of one call: the CLI's own figure on Claude, the provider's price table elsewhere. A model the
    /// table lacks throws: no quiet guess.</summary>
    public static double CostOf(string output, string name)
    {
        JsonNode? reply;
        try
        {
            reply = Py.Loads(output);
        }
        catch (JsonException)
        {
            return 0;
        }
        if (Config.Defaults.Providers[name].Price is null)
            return reply!["total_cost_usd"]?.GetValue<double>() ?? 0;
        var usd = 0.0;
        foreach (var (model, use) in reply!["modelUsage"]?.AsObject() ?? [])
        {
            double Tokens(string kind) => use![kind]?.GetValue<double>() ?? 0;
            usd += Usd(PriceOf(name, model), Tokens("inputTokens"), Tokens("cacheReadInputTokens"), Tokens("cacheCreationInputTokens"), Tokens("outputTokens"));
        }
        return usd;
    }

    /// <summary>name's price for model, for a harness that reports no USD of its own. None throws.</summary>
    public static double[] PriceOf(string name, string model)
    {
        var p = Config.Defaults.Providers[name];
        return (p.CopilotPrice ?? p.Price)?.GetValueOrDefault(model)
            ?? throw new RookeryException($"no {name} price for model '{model}': add it to providers in prompts/defaults.json");
    }

    /// <summary>Tokens at price; input is without the cached ones. A cache write with no price of its own is plain input.</summary>
    public static double Usd(double[] price, double input, double read, double write, double output) =>
        (input * price[0] + read * price[1] + write * (price.Length > 3 ? price[3] : price[0]) + output * price[2]) / 1e6;
}
