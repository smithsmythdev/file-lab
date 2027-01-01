namespace FileLab.Engine.FileSystem;

/// <summary>
/// Every change File Lab is making to the user's files right now (copy, move, delete, rename, zip, extract, undo), so
/// nothing closes File Lab in the middle of one: closing asks, Windows shutting down is told
/// (File Lab closed at once whatever was running, leaving a half-copied file under its real name). Any thread.
/// </summary>
public static class FileWork
{
    private sealed class Job(string what, OperationControl? control, bool steps) : IDisposable
    {
        public string What => what;
        public OperationControl? Control => control;
        public bool Steps => steps;
        public void Dispose()
        {
            lock (Now)
            {
                if (!Now.Remove(this)) return;
                _lastEnded = Environment.TickCount64;
                Monitor.PulseAll(Now);
            }
        }
    }

    private static readonly List<Job> Now = [];
    private static long _lastEnded = long.MinValue / 2;

    /// <summary>Work starts; disposing what's returned ends it. With <paramref name="control"/> it can be stopped.
    /// <paramref name="steps"/>: several steps led by the window's own thread (the jobs inside are listed themselves).</summary>
    public static IDisposable Begin(string what, OperationControl? control = null, bool steps = false)
    {
        var job = new Job(what, control, steps);
        lock (Now) Now.Add(job);
        return job;
    }

    public static bool Busy { get { lock (Now) return Now.Count > 0; } }

    /// <summary>The first thing being done, in words ("Copying 3 items to Backup"), or null.</summary>
    public static string? What { get { lock (Now) return (Now.Find(j => j.Control is not null) ?? Now.FirstOrDefault())?.What; } }

    /// <summary>Everything going on has been paused by the user: it won't end by itself.</summary>
    public static bool AllPaused { get { lock (Now) return Now.Exists(j => j.Control is not null) && Now.TrueForAll(j => j.Control?.IsPaused ?? j.Steps); } }

    /// <summary>Can what's going on be stopped (a copy, a zip, a delete)? What an administrator has allowed is Windows' own work: it can only be let finish.</summary>
    public static bool CanStop { get { lock (Now) return Now.Exists(j => j.Control is not null); } }

    /// <summary>Nothing going on, and not for this long: one job often follows another at once (the replaced file to the
    /// Recycle Bin, then the copy).</summary>
    public static bool QuietFor(TimeSpan time) { lock (Now) return Now.Count == 0 && Environment.TickCount64 - _lastEnded >= time.TotalMilliseconds; }

    /// <summary>Asks everything that can be stopped to stop: each ends as its own x would end it, the unfinished file removed.</summary>
    public static void Stop()
    {
        List<OperationControl> all;
        lock (Now) all = [.. Now.Select(j => j.Control).OfType<OperationControl>()];
        foreach (var c in all) c.Cancel();
    }

    /// <summary>Waits here until nothing is touching a file (jobs led by the window's thread, which may be this one, don't count). False: still busy after <paramref name="longest"/>.</summary>
    public static bool Wait(TimeSpan longest)
    {
        long end = Environment.TickCount64 + (long)longest.TotalMilliseconds;
        lock (Now)
            while (Now.Exists(j => !j.Steps))
            {
                long left = end - Environment.TickCount64;
                if (left <= 0) return false;
                Monitor.Wait(Now, (int)Math.Min(left, 1000));
            }
        return true;
    }
}