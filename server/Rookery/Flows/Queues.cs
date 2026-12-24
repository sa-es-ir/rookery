namespace Rookery;

/// <summary>Repos run in parallel, one job at a time within a repo: two jobs on one issue would race on its worktree and
/// labels.</summary>
public static class Queues
{
    private static readonly Lock Gate = new();

    // a repo is here while its worker runs, so a job can never land on the queue of a worker that is leaving
    private static readonly Dictionary<string, Queue<JobSpec>> Waiting = [];

    /// <summary>Onto the repo's own queue. Its worker lives only as long as there are jobs.</summary>
    public static void Submit(JobSpec job)
    {
        lock (Gate)
        {
            if (Waiting.TryGetValue(job.Repo, out var queue))
            {
                queue.Enqueue(job);
                return;
            }
            Waiting[job.Repo] = new([job]);
            new Thread(() => Work(job.Repo)) { Name = job.Repo, IsBackground = true }.Start();
        }
    }

    private static void Work(string repo)
    {
        while (true)
        {
            JobSpec? job;
            lock (Gate)
            {
                if (!Waiting[repo].TryDequeue(out job))
                {
                    Waiting.Remove(repo);
                    return;
                }
            }
            try
            {
                Flows.Handle(job);
            }
            catch (Exception e)   // e.g. the error comment itself failed: never let the worker die
            {
                Shell.Log($"{job.Repo} {job.Kind} FAILED: {e}");
            }
        }
    }
}
