using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Rookery;

/// <summary>Our own bugs. A deliberate failure throws RookeryException (caps, cancels, a bad workflow, a missing STATUS…);
/// anything else is a bug in this code, filed on BugRepo once.</summary>
public static class Bugs
{
    /// <summary>New issues per UTC day; past it, only the log.</summary>
    public const int Cap = 3;

    // seconds between two "Again" comments on one bug's issue
    private const int Again = 3600;

    private static readonly Lock Filing = new();   // two repos' workers failing on one bug at once open one issue

    public static Func<double> Clock { get; set; } = () => Db.Now;

    /// <summary>ponytail: a bug thrown as a RookeryException (Sh() on an argv we built wrong) is missed; the run log's trace
    /// still shows it.</summary>
    public static bool IsBug(Exception e) => e is not RookeryException;

    /// <summary>`File.cs:Method` of the innermost frame of ours. No line: lines move between deploys.</summary>
    public static string Origin(Exception e) => Frames(e) is { Count: > 0 } f ? $"{f[^1].File}:{f[^1].Method}" : "?";

    /// <summary>Opens one issue on BugRepo per bug, labelled Trigger so its plan is waiting; a repeat while it is open is a
    /// comment on it. The repo is public: only what is ours goes there, never the message, the tenant's repo or a path.
    /// Never throws: filing a bug must not change the tenant's job.</summary>
    public static void Report(Exception e, string kind, long? job)
    {
        if (Config.BugRepo == "")
            return;
        try
        {
            var (where, type) = (Origin(e), e.GetType().Name);
            var print = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{type}:{where}")))[..10];
            var build = typeof(Bugs).Module.ModuleVersionId.ToString("n")[..12];
            lock (Filing)
            {
                using var con = Db.Open();
                string? One(string sql, object? arg) => con.Rows(sql, arg) is [var row, ..] ? $"{row[0]}" : null;
                const string Setting = "SELECT value FROM settings WHERE key = $1";
                void Save(string key, string value) => con.Exec("INSERT OR REPLACE INTO settings VALUES ($1, $2)", key, value);
                var (act, today) = (One("SELECT act FROM jobs WHERE id = $1", job) ?? "?", $"bugs:{Db.Today()}");
                var made = int.Parse(One(Setting, today) ?? "0");
                var seen = One(Setting, $"bug:{print}") is { } row ? Py.Loads(row) : null;
                int n;
                // a closed issue is a fixed bug: its return is a regression, so a fresh issue
                // (a deleted one too: gh fails, and check: false gives "")
                if (seen is not null && GitHub.Gh(Config.BugRepo, ["issue", "view", $"{seen["n"]}", "--json", "state", "-q", ".state"], check: false) == "OPEN")
                {
                    n = (int)seen["n"]!;
                    if (Clock() - (double)seen["at"]! < Again)
                    {
                        Shell.Log($"bug {print} again (#{n}), commented within the hour");
                        return;
                    }
                    GitHub.Gh(Config.BugRepo, ["issue", "comment", $"{n}", "--body-file", "-"], input: $"Again: job #{job}, build `{build}`.");
                }
                else if (made >= Cap)
                {
                    Shell.Log($"bug {print} ({type} in {where}) not filed: {Cap} today already");
                    return;
                }
                else
                {
                    var trace = string.Join("\n", Frames(e).Select(f => $"{f.File}:{f.Line} in {f.Method}"));
                    var url = GitHub.Gh(Config.BugRepo, ["issue", "create", "--title", $"Bug: {type} in {where.Split(':')[^1]}", "--body-file", "-",
                        "--label", GitHub.Trigger], input: $"**{type}** in `{where}` · fingerprint `{print}`\n\n"
                        + $"Job #{job} · `{kind}` · act `{act}` · build `{build}`\n\n```\n{trace}\n```\n\n<!-- rookery:bug {print} -->");
                    n = int.Parse(url.TrimEnd('/').Split('/')[^1]);
                    Save(today, $"{made + 1}");
                }
                Save($"bug:{print}", Py.Dumps(new JsonObject { ["n"] = n, ["at"] = Clock() }));
                Shell.Log($"bug {print} → {Config.BugRepo}#{n}");
            }
        }
        catch (Exception x)
        {
            Shell.Log($"filing bug failed: {x.Message}");
        }
    }

    // this code's frames, innermost last: never source lines or locals. A lambda counts as the method it is in.
    private static List<(string File, int Line, string Method)> Frames(Exception e)
    {
        var frames = new List<(string, int, string)>();
        foreach (var f in new StackTrace(e, true).GetFrames().Reverse())
        {
            var type = f.GetMethod()?.DeclaringType;
            if (type?.Namespace != nameof(Rookery))
                continue;
            while (type.DeclaringType is { } outer)
                type = outer;
            var name = f.GetMethod()!.Name;
            frames.Add(($"{type.Name}.cs", f.GetFileLineNumber(), name.StartsWith('<') ? name[1..name.IndexOf('>')] : name));
        }
        return frames;
    }
}
