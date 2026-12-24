using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>A GitHub delivery: is it GitHub's, is it new, and which job it asks for.</summary>
public static partial class Webhook
{
    private static readonly OrderedDictionary<string, bool> Seen = [];   // recent X-GitHub-Delivery ids

    public static bool Signed(byte[] raw, string signature) => CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes("sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Config.Secret), raw))),
        Encoding.UTF8.GetBytes(signature));

    /// <summary>A signed delivery, once it is answered. Never throws.</summary>
    public static void Take(string name, string delivery, byte[] raw)
    {
        try
        {
            if (Fresh(delivery))
                Enqueue(name, Py.Loads(Encoding.UTF8.GetString(raw))!);
            else
                Shell.Log($"duplicate delivery {delivery} — ignored");
        }
        catch (Exception e)
        {
            Shell.Log($"dispatch error: {e}");
        }
    }

    /// <summary>False for a delivery id seen recently: GitHub redelivers. In memory: a restart forgetting it is fine.</summary>
    public static bool Fresh(string? delivery, int keep = 1000)
    {
        if (string.IsNullOrEmpty(delivery))
            return true;
        lock (Seen)
        {
            if (!Seen.TryAdd(delivery, true))
                return false;
            if (Seen.Count > keep)
                Seen.RemoveAt(0);
            return true;
        }
    }

    /// <summary>The issue whose draft PR this is, null when Rookery did not open it. A companion's PR has none: its issue is
    /// in the home repo.</summary>
    public static int? IssueOf(string repo, int n)
    {
        var pr = GitHub.Api("GET", $"/repos/{repo}/pulls/{n}", GitHub.Token(repo));
        return (string?)pr["user"]?["login"] == Config.Me && Branch().Match((string?)pr["head"]?["ref"] ?? "") is { Success: true } m
            ? int.Parse(m.Groups[1].Value) : null;
    }

    public static void Enqueue(string name, JsonNode p)
    {
        if (name is "installation" or "installation_repositories")
        {
            Installed(p);
            return;
        }
        if ((string?)p["repository"]?["full_name"] is not { } repo || !Config.Repos.ContainsKey(repo))
            return;
        switch (name)
        {
            case "pull_request":
                PullRequest(repo, p);
                break;
            case "issues":
                Issue(repo, p);
                break;
            case "issue_comment" when (string?)p["action"] == "created":
                Comment(repo, p);
                break;
        }
    }

    private static void Installed(JsonNode p)
    {
        IEnumerable<string> Names(string key) => (p[key]?.AsArray() ?? []).Select(r => (string)r!["full_name"]!);
        var action = (string?)p["action"];
        foreach (var repo in Names("repositories_added").Concat(action == "created" ? Names("repositories") : []).Where(Repos.Wanted))
        {
            Config.Repos.TryAdd(repo, "");   // accept its events now; the queue runs them after the onboarding
            Flows.Submit(new("onboard", repo));
        }
        foreach (var repo in Names("repositories_removed").Concat(action == "deleted" ? Names("repositories") : []))
        {
            Config.Repos.TryRemove(repo, out _);
            Flows.Submit(new("offboard", repo));
        }
    }

    private static void PullRequest(string repo, JsonNode p)
    {
        var (pr, sender, label) = (p["pull_request"]!, Login(p["sender"]), (string?)p["label"]?["name"]);
        var (author, from) = ((string?)pr["user"]?["login"], (string?)pr["head"]!["repo"]?["full_name"]);
        JobSpec Review() => new("pr-review", repo, (int)pr["number"]!, (string?)pr["title"], By: sender);
        switch ((string?)p["action"])
        {
            case "closed":   // our PRs only
                if (author == Config.Me && Branch().Match((string)pr["head"]!["ref"]!) is { Success: true } m)
                    Flows.Submit(new("drop-worktree", repo, int.Parse(m.Groups[1].Value)));
                break;
            case "labeled" when label == GitHub.ReviewLabel:
                if (May(repo, sender))
                    Flows.Submit(Review() with { Label = label });
                break;
            case "labeled" when label == GitHub.Trigger && sender != Config.Me:
                Flows.Submit(new("wrong-label", repo, (int)pr["number"]!, Label: label));
                break;
            case "review_requested" when IsAgent(p["requested_reviewer"]):
                if (May(repo, sender))
                    Flows.Submit(Review() with { Requested = true });
                break;
            // no May(): a writer turned review_prs on, and a same-repo head means its author can push. Not Rookery's own
            // (its reviewer ran already), never a fork's (PrReview refuses them)
            case "opened" when author != Config.Me && from == repo && Db.RepoSettings(repo).ReviewPrs:
                Flows.Submit(Review() with { Auto = true });
                break;
        }
    }

    private static void Issue(string repo, JsonNode p)
    {
        var (action, label, issue) = ((string?)p["action"], (string?)p["label"]?["name"], p["issue"]!);
        var n = (int)issue["number"]!;
        // `labeled` only: an issue created with the label fires `opened` and `labeled`, both before the first job sets a
        // phase, and reacting to both plans it twice. Assigning AGENT_USER is the same as the label
        if (action == "labeled" && label == GitHub.Trigger || action == "assigned" && IsAgent(p["assignee"]))
        {
            if (!GitHub.LabelsOf(repo, n).Overlaps(GitHub.Phases))
                Flows.Submit(new("start", repo, n, (string?)issue["title"], (string?)issue["body"] ?? ""));
        }
        // no May(): adding a label already needs triage, and the reply spends nothing
        else if (action == "labeled" && label == GitHub.ReviewLabel && Login(p["sender"]) != Config.Me)
        {
            Flows.Submit(new("wrong-label", repo, n, Label: label));
        }
    }

    private static void Comment(string repo, JsonNode p)
    {
        var (issue, body, user, id) = (p["issue"]!, (string?)p["comment"]!["body"], Login(p["comment"]!["user"]), (long?)p["comment"]!["id"]);
        var n = (int)issue["number"]!;
        // on a PR only a mention means anything: a follow-up on the draft PR of an issue, when it says what to do, else a review
        if (issue.AsObject().ContainsKey("pull_request"))
        {
            if (Texts.Mention(body) is not { } note || !May(repo, user))
                return;
            // the payload has the author but not the branch: only a PR of ours costs a lookup
            Flows.Submit(note != "" && (string?)issue["user"]?["login"] == Config.Me && IssueOf(repo, n) is { } home ? new("continue", repo, home, Body: body, Comment: id, By: user, Pr: n)
                : new("pr-review", repo, n, (string?)issue["title"], By: user, Note: note, Comment: id));
        }
        // approvals and replies alike: only people who can write to this repo
        else if (user != Config.Me && GitHub.LabelsOf(repo, n).Overlaps(GitHub.Phases) && GitHub.CanWrite(repo, user))
        {
            Flows.Submit(new("continue", repo, n, Body: body, Comment: id, By: user));
        }
    }

    // a PR review spends the repo's cap: the same gate as `approve`
    private static bool May(string repo, string user) => user != Config.Me && GitHub.CanWrite(repo, user);

    private static string Login(JsonNode? user) => ((string?)user?["login"] ?? "").ToLowerInvariant();

    private static bool IsAgent(JsonNode? user) => Login(user) == Config.AgentUser.ToLowerInvariant();

    [GeneratedRegex(@"\Afeature/issue-([0-9]+)\z")]
    private static partial Regex Branch();
}
