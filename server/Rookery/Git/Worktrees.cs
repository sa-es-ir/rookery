namespace Rookery;

/// <summary>The git worktree each issue gets in each repo it may change.</summary>
public static class Worktrees
{
    /// <summary>The issue's branch and working directory, namespaced by repo, so nothing collides. With home, c is a
    /// companion of home's issue, and the names carry the home's name.</summary>
    public static string Worktree(Ctx c, Ctx? home = null)
    {
        var wt = Path.Combine(Config.WtRoot(c.Repo), Tag(c, home));
        if (Directory.Exists(wt))
            return wt;
        Shell.Log($"#{c.N} creating worktree {wt} from origin/{c.Base}");
        Shared(Config.WtRoot(c.Repo));
        Steering.Fetch(c.Repo, c.Path, c.Base);
        Shell.Sh(["git", "worktree", "add", "-B", $"feature/{Tag(c, home)}", Path.GetFullPath(wt), $"origin/{c.Base}"], cwd: c.Path);
        Sealed(wt);
        return wt;
    }

    /// <summary>An issue's worktree directory, and its branch after `feature/`. A companion's is never `issue-&lt;n&gt;`: that
    /// repo has its own issue n, and retention keys off that name.</summary>
    public static string Tag(Ctx c, Ctx? home = null) => home is null ? $"issue-{c.N}" : $"{home.Repo.Split('/')[1]}-issue-{c.N}";

    /// <summary>The running job's companions, each a Ctx of its own repo with the home's issue number. Only for the home's
    /// issue worktree: never a PR review's or the memory call's.</summary>
    public static List<Ctx> Mates(Ctx c) =>
        [.. (Shell.Active.GetValueOrDefault(c.Repo)?.Steered?.With ?? []).Select(w => new Ctx(w.Repo, c.N, Config.CloneDir(w.Repo), w.Base))];

    /// <summary>Each companion whose worktree exists, and that worktree.</summary>
    public static List<(Ctx Mate, string Wt)> MateWts(Ctx c) =>
        [.. Mates(c).Select(m => (m, Path.Combine(Config.WtRoot(m.Repo), Tag(m, c)))).Where(m => Directory.Exists(m.Item2))];

    /// <summary>dir, made if missing. RUN_AS edits what is under it through the group; setgid keeps what either user makes
    /// there in that group.</summary>
    public static void Shared(string dir)
    {
        Directory.CreateDirectory(dir);
        if (Config.RunAs == "" || OperatingSystem.IsWindows())
            return;
        Shell.Sh(["chgrp", Config.RunAs, dir]);
        File.SetUnixFileMode(dir, UnixFileMode.SetGroup | All | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    /// <summary>The worktree's `.git` file names the gitdir our git trusts: RUN_AS may not rewrite it.</summary>
    public static void Sealed(string wt)
    {
        if (Config.RunAs != "" && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(wt, ".git"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }

    private const UnixFileMode All = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;
}
