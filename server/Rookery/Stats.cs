using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Rookery;

/// <summary>The portal's Stats tab, and the landing page's totals. Nothing is stored.
/// ponytail: computed on request and cached; compute ahead if git log gets slow on a huge repo.</summary>
public static class Stats
{
    private const int Ttl = 300;
    private const int PulseTtl = 3600;

    // what git log and GitHub said; the run log is our own db, read fresh every time
    private static readonly ConcurrentDictionary<(string Repo, int Days), (double At, string Sha, JsonObject Got)> Cache = [];

    // one GitHub search per owner, so kept longer than stats
    private static Merges merges = new(0, null);

    public static Func<double> Clock { get; set; } = () => Db.Now;

    private static string Bot => $"app/{Config.Me.Replace("[bot]", "")}";

    /// <summary>repo over the last days, or {"error"} while it is cloning. A hit skips the fetch as well as the GitHub
    /// calls: the numbers are up to Ttl seconds old.</summary>
    public static JsonObject Repo(string repo, int days)
    {
        var (branch, path) = (Config.Repos[repo], Config.CloneDir(repo));
        if (branch == "" || !Directory.Exists(path))
            return new() { ["error"] = Web.Cloning };
        var now = Clock();
        var since = now - days * 86400.0;
        if (!Cache.TryGetValue((repo, days), out var hit) || now - hit.At > Ttl)
        {
            try
            {
                Steering.Fetch(repo, path, branch);
            }
            catch (Exception e)   // stats from the last fetch beat no stats
            {
                Shell.Log($"{repo} stats: fetch failed, using the last one: {e.Message}");
            }
            var sha = Shell.Sh(["git", "rev-parse", $"origin/{branch}"], cwd: path);
            var got = History(path, branch, days, now);
            GitHubs(got, repo, since);
            foreach (var (key, old) in Cache)
            {
                if (now - old.At > Ttl)
                    Cache.TryRemove(key, out _);
            }
            Cache[(repo, days)] = hit = (now, sha, got);
        }
        var all = new JsonObject { ["repo"] = repo, ["base"] = branch, ["sha"] = hit.Sha, ["days"] = days };
        foreach (var (key, value) in hit.Got)
            all[key] = value?.DeepClone();
        all["rookery"] = RunLog(repo, since);
        return all;
    }

    /// <summary>Instance-wide totals only: no repo, owner, title or login.</summary>
    public static JsonObject Pulse()
    {
        using var con = Db.Open();
        var steps = con.Rows("SELECT what, COUNT(*) FROM steps WHERE what IN ('claude', 'tick', 'commit', 'posted') GROUP BY what")
            .ToDictionary(r => (string)r[0]!, r => (long)r[1]!);
        long One(string sql) => (long)con.Rows(sql)[0][0]!;
        if (Clock() - merges.At > PulseTtl)
        {
            var count = merges.Count;
            try
            {
                // one installation per owner, so any repo's token.
                // ponytail: one search per owner, fine to a few dozen owners; record merged on the closed event past that
                count = Config.Repos.Keys.GroupBy(r => r.Split('/')[0]).Sum(o => (long)GitHub.Api("GET", "/search/issues?per_page=1&q="
                    + Uri.EscapeDataString($"is:pr is:merged author:{Bot} user:{o.Key}"), GitHub.Token(o.First()))["total_count"]!);
            }
            catch (Exception e)   // the last good count beats none
            {
                Shell.Log($"pulse: merged search failed: {e.Message}");
            }
            merges = new(Clock(), count);
        }
        return new()
        {
            ["repos"] = Config.Repos.Count,
            ["agents"] = Directory.GetFiles(Path.Combine(Config.Here, "agents"), "*.md").Length,
            ["skills"] = Api.SkillFiles().Count(),
            ["providers"] = Config.Defaults.Providers.Count,   // what a run can use: an owner brings a key the operator lacks
            ["issues"] = One("SELECT COUNT(*) FROM (SELECT DISTINCT repo, n FROM jobs WHERE act = 'plan')"),
            ["prs"] = One("SELECT COUNT(DISTINCT json_extract(detail, '$.url')) FROM steps WHERE what = 'pr'"),
            ["merged"] = merges.Count,
            ["reviews"] = steps.GetValueOrDefault("posted"),
            ["tasks"] = steps.GetValueOrDefault("tick"),
            ["commits"] = steps.GetValueOrDefault("commit"),
            ["calls"] = steps.GetValueOrDefault("claude"),
        };
    }

    // branch's non-merge commits in the window. Author names only, never emails
    private static JsonObject History(string path, string branch, int days, double now)
    {
        var log = Shell.Sh(["git", "log", $"origin/{branch}", "--no-merges", $"--since={days}.days", "--format=%x00%an%x09%ct", "--numstat"], cwd: path);
        // 30 days: 5 weeks, 90: 13 weeks, 365: 12 months; the oldest week can be part of one
        var (n, width) = days > 90 ? (12, days * 86400 / 12.0) : ((days + 6) / 7, 7 * 86400.0);
        var trend = new int[n];
        OrderedDictionary<string, Tally> authors = [], files = [];
        static Tally Of(OrderedDictionary<string, Tally> all, string key) => all.TryGetValue(key, out var t) ? t : all[key] = new();
        foreach (var commit in log.Split('\0').Skip(1))
        {
            var lines = Py.Strip(commit).Split('\n');
            var at = lines[0].LastIndexOf('\t');
            var ago = Math.Floor((now - long.Parse(lines[0][(at + 1)..], CultureInfo.InvariantCulture)) / width);
            trend[n - 1 - (int)Math.Clamp(ago, 0, n - 1)]++;
            var author = Of(authors, lines[0][..Math.Max(at, 0)]);
            author.Commits++;
            foreach (var line in lines.Skip(1).Where(l => l != ""))
            {
                var part = line.Split('\t', 3);
                int Count(int i) => part[i] == "-" ? 0 : int.Parse(part[i], CultureInfo.InvariantCulture);   // "-": a binary file
                var file = Of(files, part[2]);
                file.Commits++;
                foreach (var t in new[] { author, file })
                    (t.Added, t.Removed) = (t.Added + Count(0), t.Removed + Count(1));
            }
        }
        return new()
        {
            ["commits"] = trend.Sum(),
            ["authors"] = authors.Count,
            ["added"] = authors.Values.Sum(a => a.Added),
            ["removed"] = authors.Values.Sum(a => a.Removed),
            ["unit"] = days > 90 ? "month" : "week",
            ["trend"] = new JsonArray([.. trend.Select((k, i) => new JsonObject { ["from"] = (long)(now - (n - i) * width), ["commits"] = k })]),
            ["top_authors"] = new JsonArray([.. authors.OrderByDescending(a => a.Value.Commits).ThenByDescending(a => a.Value.Churn).Take(5)
                .Select(a => new JsonObject { ["name"] = a.Key, ["commits"] = a.Value.Commits, ["added"] = a.Value.Added, ["removed"] = a.Value.Removed })]),
            ["top_files"] = new JsonArray([.. files.OrderByDescending(f => f.Value.Churn).ThenByDescending(f => f.Value.Commits).Take(8)
                .Select(f => new JsonObject { ["path"] = f.Key, ["commits"] = f.Value.Commits, ["churn"] = f.Value.Churn })]),
        };
    }

    // GitHub's own numbers into got. A part that fails is null; it never fails the page
    private static void GitHubs(JsonObject got, string repo, double since)
    {
        var day = DateTime.UnixEpoch.AddSeconds(since).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // merged PRs, not commits: Rookery commits as the server's git user, and a squash merge changes the sha
        JsonArray Merged(params string[] more) => Py.Loads(GitHub.Gh(repo, ["pr", "list", "--state", "merged", "--search", $"merged:>={day}",
            "--json", "additions,deletions", "--limit", "500", .. more]))!.AsArray();
        void Part(string name, Func<JsonNode> read)
        {
            got[name] = null;
            try
            {
                got[name] = read();
            }
            catch (Exception e)
            {
                Shell.Log($"{repo} stats: {name} failed: {e.Message}");
            }
        }
        Part("facts", () =>
        {
            var r = GitHub.Api("GET", $"/repos/{repo}", GitHub.Token(repo));
            // GitHub's open_issues_count counts open PRs too
            return new JsonObject { ["stars"] = (long)r["stargazers_count"]!, ["forks"] = (long)r["forks_count"]!, ["open_issues"] = (long)r["open_issues_count"]! };
        });
        Part("languages", () => GitHub.Api("GET", $"/repos/{repo}/languages", GitHub.Token(repo)));
        Part("bot", () =>
        {
            var (every, mine) = (Merged(), Merged("--author", Bot));
            var (lines, changed) = (mine.Sum(p => (long)p!["additions"]! + (long)p["deletions"]!), (int)got["added"]! + (int)got["removed"]!);
            return new JsonObject
            {
                ["merged"] = every.Count,
                ["prs"] = mine.Count,
                ["lines"] = lines,
                ["pr_share"] = every.Count > 0 ? (double)mine.Count / every.Count : null,
                ["line_share"] = changed > 0 ? Math.Min(1, (double)lines / changed) : null,
            };
        });
    }

    // what Rookery did on repo in the window
    private static JsonObject RunLog(string repo, double since)
    {
        using var con = Db.Open();
        var jobs = con.Rows("SELECT n, act, status FROM jobs WHERE repo = $1 AND started >= $2", repo, since);
        var steps = con.Rows("SELECT what, detail FROM steps WHERE what IN ('claude', 'pr', 'posted') AND job IN "
            + "(SELECT id FROM jobs WHERE repo = $1 AND started >= $2)", repo, since).ToLookup(s => (string)s[0]!, s => Py.Loads((string)s[1]!)!);
        var usd = steps["claude"].Sum(d => (double?)d["usd"] ?? 0);
        var prs = steps["pr"].Select(d => (string)d["url"]!).Distinct().Count();   // approving again comments on the open PR: the same URL
        static JsonObject Counts(IEnumerable<string> of) => new(of.CountBy(x => x).Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value)));
        return new()
        {
            ["runs"] = Counts(jobs.Select(j => (string)j[2]!)),
            ["issues"] = jobs.Where(j => j[1] is "plan").Select(j => j[0]).Distinct().Count(),
            ["prs"] = prs,
            ["reviews"] = steps["posted"].Count(),
            ["verdicts"] = Counts(steps["posted"].Select(d => (string)d["verdict"]!)),
            ["usd"] = Math.Round(usd, 4),
            ["per_pr"] = prs > 0 ? Math.Round(usd / prs, 4) : null,
        };
    }

    private record Merges(double At, long? Count);

    private class Tally
    {
        public int Commits { get; set; }

        public int Added { get; set; }

        public int Removed { get; set; }

        public int Churn => Added + Removed;
    }
}
