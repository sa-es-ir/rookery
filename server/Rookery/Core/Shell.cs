using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Rookery;

/// <summary>args, run in cwd with env on top of ours; its output, stripped. Non-zero throws unless check is false.
/// track = repo makes the process its running job's, so Cancel() can kill it; a job already cancelled never starts it.</summary>
public delegate string ShCall(string[] args, string? cwd = null, bool check = true, IReadOnlyDictionary<string, string>? env = null,
    string? input = null, string? track = null);

/// <summary>What a repo's worker is running, one per repo.</summary>
public class Job(long id)
{
    public long Id { get; } = id;

    /// <summary>The claude call in flight.</summary>
    public Process? Proc { get; set; }

    /// <summary>The login that cancelled it.</summary>
    public string? Cancel { get; set; }

    /// <summary>This job's plugin directory, removed when it ends.</summary>
    public string? Plugin { get; set; }

    /// <summary>What steers this job's agents, pinned once at its start.</summary>
    public Steered? Steered { get; set; }

    /// <summary>The harness its calls run on, pinned with Steered: a switch applies from the next job.</summary>
    public string? Harness { get; set; }

    /// <summary>The repo's notes, as every call in this job reads them.</summary>
    public string Memory { get; set; } = "";
}

/// <summary>Child processes, and the running jobs they belong to.</summary>
public static class Shell
{
    // guards Proc and Cancel, so a cancel cannot land between the check and the start
    private static readonly Lock Gate = new();

    public static ConcurrentDictionary<string, Job> Active { get; } = [];

    public static ShCall Sh { get; set; } = Run;

    /// <summary>Seconds.</summary>
    public static Action<int> Sleep { get; set; } = s => Thread.Sleep(TimeSpan.FromSeconds(s));

    public static void Log(string message) =>
        Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} [{Thread.CurrentThread.Name ?? "MainThread"}] {message}");

    /// <summary>Stops repo's running job if it is job: flags it, so no further claude call starts, and kills the one
    /// in flight. False when that job is not running.</summary>
    public static bool Cancel(string repo, long job, string by)
    {
        lock (Gate)
        {
            if (!Active.TryGetValue(repo, out var a) || a.Id != job)
                return false;
            a.Cancel = by;
            if (a.Proc is not null)
                Kill(a.Proc);
        }
        Log($"{repo} job {job} cancelled by {by}");
        return true;
    }

    public static RookeryException Cancelled(string by) => new($"Cancelled from the Rookery UI by @{by}.");

    /// <summary>The argv in front of a sh script's own arguments, to run it as the agent's user. sudo resets the env (nothing
    /// of .env reaches the agent) and PATH; the umask keeps what the agent writes in a worktree writable by us, who tick,
    /// commit and clean up.</summary>
    public static string[] AsAgent(string script)
    {
        script = script.ReplaceLineEndings("\n");   // built on Windows, run on Linux
        return Config.RunAs == "" ? ["sh", "-c", script, "sh"]
            : ["sudo", "-n", "-H", "-u", Config.RunAs, "--", "sh", "-c", "umask 002; export PATH=\"$HOME/.local/bin:$PATH\"; " + script, "sh"];
    }

    /// <summary>What we check out must stay writable by RUN_AS's group. .NET cannot set a umask, so the unit does.</summary>
    public static void CheckUmask()
    {
        if (Config.RunAs != "" && File.ReadLines("/proc/self/status").First(l => l.StartsWith("Umask:")).Split('\t')[1] != "0002")
            throw new RookeryException("RUN_AS needs umask 0002: UMask=0002 in the systemd unit, or `umask 002` before a manual run");
    }

    /// <summary>What a command prints, byte for byte: git's archives and blobs. No input, never tracked.</summary>
    public static (int Code, byte[] Output) Raw(string[] args, string cwd)
    {
        using var p = Process.Start(new ProcessStartInfo(args[0], args[1..])
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        p.StandardInput.Close();
        var (output, _) = p.ReadAllBytes();
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    private static string Run(string[] args, string? cwd, bool check, IReadOnlyDictionary<string, string>? env, string? input, string? track)
    {
        var start = new ProcessStartInfo(args[0], args[1..])
        {
            WorkingDirectory = cwd ?? "",
            RedirectStandardInput = true,   // never ours: `claude -p` reads it even with the prompt in argv
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StartDetached = track is not null && !OperatingSystem.IsWindows(),   // its own session, for Kill()
        };
        foreach (var (key, value) in env ?? new Dictionary<string, string>())
            start.Environment[key] = value;

        Job? job;
        Process p;
        lock (Gate)
        {
            job = track is null ? null : Active.GetValueOrDefault(track);
            if (job?.Cancel is { } by)
                throw Cancelled(by);
            p = Process.Start(start)!;
            if (job is not null)
                job.Proc = p;
        }
        using (p)
        {
            try
            {
                var reading = p.ReadAllBytesAsync();   // before the input goes in: either pipe can fill up
                try
                {
                    p.StandardInput.Write(input);
                    p.StandardInput.Close();
                }
                catch (IOException)
                {
                    // it quit without reading its input; the exit code says how that went
                }
                var (stdout, stderr) = reading.GetAwaiter().GetResult();
                p.WaitForExit();
                var output = Py.Strip(Py.Decode(stdout, $"{args[0]}'s output"));
                if (check && p.ExitCode != 0)
                    throw new RookeryException($"{args[0]} failed ({p.ExitCode}): {(Py.Strip(Py.Decode(stderr, $"{args[0]}'s error output")) is { Length: > 0 } e ? e : output)}");
                return output;
            }
            finally
            {
                lock (Gate)
                {
                    if (job is not null)
                        job.Proc = null;
                }
            }
        }
    }

    // The whole tree: claude's own tool subprocesses would otherwise outlive it. With RUN_AS, p is sudo (root's, not
    // ours to signal), and with !use_pty claude stays in its session.
    private static void Kill(Process p)
    {
        if (OperatingSystem.IsWindows())
        {
            p.Kill(entireProcessTree: true);
            return;
        }
        string[] kill = ["pkill", "-KILL", "-s", $"{p.Id}"];
        Run(Config.RunAs == "" ? kill : ["sudo", "-n", "-u", Config.RunAs, .. kill], null, false, null, null, null);
    }
}
