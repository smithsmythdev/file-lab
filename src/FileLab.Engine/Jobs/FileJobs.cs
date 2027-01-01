using System.Diagnostics;
using FileLab.Engine.Archives;
using FileLab.Engine.FileSystem;
using FileLab.Engine.Naming;

namespace FileLab.Engine.Jobs;

/// <summary>What a job needs from the window that starts it: answers, and somewhere to say things. Called on the thread that
/// started the job.</summary>
public interface IJobHost
{
    /// <summary>The window Windows' own boxes belong to; 0: none.</summary>
    nint Window { get; }
    /// <summary>A note about how something went.</summary>
    void Say(string note);
    /// <summary>A yes or no question.</summary>
    bool Ask(string title, string text, string yes, string no = "Cancel", bool danger = false, bool yesByDefault = true);
    /// <summary>Something that has to be read.</summary>
    void Tell(string title, string text);
    /// <summary>Names already taken: what to do with each. Null: do nothing at all.</summary>
    Dictionary<Clash, ClashChoice>? AskClashes(IReadOnlyList<Clash> clashes, bool move, bool hasRecycleBin);
    /// <summary>The password of an archive; null: never mind.</summary>
    string? AskPassword(string archive, bool wasWrong);
    /// <summary>A job has begun: it can be paused and cancelled, and tells how far it is.</summary>
    void Started(JobProgress job);
    void Ended(JobProgress job, OperationResult result);
    /// <summary>These have just arrived.</summary>
    void Select(IEnumerable<string> paths);
    Task RefreshAsync();
    /// <summary>Details for whoever is looking for a fault.</summary>
    void Log(string line);
}

/// <summary>One running job. Reports come from any thread.</summary>
public sealed class JobProgress(string title, bool canStop = true) : IProgress<OperationProgress>
{
    public string Title => title;
    public bool CanStop => canStop;
    public OperationControl Control { get; } = new();
    public OperationProgress Latest { get; private set; }
    /// <summary>Tries again what didn't go; null: nothing to try again.</summary>
    public Action? Retry { get; set; }
    public void Report(OperationProgress value) => Latest = value;
}

/// <summary>
/// Everything that can be done to files here. Each call looks first (is it allowed, are names taken, is there room), asks
/// what has to be asked, does the work, and leaves one step to undo.
/// </summary>
/// <param name="fence">Why a path may not be changed, or null (<see cref="Checks.TestFolders"/>).</param>
public sealed partial class FileJobs(IJobHost host, Func<string, string?> fence)
{
    public UndoService Steps { get; } = new();

    /// <summary>How a second item of one name is numbered.</summary>
    public DuplicateNamingStyle Naming { get; set; } = DuplicateNamingStyle.SpaceNumber;
    private DuplicateNamingStyle NewItemNaming => NameCollision.ForNewItems(Naming);
    private const string UndoKey = "Ctrl+Z";

    // ---- What may be touched ----

    /// <summary>Said, and true, if any of these may not be changed.</summary>
    private bool Blocked(IEnumerable<string> paths, string? targetFolder = null)
    {
        string? why = paths.Append(targetFolder is null ? null : Path.Combine(targetFolder, "x")).OfType<string>().Select(WhyNot).FirstOrDefault(w => w is not null);
        if (why is not null) host.Say("Not done: " + why);
        return why is not null;
    }

    private string? WhyNot(string path) =>
        FolderPath.IsReadAsAnother(FolderPath.Plain(path)) ? $"“{Path.GetFileName(path)}” has a name ending with a dot or a space, which Windows reads as another. Rename it first" : fence(path);

    /// <summary>Said, and true, if any of these is outside the test folders. (Asked of the finished list, and again for Try again.)</summary>
    private bool Outside(IEnumerable<string> paths)
    {
        string? why = paths.Select(fence).FirstOrDefault(w => w is not null);
        if (why is not null) host.Say("Not done: " + why);
        return why is not null;
    }

    /// <summary>Asked again before an Undo or Redo: a folder on the way may have become a link to somewhere else.</summary>
    private void Allowed(IEnumerable<string> paths)
    {
        foreach (string path in paths) if (fence(path) is { } why) throw new IOException(why);
    }

    // ---- Running ----

    private async Task<OperationResult> RunAsync(string title, Func<JobProgress, Task<OperationResult>> work, bool canStop = true)
    {
        var job = new JobProgress(title, canStop);
        using var led = FileWork.Begin(title, canStop ? job.Control : null, steps: true);
        host.Started(job);
        OperationResult result;
        try
        {
            var working = FileWork.Begin(title, canStop ? job.Control : null);
            Task<OperationResult> running;
            try { running = work(job); }
            catch { working.Dispose(); throw; }
            _ = running.ContinueWith(_ => working.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            result = await running;
        }
        catch (OperationCanceledException) { result = new OperationResult { Cancelled = true }; }
        catch (Exception ex)
        {
            result = new OperationResult { Unforeseen = ex is IOException or UnauthorizedAccessException or InvalidOperationException ? null : ex };
            result.Errors.Add((title, ex.Message));
        }
        if (result.Unforeseen is { } unforeseen) host.Log("unforeseen: " + unforeseen);
        host.Ended(job, result);
        return result;
    }

    /// <summary>To the Recycle Bin and/or for good.</summary>
    /// <returns>All: everything went. Cancelled: by the user; what went before that stays deleted (Gone: how many items, those
    /// in folders too).</returns>
    private async Task<(bool All, bool Cancelled, int Gone)> RunDeleteAsync(string title, IReadOnlyList<string> toBin, IReadOnlyList<string> forGood)
    {
        if (toBin.Count + forGood.Count == 0) return (true, false, 0);
        bool all = true;
        int gone = 0;
        var result = await RunAsync(title, async job =>
        {
            if (toBin.Count > 0)
            {
                all = await ShellOperations.RecycleAsync(toBin, host.Window, job.Control, job);
                gone = job.Latest.FilesDone;
            }
            if (forGood.Count > 0 && !job.Control.IsCancelled)
            {
                all &= await ShellOperations.DeletePermanentlyAsync(forGood, host.Window, job.Control, job);
                gone += job.Latest.FilesDone;
            }
            return new OperationResult { Cancelled = job.Control.IsCancelled && !all };
        });
        return (all && result.Errors.Count == 0 && !result.Cancelled, result.Cancelled, gone);
    }

    private Task<(bool All, bool Cancelled, int Gone)> RecycleAsync(string title, IReadOnlyList<string> paths, nint _) => RunDeleteAsync(title, paths, []);

    /// <summary>Puts back what was deleted from these places. <paramref name="refused"/>: gets those that are still in the bin
    /// because they belong in a protected folder.</summary>
    private async Task<List<string>> PutBackAsync(IReadOnlyCollection<string> paths, (DateTime From, DateTime To)? when, List<string>? refused = null, Action? cancelled = null)
    {
        if (paths.Count == 0) return [];
        var protectedOnes = new List<(string Path, string Kept)>();
        List<string> restored = [];
        var result = await RunAsync(paths.Count == 1 ? $"Restoring “{Path.GetFileName(paths.First())}”" : $"Restoring {paths.Count:N0} items", job => Task.Run(() =>
        {
            restored = RecycleBin.Restore(paths, when, protectedOnes, job.Control, job);
            return new OperationResult { Cancelled = job.Control.IsCancelled && restored.Count + protectedOnes.Count < paths.Count };
        }), canStop: cancelled is not null);
        if (result.Cancelled) { cancelled?.Invoke(); return restored; }
        if (result.Errors.Count > 0) throw new IOException(result.Errors[0].Error);
        refused?.AddRange(protectedOnes.Select(p => p.Path));
        return restored;
    }

    /// <summary>Looking before a copy begins, which can take a while and can be cancelled.</summary>
    private Preparation Prepare(string title) => new(host, title);

    private sealed class Preparation : IDisposable
    {
        private readonly IJobHost _host;
        private readonly JobProgress _job;
        private readonly IDisposable _work;
        public Preparation(IJobHost host, string title)
        {
            (_host, _job) = (host, new JobProgress(title));
            _work = FileWork.Begin(title, _job.Control, steps: true);
            host.Started(_job);
        }
        public CancellationToken Token => _job.Control.Token;
        public void Dispose() { _work.Dispose(); _host.Ended(_job, new OperationResult { Cancelled = _job.Control.IsCancelled }); }
    }

    /// <summary>What a protected folder refused. File Lab never asks for an administrator: nothing is done, and it's said.</summary>
    private Task<List<string>?> TransferAsAdminAsync(List<(string From, string To)> pairs, string targetFolder, bool move, HashSet<string> overwritten)
    {
        host.Say($"{Formatting.Count(pairs.Count, "item")} not {(move ? "moved" : "copied")}: Windows wants an administrator for that, and File Lab never asks for one");
        return Task.FromResult<List<string>?>(null);
    }

    private async Task ExplainInUseAsync(string verb, List<string> paths, string? otherwise = null)
    {
        string? held = await Task.Run(() => paths.Select(p => FileCopier.HeldOpen(p, TimeSpan.FromSeconds(1))).FirstOrDefault(p => p is not null));
        string what = paths.Count == 1 ? $"“{Path.GetFileName(paths[0])}”" : $"{paths.Count} items";
        host.Say(held is not null ? $"Can't {verb} {what}: “{Path.GetFileName(held)}” is open in another program" : otherwise ?? $"Can't {verb} {what}: Windows refused");
    }

    // ---- Undo and Redo ----

    public async Task UndoAsync()
    {
        if (Steps.IsBusy) return; // (the last one is still going: a held-down Ctrl+Z waits for it)
        try
        {
            string? what = await Steps.UndoAsync();
            host.Say(what is null ? "Nothing to undo" : Steps.Note ?? $"Undid: {what}");
        }
        catch (OperationCanceledException) { host.Say("Undo cancelled"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { host.Say("Couldn't undo: " + ex.Message); }
        await host.RefreshAsync();
    }

    public async Task RedoAsync()
    {
        if (Steps.IsBusy) return;
        try
        {
            string? what = await Steps.RedoAsync();
            host.Say(what is null ? "Nothing to redo" : Steps.Note ?? $"Redid: {what}");
        }
        catch (OperationCanceledException) { host.Say("Redo cancelled"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { host.Say("Couldn't redo: " + ex.Message); }
        await host.RefreshAsync();
    }

    // ---- Rename ----

    /// <summary>One or many, all or nothing. A name that ends with a dot or a space may be renamed: that is how it's put right.</summary>
    public async Task<bool> RenameAsync(IReadOnlyList<RenamePreview> previews)
    {
        var changed = previews.Where(p => p.IsChanged).ToList();
        if (changed.Count == 0) { host.Say(previews.FirstOrDefault(p => p.Error is not null) is { } bad ? $"{bad.Source.Name}: {bad.Error}" : "Nothing to rename"); return false; }
        if (changed.Select(p => fence(p.Source.FullPath)).FirstOrDefault(w => w is not null) is { } why) { host.Say("Not done: " + why); return false; }
        try
        {
            var done = await RenameManyAsync(previews, $"Renaming {Formatting.Count(changed.Count, "item")}");
            Steps.Push(new DelegateUndoable(changed.Count == 1 ? $"Rename “{changed[0].Source.Name}”" : $"Rename {changed.Count} items",
                () => RenameBack(done.Select(d => (d.NewPath, d.OldPath)).ToList()), () => RenameBack(done)));
            host.Say($"Renamed {Formatting.Count(changed.Count, "item")}");
            await host.RefreshAsync();
            host.Select(done.Select(d => d.NewPath));
            return true;
        }
        catch (OperationCanceledException) { host.Say("Cancelled: every name is as it was"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { host.Say("Rename failed: " + ex.Message); }
        await host.RefreshAsync();
        return false;
    }

    /// <summary>Why this name can't be used, or null.</summary>
    public static string? RenameError(string path, string newName)
    {
        string? error = BatchRenamer.Validate(newName);
        if (error is null && !string.Equals(newName, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) && Path.Exists(Path.Combine(Path.GetDirectoryName(path)!, newName)))
            error = "An item with that name already exists";
        return error;
    }

    private async Task<IReadOnlyList<(string OldPath, string NewPath)>> RenameManyAsync(IReadOnlyList<RenamePreview> previews, string title)
    {
        IReadOnlyList<(string, string)> did = [];
        Exception? stopped = null;
        await RunAsync(title, job => Task.Run(() =>
        {
            var result = new OperationResult();
            try { did = BatchRenamer.Apply(previews, job.Control, job); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException) { stopped = ex; result.Cancelled = true; }
            return result;
        }));
        if (stopped is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(stopped);
        return did;
    }

    private async Task RenameBack(IReadOnlyList<(string From, string To)> pairs)
    {
        Allowed(pairs.Select(p => p.From));
        var previews = pairs.Select(p => FileEntry.TryFromPath(p.From) is { } e ? new RenamePreview(e, Path.GetFileName(p.To), null) : null).OfType<RenamePreview>().ToList();
        if (previews.Count == 0) { Steps.Say(pairs.Count == 1 ? $"“{Path.GetFileName(pairs[0].From)}” isn't there any more" : "They aren't there any more", nothing: true); return; }
        if (previews.Count < pairs.Count) Steps.Say($"Renamed {previews.Count} of {pairs.Count} back — the rest aren't there any more");
        await RenameManyAsync(previews, "Undoing rename");
    }

    // ---- New things ----

    public async Task<string?> NewFolderAsync(string dir)
    {
        if (Blocked([], dir)) return null;
        string path = Path.Combine(dir, NameCollision.GetAvailableName(dir, "New Folder", isDirectory: true, NewItemNaming));
        try { Directory.CreateDirectory(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { host.Say(ex.Message); return null; }
        Steps.Push(new DelegateUndoable("New Folder",
            () => { Allowed([path]); UnmakeFolder(path); return Task.CompletedTask; },
            () =>
            {
                Allowed([path]);
                if (Path.Exists(path)) throw new IOException($"something called “{Path.GetFileName(path)}” is there now");
                Directory.CreateDirectory(path);
                return Task.CompletedTask;
            }));
        await host.RefreshAsync();
        host.Select([path]);
        return path;
    }

    public async Task<string?> NewTextFileAsync(string dir)
    {
        if (Blocked([], dir)) return null;
        string path = Path.Combine(dir, NameCollision.GetAvailableName(dir, "New Text File.txt", false, NewItemNaming));
        try { await NewFile.WriteAsync(path, []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { host.Say(ex.Message); return null; }
        PushMade("New File", [path], async () => { Allowed([path]); await NewFile.WriteAsync(path, []); return [path]; });
        await host.RefreshAsync();
        host.Select([path]);
        return path;
    }

    // ---- Archives ----

    public async Task<IReadOnlyList<string>?> CompressAsync(IReadOnlyList<string> sources, string dir, ArchiveOptions options)
    {
        if (sources.Count == 0 || Blocked([], dir)) return null;
        using var whole = FileWork.Begin("Compressing", steps: true);
        string stem = sources.Count == 1 ? NameCollision.Split(Path.GetFileName(sources[0]), Directory.Exists(sources[0])).Stem : "Archive";
        string archive = Path.Combine(dir, AvailableArchiveName(dir, stem + ArchiveOptions.ExtensionFor(options.Format), options));
        var result = await RunAsync($"Compressing to {Path.GetFileName(archive)}", job => ArchiveService.CreateAsync(sources, archive, options, job.Control, job));
        if (result.Completed.Count == 0)
        {
            host.Say(result.Errors.Count > 0 ? "Compress failed: " + result.Errors[0].Error : "Cancelled: no archive was made");
            await host.RefreshAsync();
            return null;
        }
        var pieces = result.Completed.ToList();
        PushMade("Compress", pieces, async () =>
        {
            Allowed(pieces);
            return Remade(await RunAsync("Compressing again", job => ArchiveService.CreateAsync(sources, archive, options, job.Control, job)));
        });
        host.Say(result.Unreadable > 0 ? $"Compressed, but {Formatting.Count(result.Unreadable, "folder")} couldn't be read and left out" : $"Compressed to {Path.GetFileName(archive)}");
        await host.RefreshAsync();
        host.Select(pieces);
        return pieces;
    }

    /// <summary>Into a new folder named after the archive.</summary>
    public async Task<string?> ExtractAsync(string archive, string dir)
    {
        if (Blocked([], dir)) return null;
        using var whole = FileWork.Begin("Extracting", steps: true);
        string dest = Path.Combine(dir, NameCollision.GetAvailableName(dir, ExtractFolderName(Path.GetFileName(archive)), true, NewItemNaming));
        string? password = null;
        if (await Task.Run(() => ArchiveService.NeedsPassword(archive)))
            for (bool wrong = false; ; wrong = true)
            {
                password = host.AskPassword(Path.GetFileName(archive), wrong);
                if (password is null) return null;
                string tried = password;
                if (await Task.Run(() => ArchiveService.IsRightPassword(archive, tried))) break;
            }
        string? with = password;
        long unpacked = await Task.Run(() => ArchiveService.UnpackedSize(archive, with));
        if (FreeSpace(dir) is { } free && unpacked > free && !host.Ask($"There isn't enough space on {FolderName(Path.GetPathRoot(dir) ?? dir)}",
                $"What's in “{Path.GetFileName(archive)}” takes {Formatting.Size(unpacked)}, and {Formatting.Size(free)} is free. Started anyway, it stops when the drive is full.",
                "Start anyway", yesByDefault: false)) return null;
        var result = await RunAsync($"Extracting {Path.GetFileName(archive)}", job => ArchiveService.ExtractAsync(archive, dest, job.Control, job, with));
        if (result.Completed.Count == 0)
        {
            host.Say(result.Errors.Count > 0 ? "Extract failed: " + result.Errors[0].Error : "Cancelled: nothing was extracted");
            await host.RefreshAsync();
            return null;
        }
        PushMade("Extract", [dest], async () =>
        {
            Allowed([dest]);
            return Remade(await RunAsync("Extracting again", job => ArchiveService.ExtractAsync(archive, dest, job.Control, job, with)));
        });
        host.Say($"Extracted to {Path.GetFileName(dest)}");
        await host.RefreshAsync();
        host.Select([dest]);
        return dest;
    }

    // ---- Small helps ----

    /// <summary>A folder's name; a drive's top by its letter.</summary>
    private static string FolderName(string folder) => Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    private static string Trim(string name) => name.Length <= 60 ? name : name[..40] + "…" + name[^18..];

    private static bool IsNetworkFolder(string folder)
    {
        string root = Path.GetPathRoot(folder) ?? "";
        if (root.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try { return new DriveInfo(root).DriveType == DriveType.Network; }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return false; }
    }

    /// <summary>Room left for this account; null where Windows can't say.</summary>
    private static long? FreeSpace(string folder)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root && !root.StartsWith(@"\\", StringComparison.Ordinal) ? new DriveInfo(root).AvailableFreeSpace : null; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The copies and moves going on, to tell when the very same one is started again.</summary>
    private sealed class OwnWork : IDisposable
    {
        private static readonly List<OwnWork> Running = [];
        private readonly HashSet<string> _from;
        private readonly string _to;
        private OwnWork(IEnumerable<string> from, string to) => (_from, _to) = (from.ToHashSet(StringComparer.OrdinalIgnoreCase), to);
        public static OwnWork Begin(string _, IEnumerable<string> from, string to)
        {
            var work = new OwnWork(from, to);
            lock (Running) Running.Add(work);
            return work;
        }
        public static bool Same(IReadOnlyCollection<string> from, string to) { lock (Running) return Running.Exists(w => w._to.Equals(to, StringComparison.OrdinalIgnoreCase) && w._from.SetEquals(from)); }
        public void Dispose() { lock (Running) Running.Remove(this); }
    }
}

public static class Formatting
{
    public static string Size(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        for (; size >= 1024 && unit < units.Length - 1; unit++) size /= 1024;
        return unit == 0 ? $"{bytes:N0} bytes" : $"{size:0.#} {units[unit]}";
    }

    public static string Count(int n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";
}
