using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>A reviewer's STATUS and review JSON, held to its shape and written as markdown.</summary>
public static partial class Review
{
    public const string Unconfirmed = "❔ Rookery did not find this file or line in the code. Check it by hand.";

    /// <summary>path, optional :line or :line-line</summary>
    [GeneratedRegex(@"([^\s\x1c-\x1f,;:()]+)(?::L?(\d+)(?:-L?\d+)?)?")]
    public static partial Regex Where { get; }

    /// <summary>False when a finding's where names a file, or a line past its end, that is not in wt: a guess. Only
    /// tokens with a / or . count as paths, so prose passes.
    /// ponytail: checks wt only, so a finding on a file the change deletes reads as unconfirmed.</summary>
    public static bool Located(string wt, string where)
    {
        var root = Resolve(Path.GetFullPath(wt), Path.GetFullPath(wt)) ?? wt;
        foreach (Match m in Where.Matches(where.Replace("`", "")))
        {
            var p = m.Groups[1].Value.TrimEnd('.');
            if (!p.Contains('/') && !p.Contains('.'))
                continue;
            // links resolved: one that leaves wt must not be read, it could be /dev/zero
            if (Resolve(root, p) is not { } file || file != root && !file.StartsWith(root + Path.DirectorySeparatorChar) || !Path.Exists(file))
                return false;
            if (m.Groups[2].Success)
            {
                var line = m.Groups[2].Value.Aggregate(0.0, (n, c) => n * 10 + char.GetNumericValue(c));
                if (Directory.Exists(file) || line < 1 || line > LineCount(File.ReadAllBytes(file)))
                    return false;
            }
        }
        return true;
    }

    /// <summary>The markdown posted on the PR, or into the PR body under level. A reply off its shape throws. With wt,
    /// a finding whose where is not there is marked ❔: flagged, never dropped.</summary>
    public static string Render(string verdict, string text, string by, OrderedDictionary<string, string>? verdicts = null,
        string level = "##", string? wt = null)
    {
        verdicts ??= Config.Defaults.PrVerdicts;
        var (severity, caps) = (Config.Defaults.Severity, Config.Defaults.ReviewCaps);
        var best = verdicts.GetAt(0).Key;
        RookeryException Bad(string why) => new($"{by}'s reply {why}. Its reply ended:\n\n{Py.Tail(text, 1500)}");

        if (!verdicts.TryGetValue(verdict, out var title))
            throw Bad($"has `STATUS: {verdict}`; it replies {string.Join(", ", verdicts.Keys)}");
        var m = ReviewJson.Match(text);
        if (!m.Success)
            throw Bad("has no <review> JSON");
        JsonNode? parsed;
        try
        {
            parsed = Py.Loads(m.Groups[1].Value, trailing: true);
        }
        catch (JsonException e)
        {
            try   // a model sometimes drops the last } after a whole findings list: a closer added, never content
            {
                parsed = Py.Loads(m.Groups[1].Value + "}", trailing: true);
            }
            catch (JsonException)
            {
                throw Bad($"has <review> JSON that does not parse ({e.Message})");
            }
        }
        if (parsed is not JsonObject r || !IsString(r["summary"]) || r["findings"] is not JsonArray list
            || !list.All(f => f is JsonObject o && IsString(o["severity"]) && severity.ContainsKey(o["severity"]!.GetValue<string>()) && IsString(o["title"])))
        {
            throw Bad("has <review> JSON without a summary, or with a finding that has no title or severity");
        }
        var findings = list.Select(f => (Severity: f!["severity"]!.GetValue<string>(), Where: Str(f["where"]), Title: Str(f["title"]), Detail: Str(f["detail"]))).ToList();
        if (verdict == best && findings.Any(f => f.Severity == "high"))
            throw Bad($"says {best} but has a high finding");

        // the count first, so "nothing to fix" is plain before anyone reads on
        var tally = string.Concat(from s in severity
                                  let k = findings.Count(f => f.Severity == s.Key)
                                  where k > 0
                                  select $" · {s.Value} {k} {s.Key}");
        List<string> output = [$"{level} {title}",
            findings.Count > 0 ? $"🔎 **{findings.Count} finding{(findings.Count == 1 ? "" : "s")}**{tally}" : "✅ **No findings**",
            Cut(Str(r["summary"]), caps["summary"])];
        if (Cut(Str(r["answer"]), caps["answer"]) is { Length: > 0 } answer)
            output.Add("> **Your note:** " + answer.Replace("\n", "\n> "));
        var shown = findings.Take(caps["findings"]).ToList();
        if (shown.Count > 0)
        {
            List<string> rows = ["| # | Severity | Where | Finding |", "|---|---|---|---|"];
            var unsure = false;
            foreach (var (i, f) in shown.Index())
            {
                var where = Cell(f.Where, caps["where"]).Replace("`", "");
                var lost = wt is not null && !Located(wt, f.Where);   // the raw where: a cut one could miss
                unsure |= lost;
                rows.Add($"| {i + 1} | {severity[f.Severity]} {f.Severity} | {(where == "" ? "" : $"`{where}`")}{(lost ? " ❔" : "")} | {Cell(f.Title, caps["title"])} |");
            }
            if (findings.Count > shown.Count)
                rows.Add($"\n{findings.Count - shown.Count} more findings not shown.");
            if (unsure)
                rows.Add($"\n{Unconfirmed}");
            output.Add(string.Join("\n", rows));
            var details = shown.Index().Where(x => x.Item.Detail != "")
                .Select(x => $"**{x.Index + 1}. {Cell(x.Item.Title, caps["title"])}**\n\n{Cut(x.Item.Detail, caps["detail"])}").ToList();
            if (details.Count > 0)
                output.Add("<details><summary>Details</summary>\n\n" + string.Join("\n\n", details) + "\n\n</details>");
        }
        output.Add($"<sub>{by}</sub>");
        return string.Join("\n\n", output) + "\n";
    }

    [GeneratedRegex(@"<review>[\s\x1c-\x1f]*(?:```(?:json)?[\s\x1c-\x1f]*)?(.*?)[\s\x1c-\x1f]*(?:```[\s\x1c-\x1f]*)?</review>", RegexOptions.Singleline)]
    private static partial Regex ReviewJson { get; }

    // cut, never failed: the review is already paid for
    private static string Cut(string s, int cap)
    {
        s = Py.Strip(s);
        return Py.Len(s) <= cap ? s : Py.RStrip(Py.Head(s, cap - 1)) + "…";
    }

    // one table cell: one line, and a | would end the cell
    private static string Cell(string s, int cap) => Cut(string.Join(" ", Py.Split(s)).Replace("|", "\\|"), cap);

    private static bool IsString(JsonNode? n) => n?.GetValueKind() == JsonValueKind.String;

    // str(x or ""): text, and "" for null, false, 0 and an empty list; anything else as JSON
    private static string Str(JsonNode? n) => n switch
    {
        null => "",
        JsonArray { Count: 0 } or JsonObject { Count: 0 } => "",
        _ when IsString(n) => n.GetValue<string>(),
        _ => Py.Dumps(n) is var s && s is "false" or "0" or "0.0" ? "" : Py.Dumps(n),
    };

    // bytes.splitlines(): \n, \r and \r\n only
    private static int LineCount(byte[] b) =>
        b.Where((c, i) => c == '\n' || c == '\r' && (i + 1 == b.Length || b[i + 1] != '\n')).Count() + (b.Length > 0 && b[^1] is not ((byte)'\n' or (byte)'\r') ? 1 : 0);

    // Path(root, p).resolve(): .. and links followed one part at a time. Null: a loop of links.
    private static string? Resolve(string root, string p, int depth = 0)
    {
        var at = Path.IsPathRooted(p) ? Path.GetPathRoot(p)! : root;
        foreach (var part in p.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (part is "" or ".")
                continue;
            if (part == "..")
            {
                at = Path.GetDirectoryName(at) ?? at;
                continue;
            }
            var next = Path.Combine(at, part);
            if (new FileInfo(next).LinkTarget is { } target)
            {
                if (depth >= 40 || Resolve(at, target, depth + 1) is not { } to)
                    return null;
                next = to;
            }
            at = next;
        }
        return at;
    }
}
