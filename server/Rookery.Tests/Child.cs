using System.Diagnostics;

/// <summary>This program as the child process a test of Shell needs, on any OS.</summary>
internal static class Child
{
    public static string[] Args(params string[] mode) => [Environment.ProcessPath!, "child", .. mode];

    public static int Run(string[] mode)
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        switch (mode)
        {
            case ["cat"]:
                stdin.CopyTo(stdout);
                return 0;
            case ["bytes", var hex]:
                stdout.Write(Convert.FromHexString(hex));
                return 0;
            case ["env", var name]:
                Console.Write(Environment.GetEnvironmentVariable(name) ?? "unset");
                return 0;
            case ["cwd"]:
                Console.Write(Environment.CurrentDirectory);
                return 0;
            case ["fail", var code, var said, var error]:
                Console.Write(said);
                Console.Error.Write(error);
                return int.Parse(code);
            case ["tree", var file]:   // a tool subprocess of claude's, and claude
                using (var tool = Process.Start(Environment.ProcessPath!, ["child", "sleep"]))
                    File.WriteAllText(file, $"{tool.Id}");
                Thread.Sleep(60_000);
                return 0;
            case ["sleep"]:
                Thread.Sleep(60_000);
                return 0;
            default:
                return 64;
        }
    }
}
