using System.Diagnostics;

namespace Bilbo.Services;

/// <summary>
/// Runs copies and moves one at a time, in the order they were started, so several F5 / F6 / drops don't fight over
/// the same disks. Each job's checks (does the target exist, what to skip) happen when its turn comes, not when it
/// was queued. Used from the UI thread only.
/// </summary>
public sealed class TransferQueue
{
    sealed class Job(string description)
    {
        public string Description { get; } = description;
        /// <summary>True: its turn. False: cancelled while waiting.</summary>
        public TaskCompletionSource<bool> Turn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly List<Job> waiting = new();
    Job? running;

    /// <summary>A job started, finished, was queued or was cancelled.</summary>
    public event Action? Changed;
    /// <summary>A job ran: its description, how long it took, and whether it succeeded.</summary>
    public event Action<string, TimeSpan, bool>? Finished;

    public string? Running => running?.Description;
    public IReadOnlyList<string> Waiting => waiting.Select(j => j.Description).ToList();

    /// <summary>
    /// Runs <paramref name="work"/> once every job queued before it has finished. False if it was cancelled while
    /// waiting (see <see cref="CancelWaiting"/>), else what the work returned.
    /// </summary>
    public async Task<bool> RunAsync(string description, Func<Task<bool>> work)
    {
        var job = new Job(description);
        if (running == null) running = job;
        else
        {
            waiting.Add(job);
            Changed?.Invoke();
            if (!await job.Turn.Task) return false;
        }
        Changed?.Invoke();

        long start = Stopwatch.GetTimestamp();
        bool ok = false;
        try { return ok = await work(); }
        finally
        {
            Finished?.Invoke(description, Stopwatch.GetElapsedTime(start), ok);
            running = null;
            if (waiting.Count > 0)
            {
                running = waiting[0];
                waiting.RemoveAt(0);
                running.Turn.SetResult(true);
            }
            else Changed?.Invoke();
        }
    }

    /// <summary>Drops every job that hasn't started; the running one carries on.</summary>
    public void CancelWaiting()
    {
        var dropped = waiting.ToList();
        waiting.Clear();
        foreach (var j in dropped) j.Turn.SetResult(false);
        if (dropped.Count > 0) Changed?.Invoke();
    }
}
