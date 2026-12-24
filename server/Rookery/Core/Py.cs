using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Rookery;

/// <summary>A deliberate failure: a cap, a cancel, a bad workflow, a reply off its shape. Any other
/// exception is a bug, and report() files it.</summary>
public class RookeryException(string message) : Exception(message);

/// <summary>Where Python and .NET disagree on text, files and JSON, Python's way: stored rows, prompts and
/// fixtures/ were written with it. Lengths and cuts count code points, never UTF-16 units.</summary>
public static class Py
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>Path.read_text(encoding="utf-8"): \r\n and \r become \n, a BOM stays.</summary>
    public static string ReadText(string path) => Decode(File.ReadAllBytes(path), path);

    /// <summary>UTF-8 or an error, never a replacement character; line ends as Python's text mode reads them.</summary>
    public static string Decode(byte[] bytes, string what)
    {
        try
        {
            return Utf8.GetString(bytes).Replace("\r\n", "\n").Replace('\r', '\n');
        }
        catch (DecoderFallbackException)
        {
            throw new RookeryException($"{what} is not valid UTF-8");
        }
    }

    public static void WriteText(string path, string text) => File.WriteAllBytes(path, Utf8.GetBytes(text));

    public static bool IsSpace(char c) => char.IsWhiteSpace(c) || c is >= '\x1c' and <= '\x1f';

    public static string LStrip(string s)
    {
        var i = 0;
        while (i < s.Length && IsSpace(s[i]))
            i++;
        return s[i..];
    }

    public static string RStrip(string s)
    {
        var i = s.Length;
        while (i > 0 && IsSpace(s[i - 1]))
            i--;
        return s[..i];
    }

    public static string Strip(string s) => LStrip(RStrip(s));

    /// <summary>str.split(): on runs of whitespace, no empty parts.</summary>
    public static string[] Split(string s) =>
        string.Concat(s.Select(c => IsSpace(c) ? ' ' : c)).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>str.splitlines(): more line ends than \n, and no empty last line.</summary>
    public static List<string> SplitLines(string s)
    {
        var lines = Regex.Split(s, "\r\n|[\n\r\v\f\x1c\x1d\x1e\x85\u2028\u2029]").ToList();
        if (lines[^1] == "")
            lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    public static int Len(string s) => s.Length - s.Where((c, i) => i > 0 && char.IsLowSurrogate(c) && char.IsHighSurrogate(s[i - 1])).Count();

    /// <summary>s[:n]</summary>
    public static string Head(string s, int n)
    {
        var i = 0;
        for (; n > 0 && i < s.Length; n--)
            i += char.IsSurrogatePair(s, i) ? 2 : 1;
        return s[..i];
    }

    /// <summary>s[-n:]</summary>
    public static string Tail(string s, int n) => s[Head(s, Math.Max(0, Len(s) - n)).Length..];

    /// <summary>textwrap.dedent(): a line of any whitespace is blank, only spaces and tabs are margin.</summary>
    public static string Dedent(string s)
    {
        var lines = s.Split('\n').Select(l => Strip(l) == "" ? "" : l).ToArray();
        string? margin = null;
        foreach (var l in lines.Where(l => l != ""))
        {
            var indent = l[..^l.TrimStart(' ', '\t').Length];
            margin = margin is null ? indent : string.Concat(margin.TakeWhile((c, i) => i < indent.Length && indent[i] == c));
        }
        return string.Join("\n", lines.Select(l => l == "" ? "" : l[(margin ?? "").Length..]));
    }

    /// <summary>str.format() as the prompts use it: {name}, {n:,}, {{ and }}. A value is never re-read.</summary>
    public static string Format(string template, params (string Name, object Value)[] args) =>
        Regex.Replace(template, @"\{\{|\}\}|\{([^{}]*)\}|[{}]", m =>
        {
            if (m.Value is "{{" or "}}")
                return m.Value[..1];
            var (name, thousands) = m.Groups[1].Value.EndsWith(":,") ? (m.Groups[1].Value[..^2], true) : (m.Groups[1].Value, false);
            var at = Array.FindIndex(args, a => a.Name == name);
            if (at < 0)
                throw new KeyNotFoundException($"no value for {m.Value} in a prompt");
            return thousands ? Convert.ToInt64(args[at].Value).ToString("N0", CultureInfo.InvariantCulture)
                : Convert.ToString(args[at].Value, CultureInfo.InvariantCulture)!;
        });

    /// <summary>html.escape()</summary>
    public static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#x27;");

    /// <summary>str(uuid.uuid5(NS, name)): a claude session id, one per "repo#n/key".</summary>
    public static string Uuid5(string name)
    {
        var ns = Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8").ToByteArray(bigEndian: true);
        var h = SHA1.HashData([.. ns, .. Utf8.GetBytes(name)])[..16];
        h[6] = (byte)(h[6] & 0x0f | 0x50);
        h[8] = (byte)(h[8] & 0x3f | 0x80);
        return new Guid(h, bigEndian: true).ToString();
    }

    public static JsonArray List(IEnumerable<string> items) => [.. items.Select(i => JsonValue.Create(i))];

    /// <summary>json.loads(): a repeated key's last value wins, where JsonNode.Parse would throw.
    /// JsonException when it does not parse. `trailing`: a model wrote it, so a comma before a closer is let through.</summary>
    public static JsonNode? Loads(string text, bool trailing = false)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 900, AllowTrailingCommas = trailing });
        try
        {
            return Node(doc.RootElement);
        }
        catch (InvalidOperationException e)   // half of a surrogate pair, escaped
        {
            throw new JsonException(e.Message, e);
        }
    }

    /// <summary>json.dumps(): ASCII only, ", " and ": ", floats as Python prints them.</summary>
    public static string Dumps(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "null";
            case JsonObject o:
                return "{" + string.Join(", ", o.Select(p => Quote(p.Key) + ": " + Dumps(p.Value))) + "}";
            case JsonArray a:
                return "[" + string.Join(", ", a.Select(Dumps)) + "]";
        }
        if (node.GetValueKind() == JsonValueKind.String)
            return Quote(node.GetValue<string>());
        var raw = node.ToJsonString();
        return node.GetValueKind() == JsonValueKind.Number && (raw.AsSpan().ContainsAny('.', 'e', 'E') || node.AsValue().TryGetValue(out object? v) && v is double)
            ? Repr(double.Parse(raw, CultureInfo.InvariantCulture)) : raw;
    }

    /// <summary>repr() of a float: 1.0, 1e-07, 1e+16.</summary>
    public static string Repr(double d)
    {
        var parts = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture).Split('E');   // the same shortest digits as Python's
        var whole = parts[0].Split('.');
        var digits = string.Concat(whole).TrimStart('0');
        var exp = whole[0].Length - (string.Concat(whole).Length - digits.Length) + (parts.Length > 1 ? int.Parse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : 0) - 1;
        digits = digits.TrimEnd('0');
        var sign = double.IsNegative(d) ? "-" : "";
        if (digits == "")
            return sign + "0.0";
        if (exp is < -4 or >= 16)
            return $"{sign}{digits[0]}{(digits.Length > 1 ? "." + digits[1..] : "")}e{(exp < 0 ? '-' : '+')}{Math.Abs(exp):00}";
        if (exp < 0)
            return $"{sign}0.{new string('0', -exp - 1)}{digits}";
        digits = digits.PadRight(exp + 2, '0');
        return $"{sign}{digits[..(exp + 1)]}.{digits[(exp + 1)..]}";
    }

    private static JsonNode? Node(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var o = new JsonObject();
                foreach (var p in e.EnumerateObject())
                    o[p.Name] = Node(p.Value);
                return o;
            case JsonValueKind.Array:
                return new JsonArray([.. e.EnumerateArray().Select(Node)]);
            case JsonValueKind.String:
                return JsonValue.Create(e.GetString());
            default:
                return JsonValue.Create(e.Clone());
        }
    }

    private static string Quote(string s)
    {
        var b = new StringBuilder("\"");
        foreach (var c in s)
        {
            b.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                < ' ' or > '~' => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        }
        return b.Append('"').ToString();
    }
}
