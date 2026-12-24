using System.Text.Json.Nodes;
using Rookery;

/// <summary>Asserts that count, and what the tests share.</summary>
internal static class Assert
{
    public static string Home { get; } = FindHome();

    public static string Temp { get; } = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "tmp", Guid.NewGuid().ToString("n"))).FullName;

    public static int Passed { get; private set; }

    public static int Failed { get; private set; }

    public static string S(JsonNode? n) => n!.GetValue<string>();

    public static JsonNode Json(string name) => Py.Loads(File.ReadAllText(Path.Combine(Home, "fixtures", name)))!;

    public static IEnumerable<JsonNode> Fixture(string name) => Json(name).AsArray().Select(f => f!);

    public static JsonArray Strings(IEnumerable<string> items) => [.. items.Select(i => JsonValue.Create(i))];

    public static void Check(bool ok, string why)
    {
        if (ok)
        {
            Passed++;
            return;
        }
        Failed++;
        Console.WriteLine("FAILED " + why);
    }

    public static void Equal<T>(T got, T want, string why) =>
        Check(EqualityComparer<T>.Default.Equals(got, want), $"{why}\n  got  {got}\n  want {want}");

    /// <summary>act must fail with a message holding message. Its exception, for a further look.</summary>
    public static T Throws<T>(Action act, string message, string why)
        where T : Exception
    {
        try
        {
            act();
        }
        catch (T e)
        {
            Check(e.Message.Contains(message), $"{why}\n  got  {e.Message}\n  want {message}");
            return e;
        }
        Check(false, why + ": no exception");
        return null!;
    }

    public static void Throws(Action act, string message, string why) => Throws<RookeryException>(act, message, why);

    private static string FindHome()
    {
        var home = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(home, "prompts", "defaults.json")))
            home = Path.GetDirectoryName(home) ?? throw new("run it from a build inside the repo");
        return home;
    }
}
