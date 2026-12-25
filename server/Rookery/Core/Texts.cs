using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>One checkbox of a tasks.md: At is the offset of the character in the box.</summary>
public record TaskLine(int At, bool Done, string Text);

/// <summary>What people and agents write, parsed and never inferred: comments, STATUS replies, task lists.</summary>
public static partial class Texts
{
    /// <summary>A repo a comment may name but never mount: the owner's defaults.</summary>
    public const string Org = ".rookery";

    // a mention made only of these words asks for a review and says nothing more: no note
    private static readonly HashSet<string> Asking = ["please", "pls", "plz", "can", "could", "you", "kindly", "review", "re-review",
        "rereview", "again", "once", "more", "one", "another", "time", "this", "it", "the", "pr", "pull", "request", "ptal", "now",
        "take", "a", "look", "check", "do", "thanks", "thank", "thx"];

    private static readonly Regex Mentions = new($@"(?<![\w-])@{Regex.Escape(Config.AgentUser)}(?![\w-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The STATUS line, alone on its line; bold or code around it is tolerated.</summary>
    [GeneratedRegex(@"^(?:\*\*|`)?STATUS:(?:\*\*)?[ \t]*([\w-]+)[ \t]*(?:\*\*|`)?[ \t]*$", RegexOptions.Multiline)]
    public static partial Regex Marker { get; }

    /// <summary>A marker git leaves in a conflicted file.</summary>
    [GeneratedRegex("^(?:<{7}|>{7})(?: |$)", RegexOptions.Multiline)]
    public static partial Regex Conflict { get; }

    /// <summary>owner/name, whole.</summary>
    [GeneratedRegex(@"\A[\w.-]+/[\w.-]+\z")]
    public static partial Regex Repo { get; }

    /// <summary>What the portal may change, under config_dir(), whole.</summary>
    [GeneratedRegex(@"\A(?:workflow\.json|agents/[a-z0-9][a-z0-9-]*\.md)\z")]
    public static partial Regex ConfigFile { get; }

    /// <summary>Approval is a regex on what the commenter wrote, never a judgement.</summary>
    public static bool Approves(string? body) => Approve.IsMatch(Unquoted(body));

    /// <summary>The comment without its quoted lines and fenced code.</summary>
    public static string Unquoted(string? body) =>
        string.Join("\n", Py.SplitLines(Fence.Replace(body ?? "", "")).Where(l => !Py.LStrip(l).StartsWith('>')));

    /// <summary>The comment without its @rookery-agent, "" when it only asks for a review, null when it does not address Rookery.</summary>
    public static string? Mention(string? body)
    {
        var text = Unquoted(body);
        if (!Mentions.IsMatch(InlineCode.Replace(text, "")))
            return null;
        var note = Py.Strip(Mentions.Replace(text, ""));
        return Word.Matches(note.ToLowerInvariant()).All(w => Asking.Contains(w.Value)) ? "" : note;
    }

    /// <summary>The home owner's repos that text names and this job does not mount: owner/name or its github.com
    /// URL, outside quotes and code. Spelled as known spells it, else as first written.</summary>
    public static List<string> Named(string home, string text, IEnumerable<string> mounted, IEnumerable<string> known)
    {
        var owner = home.Split('/')[0];
        var canon = known.ToLookup(r => r.ToLowerInvariant());
        var have = mounted.Append(home).Select(r => r.ToLowerInvariant()).ToHashSet();
        var found = new OrderedDictionary<string, string>();
        foreach (Match m in Regex.Matches(Unquoted(text), $@"(?<![\w.@/-])(?:(?:https?://)?github\.com/)?{Regex.Escape(owner)}/([\w.-]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            var name = m.Groups[1].Value.TrimEnd('.');
            name = name.EndsWith(".git") ? name[..^4] : name;
            var repo = $"{owner}/{name}";
            if (name is not ("" or Org) && !have.Contains(repo.ToLowerInvariant()))
                found.TryAdd(repo.ToLowerInvariant(), canon[repo.ToLowerInvariant()].LastOrDefault(repo));
        }
        return [.. found.Values];
    }

    /// <summary>The reply without its STATUS line, and without a fence around the whole of it.</summary>
    public static string Unmark(string text, Match? marker = null)
    {
        var reply = Py.Strip(marker is null ? text : text[..marker.Index] + text[(marker.Index + marker.Length)..]);
        var fenced = Fenced.Match(reply);
        return fenced.Success ? Py.Strip(fenced.Groups[1].Value) : reply;
    }

    /// <summary>A plan reply without its questions JSON: only the local CLI's picker reads that.</summary>
    public static string Unasked(string reply) => Py.Strip(Questions.Replace(reply, "\n\n"));

    /// <summary>The checkboxes of a tasks.md, in file order.</summary>
    public static List<TaskLine> Tasks(string text) =>
        [.. TaskLines.Matches(text).Select(m => new TaskLine(m.Groups[1].Index, m.Groups[1].Value is "x" or "X", Py.Strip(m.Groups[2].Value[2..])))];

    public static List<TaskLine> ReadTasks(string dir)
    {
        var path = Path.Combine(dir, "tasks.md");
        return File.Exists(path) ? Tasks(Py.ReadText(path)) : throw new RookeryException("tasks.md is missing — the plan produced no task list");
    }

    /// <summary>The orchestrator marks tasks done, never the agent: one character, the text undisturbed.</summary>
    public static void Tick(string dir, int at)
    {
        var path = Path.Combine(dir, "tasks.md");
        var text = Py.ReadText(path);
        Py.WriteText(path, text[..at] + "x" + text[(at + 1)..]);
    }

    /// <summary>A task's first sentence, plain and cut to SummaryCap: the line a reader scans.</summary>
    public static string Summary(string text)
    {
        var s = FirstSentence.Split(text.Replace("`", ""), 2)[0];
        if (Py.Len(s) <= Config.Defaults.SummaryCap)
            return s;
        s = Py.Head(s, Config.Defaults.SummaryCap - 1);
        return (s.LastIndexOf(' ') is >= 0 and var at ? s[..at] : s) + "…";
    }

    /// <summary>Collapsed on GitHub: title is plain text (a summary renders no markdown), body is markdown.</summary>
    public static string Fold(string title, string body) => $"<details><summary>{Py.Escape(title)}</summary>\n\n{body}\n\n</details>";

    /// <summary>text as GitHub may show it: no path of this box. A worktree's file reads from the repo root, a plan's file
    /// is its name alone, and anything else under the workspace loses the root.</summary>
    public static string Public(string text)
    {
        var box = string.Join(@"[\\/]", Path.GetFullPath(Config.Workspace).TrimEnd('/', '\\').Split('/', '\\').Select(Regex.Escape));
        var worktree = $@"{box}[\\/][\w.-]+[\\/](?:[\w.-]+-)?(?:issue|pr)-\d+(?![\w-])";
        text = Regex.Replace(text, $@"{worktree}[\\/]+(?=[\w.])", "");
        text = Regex.Replace(text, worktree, ".");
        text = Regex.Replace(text, $@"(?:{box}[\\/][\w.-]+[\\/]|(?<![\w./\\-])(?:\.\.?[\\/])*)(?:plans-\d+|agent-plans[\\/]\d+)[\\/]+(?=(?:plan|tasks|decisions)\.md)", "");
        return Regex.Replace(text, box, "…");
    }

    [GeneratedRegex(@"^[\s\x1c-\x1f]*(approve|approved|lgtm|go ahead)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Approve { get; }

    [GeneratedRegex(@"^[ \t]*(```|~~~).*?(?:^[ \t]*\1|\z)", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Fence { get; }

    [GeneratedRegex(@"`[^`\n]*`")]
    private static partial Regex InlineCode { get; }

    [GeneratedRegex(@"[\w-]+")]
    private static partial Regex Word { get; }

    // unwrapped only when no other fence is inside, so a reply that starts and ends with code is left alone
    [GeneratedRegex(@"\A```[\w-]*\n((?:(?!```).)*?)\n?```\z", RegexOptions.Singleline)]
    private static partial Regex Fenced { get; }

    [GeneratedRegex(@"[\s\x1c-\x1f]*<questions>.*?</questions>[\s\x1c-\x1f]*", RegexOptions.Singleline)]
    private static partial Regex Questions { get; }

    [GeneratedRegex(@"^[ \t]*[-*] \[( |x)(\] .+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaskLines { get; }

    [GeneratedRegex(@"(?<=\.)[\s\x1c-\x1f]")]
    private static partial Regex FirstSentence { get; }
}
