namespace FileLab.Engine.FileSystem;

/// <summary>Pause / resume / cancel for a long-running file operation. Workers call <see cref="Checkpoint"/> often.</summary>
public sealed class OperationControl
{
    private readonly ManualResetEventSlim _running = new(true);
    private readonly CancellationTokenSource _cts = new();

    public CancellationToken Token => _cts.Token;
    public bool IsPaused => !_running.IsSet;
    public bool IsCancelled => _cts.IsCancellationRequested;

    public void Pause() => _running.Reset();
    public void Resume() => _running.Set();

    public void Cancel()
    {
        _cts.Cancel();
        _running.Set(); // wake a paused worker so it can notice the cancel
    }

    /// <summary>Blocks while paused; throws <see cref="OperationCanceledException"/> once cancelled.</summary>
    /// <param name="whilePaused">Called when it's found paused, before waiting (to let go of what others wait for).</param>
    public void Checkpoint(Action? whilePaused = null)
    {
        _cts.Token.ThrowIfCancellationRequested();
        while (!_running.Wait(0))
        {
            whilePaused?.Invoke();
            _running.Wait(_cts.Token);
        }
        _cts.Token.ThrowIfCancellationRequested();
    }
}

/// <summary>A snapshot of how far a copy/move/archive job has got.</summary>
/// <param name="Waiting">Not working just now: it waits for another job (that time isn't counted in its speed).</param>
/// <param name="Items">Files and folders are counted, not files only (a delete).</param>
/// <param name="Counting">Only finding out how much there is so far.</param>
/// <param name="FileCost">What making one file takes, as so many bytes more (<see cref="OneFile"/>): thousands of tiny ones take far longer than
/// their size says. 0: the size alone counts.</param>
public readonly record struct OperationProgress(long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string? CurrentItem, bool Waiting = false, bool Items = false, bool Counting = false, long FileCost = 0)
{
    /// <summary>Measured: about 2 MB on a fast SSD; less on a slower drive, where the bytes themselves take longer.</summary>
    public const long OneFile = 1 << 20;

    public double Fraction => BytesTotal > 0 ? Math.Clamp((BytesDone + (double)FilesDone * FileCost) / (BytesTotal + (double)FilesTotal * FileCost), 0, 1) : FilesTotal > 0 ? (double)FilesDone / FilesTotal : 0;
}

/// <summary>What happened: items finished, per-file problems, and whether the user cancelled.</summary>
public sealed class OperationResult
{
    public List<string> Completed { get; } = [];
    public List<(string Path, string Error)> Errors { get; } = [];

    /// <summary>Items Windows refused for want of rights ("access denied" — a protected folder such as Program Files):
    /// not counted as errors, so the app can offer to do them with administrator permission (FileCopier).</summary>
    public List<(string From, string To)> NeedAdmin { get; } = [];

    /// <summary>Folders of which some arrived and some didn't (<see cref="Errors"/> says what; or it was cancelled). Neither
    /// in <see cref="Completed"/> nor lost: made by this job, so it can be undone or carried on with. A move's original is
    /// still all there.</summary>
    public List<(string From, string To)> Partly { get; } = [];

    /// <summary>Items of which nothing arrived.</summary>
    public List<(string From, string To)> Failed { get; } = [];

    /// <summary>Moves that ended as copies (also in <see cref="Completed"/>): the original is whole, where it was.</summary>
    public List<(string From, string To)> OriginalKept { get; } = [];

    /// <summary>Moved folders (also in <see cref="Completed"/>) of whose original something was left behind.</summary>
    public List<(string From, string To)> OriginalLeft { get; } = [];

    /// <summary>Folders inside that Windows wouldn't let File Lab read: left out.</summary>
    public int Unreadable { get; set; }

    /// <summary>Something no one thought of (also in <see cref="Errors"/>): to be logged.</summary>
    public Exception? Unforeseen { get; set; }
    public bool Cancelled { get; set; }
}
