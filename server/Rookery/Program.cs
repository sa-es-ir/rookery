// The .NET server, being ported from agent.py and web.py (ai-plans/dotnet-rewrite.md): the webhook and dry runs, no portal yet.
using Rookery;

if (Config.AppId == "" || !File.Exists(Config.AppKey))
{
    Console.Error.WriteLine("set APP_ID and APP_KEY (path to the App's private key .pem) in .env");
    return 1;
}
Shell.CheckUmask();
if (args.Length < 2)
{
    Startup.Serve();
    return 0;
}

// `Rookery owner/repo 12 [comment...]`: a comment with @AGENT_USER reviews 12 if it is a PR, as that comment on a PR would
// (minus the 👀: there is no comment id), a follow-up on a draft PR of ours or on an issue
var (repo, n, comment) = (args[0], int.Parse(args[1]), string.Join(' ', args[2..]));
var queue = new Queue<JobSpec>();
Flows.Submit = queue.Enqueue;
Repos.Sync();
Drain();   // a new clone: Sync() queued its onboarding
if (Texts.Mention(comment) is { } note && GitHub.Gh(repo, ["pr", "view", $"{n}", "--json", "number"], check: false) != "")
{
    Flows.Handle(note != "" && Webhook.IssueOf(repo, n) is { } home ? new("continue", repo, home, Body: comment, Pr: n) : new("pr-review", repo, n, Note: note));
}
else if (args.Length > 2)
{
    Flows.Handle(new("continue", repo, n, Body: comment));
}
else
{
    var issue = Py.Loads(GitHub.Gh(repo, ["issue", "view", $"{n}", "--json", "title,body"]))!;
    Flows.Handle(new("start", repo, n, Title: (string)issue["title"]!, Body: (string?)issue["body"] ?? ""));
}
Drain();   // the memory job
return 0;

// this repo's jobs only: another's clone is not this run's to make
void Drain()
{
    while (queue.TryDequeue(out var job))
    {
        if (job.Repo != repo)
            continue;
        try
        {
            Flows.Handle(job);
        }
        catch (Exception e)
        {
            Shell.Log($"{job.Repo} {job.Kind} FAILED: {e}");
        }
    }
}
