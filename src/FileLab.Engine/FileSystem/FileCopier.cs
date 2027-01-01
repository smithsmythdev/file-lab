using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FileLab.Engine.FileSystem;

/// <summary>
/// File Lab's own copy/move engine, so big transfers show real progress with pause/resume/cancel.
/// - Moves within one drive are instant renames, except online-only files leaving their cloud folder (FileCopier.Cloud.cs).
/// - A file arrives under a name of its own (".partial") and gets its real name once it's whole.
/// - Files are copied with Windows' CopyFileEx, which keeps timestamps, attributes and alternate data streams
///   and reports progress within large files.
/// - A move removes its original only once Windows has written the copy out to the drive (FileCopier.WriteOut.cs).
/// - Problems with single files are collected and reported; the rest of the job carries on.
/// Destination names are decided by the caller beforehand (no "(2)" surprises).
/// </summary>
public static partial class FileCopier
{
    /// <param name="overwrite">Files at their destination that are to be replaced where they are — where they can't go to a
    /// Recycle Bin first. The new one arrives whole under a name of its own, and only then takes the old one's place: the old one
    /// used to be deleted first, so a copy that failed or was cancelled left neither.</param>
    /// <param name="resume">Destination folders that may be there already, from this same copy or move carried on with: what
    /// arrived is left as it is, what's missing is copied. Any other folder that's there already is refused, never mixed into.</param>
    public static async Task<OperationResult> RunAsync(
        IReadOnlyList<(string From, string To)> pairs, bool move, OperationControl control, IProgress<OperationProgress>? progress,
        IReadOnlySet<string>? overwrite = null, IReadOnlySet<string>? resume = null)
    {
        try
        {
            return await Task.Factory.StartNew(() => Run(pairs, move, control, progress, overwrite, resume), control.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new OperationResult { Cancelled = true }; }
    }

    /// <param name="Links">Folder links inside (junctions / symbolic links to folders): not followed or copied, so a move
    /// across drives keeps the original rather than lose them.</param>
    private sealed record Job(string From, string To, bool IsDirectory, List<(string Src, string Dst, long Size)> Files, List<(string Src, string Dst)> Dirs,
        List<string> Links)
    {
        /// <summary>Takes the place of a file that's there (see RunAsync).</summary>
        public bool Overwrite { get; init; }
        /// <summary>Carried on with: some of it is there.</summary>
        public bool Resume { get; init; }
        /// <summary>Each file's own date right before it was read (moves): changed since, the original is kept.</summary>
        public Dictionary<string, DateTime> WrittenAt { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static OperationResult Run(IReadOnlyList<(string From, string To)> pairs, bool move, OperationControl control, IProgress<OperationProgress>? progress,
        IReadOnlySet<string>? overwrite, IReadOnlySet<string>? resume)
    {
        var result = new OperationResult();
        var jobs = new List<Job>();

        // 1. Quick wins: moving within the same drive is just a rename.
        foreach (var (from, to) in pairs)
        {
            bool isDir = Directory.Exists(from);
            bool over = !isDir && overwrite?.Contains(to) == true, on = isDir && resume?.Contains(to) == true;
            // A folder of that name is there (made since, or it's an Undo and the name has been taken): never mixed into
            // without being asked.
            if (isDir && !on && Path.Exists(to))
            {
                result.Errors.Add((from, $"there's already a “{Path.GetFileName(to)}” there"));
                result.Failed.Add((from, to));
                continue;
            }
            if (move && !(on && Path.Exists(to)) && CanJustRename(from, to))
            {
                try
                {
                    if (isDir) Directory.Move(from, to);
                    else if (over)
                    {
                        if (PutInPlace(from, to) is { } why) { result.Errors.Add((from, why)); result.Failed.Add((from, to)); continue; }
                    }
                    else File.Move(from, to);
                    result.Completed.Add(to);
                    continue;
                }
                catch (Exception ex) when (IsDenied(ex) && isDir && !Protected(from, to))
                {
                    // Not a protected place: something inside the folder is open in another program, and Windows won't
                    // rename a folder while anything inside it is held (Explorer can't either; a watcher, a program's
                    // working folder, an open document). It's copied and the original removed, here, with File Lab's
                    // own progress — it used to go to Windows as if it needed administrator permission, and Windows'
                    // progress box came up. A file inside in use
                    // for good (can't be removed): not started, or it would end as two of it.
                    if (FirstInUse(from) is { } busy)
                    {
                        result.Errors.Add((from, $"“{Path.GetFileName(busy)}” is in use by another program"));
                        result.Failed.Add((from, to));
                        continue;
                    }
                }
                catch (Exception ex) when (IsDenied(ex))
                {
                    // A protected place (C:\Windows…, Program Files): the whole move is handed back to be done with
                    // administrator permission. Copying and then failing to delete left a copy behind.
                    result.NeedAdmin.Add((from, to));
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Fall through to copy+delete (e.g. a file in use can sometimes still be copied).
                }
            }
            // A folder link itself: what it points to would have been copied and only the link removed.
            if (move && isDir && FolderLinks.IsLink(from))
            {
                result.Errors.Add((from, "it's a link to another folder, and links can't be moved to another drive"));
                result.Failed.Add((from, to));
                continue;
            }
            // A move whose original Windows won't let be removed is never started as a copy: it'd end as two of it.
            if (move && !MayRemove(from))
            {
                result.NeedAdmin.Add((from, to));
                continue;
            }
            jobs.Add(Plan(from, to, isDir, result, control) with { Overwrite = over, Resume = on });
            if (control.IsCancelled) { result.Cancelled = true; return result; } // (renames already done stay reported)
        }

        long total = jobs.Sum(j => j.Files.Sum(f => f.Size));
        int fileCount = jobs.Sum(j => j.Files.Count);
        long done = 0;
        int filesDone = 0;
        var throttle = Stopwatch.StartNew();

        void Report(string? current, long extra, bool force = false)
        {
            if (!force && throttle.ElapsedMilliseconds < 80) return;
            throttle.Restart();
            progress?.Report(new OperationProgress(done + extra, total, filesDone, fileCount, current, FileCost: fileCount > 1 ? OperationProgress.OneFile : 0));
        }
        Report(null, 0, force: true);

        // 2. Copy (and for cross-drive moves, delete the source once everything in it arrived safely). One at a time onto
        // a hard disk (or a drive Windows can't say about — USB ones): several copies at once made its head jump between
        // them, slower for all (three moves to a USB hard drive crawled). The later ones wait, saying so, and can be
        // paused or cancelled while they wait.
        DriveGate? gate = null;
        bool holding = false;
        void TakeTurn()
        {
            if (gate is null || holding) return;
            if (!(holding = gate.TryEnter()))
            {
                using var place = gate.Queue(control);
                progress?.Report(new OperationProgress(done, total, filesDone, fileCount, "Waiting for the copy before it to this drive", Waiting: true, FileCost: fileCount > 1 ? OperationProgress.OneFile : 0));
                while (!(holding = place.Wait(250, control.Token))) control.Checkpoint();
            }
            Report(null, 0, force: true);
        }
        // Paused: another copy to the drive may go meanwhile (one paused held up every other one). Carried on, it waits
        // for its turn again.
        void Checkpoint()
        {
            control.Checkpoint(whilePaused: () => { if (holding) { holding = false; gate!.Leave(); } });
            // (Another was told to go first: this one steps back, right behind it.)
            if (holding && gate!.Wanted) { holding = false; gate.Leave(); }
            TakeTurn();
        }
        Job? current = null;
        // Moves whose copies are there and whose originals are still to go. Handled a few seconds' worth at a time: having
        // the drive finish after every single file makes thousands of small ones crawl on a hard disk.
        var waiting = new List<Job>();
        var waited = new Stopwatch();
        void RemoveOriginals()
        {
            if (waiting.Count == 0) return;
            if (waiting.Sum(j => j.Files.Sum(f => f.Size)) > 64 << 20) Report("Finishing writing to the drive", 0, force: true);
            var notOut = WriteOut(waiting.SelectMany(j => j.Files.Select(f => f.Dst)));
            while (waiting.Count > 0)
            {
                var job = waiting[0];
                DeleteSource(job, job.Files.Select(f => notOut.GetValueOrDefault(f.Dst)).FirstOrDefault(why => why is not null),
                    result, control, Checkpoint, note => Report(note, 0, force: true));
                waiting.RemoveAt(0);
            }
        }
        bool straight = false; // (a folder where files can be made but not renamed: they're copied under their real names)
        // The most one file can be on the drive it's going to (FAT32: 4 GB less a byte).
        long most = jobs.Count > 0 ? LargestFile(jobs[0].To) : long.MaxValue;
        try
        {
            if (jobs.Count > 0 && Path.GetPathRoot(Path.GetFullPath(FolderPath.Plain(jobs[0].To))) is { Length: > 0 } root
                && !root.StartsWith(@"\\", StringComparison.Ordinal) && (TestSpins || DiskKind.Spins(root) != false))
            {
                gate = DriveGates.GetOrAdd(root.ToUpperInvariant(), static _ => new DriveGate());
                TakeTurn();
            }

            foreach (var job in jobs)
            {
                current = job;
                int errorsBefore = result.Errors.Count;
                // Refused for want of rights (a protected folder): the whole item is handed back to be done with
                // administrator permission (OperationResult.NeedAdmin) — nothing more of it is tried here.
                bool needAdmin = false;
                // Folders are made just before their first file goes in (empty ones at the end), not all first: a tree of
                // many folders on a slow drive (exFAT on a USB hard disk) spent minutes making folders before a single
                // file moved, the progress still, and the x did nothing.
                var srcOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (srcDir, dir) in job.Dirs) srcOf[dir] = srcDir;
                var made = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool Make(string dir) // false: refused for want of rights
                {
                    if (!srcOf.ContainsKey(dir) || !made.Add(dir)) return true; // (not this job's, or made)
                    if (Path.GetDirectoryName(dir) is { } parent && !Make(parent)) return false;
                    Checkpoint();
                    try { Directory.CreateDirectory(dir); }
                    catch (UnauthorizedAccessException) { return false; }
                    catch (IOException ex) { result.Errors.Add((dir, ex.Message)); return true; }
                    return true;
                }
                foreach (var (src, dst, size) in job.Files)
                {
                    if (needAdmin) break;
                    Checkpoint();
                    if (Path.GetDirectoryName(dst) is { } into && !Make(into)) { needAdmin = true; break; }
                    string name = Path.GetFileName(src);
                    if (move)
                        try { job.WrittenAt[src] = File.GetLastWriteTimeUtc(src); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    if (job.Resume && Arrived(src, dst)) { done += size; filesDone++; Report(name, 0); continue; }
                    if (size > most)
                    {
                        result.Errors.Add((src, TooBigForDrive));
                        done += size;
                        filesDone++;
                        Report(name, 0);
                        continue;
                    }
                    bool denied = false;
                    string? error;
                    if (!job.Overwrite && Path.Exists(dst)) error = AlreadyThere;
                    else
                    {
                        string at = straight && !job.Overwrite ? dst : NameForNow(dst);
                        using var arriving = new Arriving(at, dst);
                        error = CopyOne(src, at, control, Checkpoint, transferred => Report(name, transferred), out denied);
                        if (at != dst)
                        {
                            if (error is null && !control.IsCancelled)
                                // (Written out before the old one is given up: a power cut would leave neither.)
                                error = job.Overwrite ? WriteOut([at]).GetValueOrDefault(at) ?? PutInPlace(at, dst) : GiveName(at, dst, control, out straight);
                            if (error is not null || control.IsCancelled && Path.Exists(at)) TryDelete(at);
                            if (straight && error is not null && !control.IsCancelled)
                                error = CopyOne(src, dst, control, Checkpoint, transferred => Report(name, transferred), out denied);
                        }
                    }
                    control.Token.ThrowIfCancellationRequested();
                    if (denied) { needAdmin = true; break; }
                    if (error is not null) result.Errors.Add((src, error));
                    done += size;
                    filesDone++;
                    Report(name, 0);
                }
                if (!needAdmin)
                    foreach (var (_, dir) in job.Dirs)
                        if (!Make(dir)) { needAdmin = true; break; } // (the empty ones)
                if (needAdmin)
                {
                    result.NeedAdmin.Add((job.From, job.To));
                    continue;
                }

                // Every folder's own dates and marks, the deepest first (making something inside changes a folder's date):
                // only the top one kept its dates, and none their marks.
                foreach (var (srcDir, dir) in Enumerable.Reverse(job.Dirs)) CopyDirectoryFacts(srcDir, dir);
                if (result.Errors.Count > errorsBefore)
                {
                    // Some of it didn't arrive. A folder: the rest is there, and said so (OperationResult.Partly).
                    if (job.IsDirectory && Directory.Exists(job.To)) result.Partly.Add((job.From, job.To));
                    else result.Failed.Add((job.From, job.To));
                    continue;
                }
                result.Completed.Add(job.To);
                current = null;
                if (!move) continue;
                if (waiting.Count == 0) waited.Restart();
                waiting.Add(job);
                if (Compared(job) || waiting.Count >= 500 || waited.ElapsedMilliseconds > 3000) RemoveOriginals();
            }
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            if (current is { IsDirectory: true } half && Directory.Exists(half.To)) result.Partly.Add((half.From, half.To));
        }
        catch (Exception ex)
        {
            // Anything unforeseen: said, with what was done before it kept (its Undo too). It used to be lost, and the
            // job seemed to run for ever.
            result.Unforeseen = ex;
            result.Errors.Add((current?.From ?? pairs[0].From, ex.Message));
            if (current is { IsDirectory: true } half && Directory.Exists(half.To)) result.Partly.Add((half.From, half.To));
            else if (current is not null) result.Failed.Add((current.From, current.To));
        }
        finally
        {
            // (Stopped or failed further on: what had arrived before that is finished as a move all the same.)
            try { RemoveOriginals(); }
            catch (Exception ex)
            {
                result.Unforeseen ??= ex;
                foreach (var job in waiting)
                {
                    result.Errors.Add((job.From, "Copied, but the original was kept: " + ex.Message));
                    result.OriginalKept.Add((job.From, job.To));
                }
            }
            if (holding) gate!.Leave();
        }
        Report(null, 0, force: true);
        return result;
    }

    /// <summary>One per hard-disk drive (by root): copies onto it take turns.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DriveGate> DriveGates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>This one goes next, before the others waiting for the same drive.</summary>
    public static void GoNext(OperationControl control) { foreach (var g in DriveGates.Values) g.First(control); }

    /// <summary>One copy at a time to a drive; the others wait in line.</summary>
    private sealed class DriveGate
    {
        private readonly object _lock = new();
        private readonly List<Place> _line = [];
        private bool _taken;
        private volatile bool _wanted;

        /// <summary>One waiting was told to go first: whoever is copying lets it.</summary>
        public bool Wanted => _wanted;

        public bool TryEnter()
        {
            lock (_lock)
            {
                if (_taken || _line.Count > 0) return false;
                return _taken = true;
            }
        }

        public void Leave() { lock (_lock) { _taken = false; Monitor.PulseAll(_lock); } }

        public Place Queue(OperationControl control)
        {
            var place = new Place(this, control);
            // (Stepped back for one that goes first: right behind it, before the others that were waiting.)
            lock (_lock) if (_wanted && _line.Count > 0) _line.Insert(1, place); else _line.Add(place);
            return place;
        }

        public void First(OperationControl control)
        {
            lock (_lock)
                if (_line.Find(p => p.Control == control) is { } place)
                {
                    _line.Remove(place);
                    _line.Insert(0, place);
                    _wanted = true;
                    Monitor.PulseAll(_lock);
                }
        }

        public sealed class Place(DriveGate gate, OperationControl control) : IDisposable
        {
            public OperationControl Control => control;

            /// <summary>Its turn? (The first in line that isn't paused.)</summary>
            public bool Wait(int ms, CancellationToken ct)
            {
                lock (gate._lock)
                {
                    if (!Mine()) Monitor.Wait(gate._lock, ms);
                    ct.ThrowIfCancellationRequested();
                    if (!Mine()) return false;
                    gate._wanted = false; // (whoever was to go first is this one, or has gone)
                    return gate._taken = true;
                }
            }

            private bool Mine() => !gate._taken && !control.IsPaused && ReferenceEquals(gate._line.Find(p => !p.Control.IsPaused), this);

            public void Dispose()
            {
                lock (gate._lock)
                {
                    if (gate._line.IndexOf(this) == 0) gate._wanted = false; // (the one to go first: cancelled, or going)
                    gate._line.Remove(this);
                    Monitor.PulseAll(gate._lock);
                }
            }
        }
    }

    /// <summary>Said of a file that can't be kept on the drive it was going to.</summary>
    public const string TooBigForDrive = "it's too big for this drive: FAT32 holds files up to 4 GB";

    /// <summary>The most one file can be on the drive of this path. FAT32 takes 4 GB less a byte; copying more ran for
    /// minutes and then failed.</summary>
    public static long LargestFile(string path)
    {
        if (TestLargestFile is { } set) return set;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(FolderPath.Plain(path)));
            if (root is null || root.StartsWith(@"\\", StringComparison.Ordinal)) return long.MaxValue;
            // (A cloud app's own drive, Google Drive's: it says FAT32 but isn't a real one, and takes bigger files.)
            if (CloudRootOf?.Invoke(path) is { } cloud && SamePlace(cloud, root)) return long.MaxValue;
            return new DriveInfo(root).DriveFormat is "FAT32" or "FAT" ? uint.MaxValue : long.MaxValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return long.MaxValue; }
    }

    /// <summary>Tests: every drive takes files up to this.</summary>
    public static long? TestLargestFile { get; set; }

    /// <summary>Is this file there already, from the same copy earlier? (Same size and date; some drives keep dates to 2 s.)</summary>
    private static bool Arrived(string src, string dst)
    {
        try
        {
            var (a, b) = (new FileInfo(src), new FileInfo(dst));
            return a.Exists && b.Exists && a.Length == b.Length && (a.LastWriteTimeUtc - b.LastWriteTimeUtc).Duration() <= TimeSpan.FromSeconds(2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A free name beside where a file is going, for it to have while it arrives.</summary>
    private static string NameForNow(string dst)
    {
        string dir = Path.GetDirectoryName(dst)!, name = Path.GetFileName(dst);
        if (name.Length > 200) name = name[..200];
        string at = Path.Combine(dir, name + ".partial");
        for (int n = 2; Path.Exists(at); n++) at = Path.Combine(dir, $"{name} {n}.partial");
        return at;
    }

    /// <summary>A file that's arrived whole gets its real name. Why not, if it can't.</summary>
    /// <param name="notAllowed">Nothing may be renamed in this folder at all (some shared folders only take new files).</param>
    private static string? GiveName(string at, string dst, OperationControl control, out bool notAllowed)
    {
        notAllowed = false;
        try
        {
            try { File.Move(at, dst); }
            catch (Exception ex) when (IsDenied(ex) && !MayRemove(at)) { notAllowed = true; return ex.Message; }
            // (Held by a cloud app or a virus scanner looking at the new file: waited for, longer than those need.)
            catch (Exception ex) when (WhenFree.IsHeld(ex)) { WhenFree.Move(at, dst, waitMs: 30_000, cancelled: () => control.IsCancelled); }
            return null;
        }
        catch (OperationCanceledException) { return "Cancelled"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Why(ex); }
    }

    /// <summary>The new file takes the old one's place, in one step. Why not, if it can't (both are then left as they were).</summary>
    private static string? PutInPlace(string from, string to)
    {
        FileAttributes? was = null;
        try
        {
            if (File.Exists(to) && File.GetAttributes(to) is var a && (a & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                File.SetAttributes(to, FileAttributes.Normal); // (Windows replaces no read-only file)
                was = a;
            }
            // (A new copy is often held for a moment by a cloud app or a virus scanner: tried again for a second.)
            WhenFree.Try(() => File.Move(from, to, overwrite: true), 1000);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (was is { } marks) try { File.SetAttributes(to, marks); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return Why(ex);
        }
    }

    /// <summary>Windows' own words, but short where another program has it open (they had the whole path in them).</summary>
    private static string Why(Exception ex) => (ex.HResult & 0xFFFF) is 32 or 33 && ex is IOException ? InUse : ex.Message;
    private const string InUse = "it's in use by another program";
    private const string AlreadyThere = "there's already a file of that name there";

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); } }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Job Plan(string from, string to, bool isDir, OperationResult result, OperationControl? control = null)
    {
        var files = new List<(string, string, long)>();
        var dirs = new List<(string, string)>();
        var links = new List<string>();
        if (!isDir)
        {
            long size = 0;
            try { size = new FileInfo(from).Length; } catch (IOException) { }
            files.Add((from, to, size));
            return new Job(from, to, false, files, dirs, links);
        }

        var unread = new FolderWalk.Unread();
        var found = new List<WalkedItem>();
        string walked = LongPath(from); // (exactly as written: "x." inside would be gone into as "x")
        try
        {
            // Every file — online-only cloud files too (they're "reparse points": skipping those, as this once did, left
            // them out of copies and lost them in moves across drives). Folder links (junctions, symbolic links) aren't
            // followed (no loops) and are noted: a move keeps its original then.
            foreach (var e in FolderWalk.All(walked, unread))
            {
                if (control?.IsCancelled == true) break; // (a huge tree: the x works while it's listed too)
                found.Add(e);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.Errors.Add((from, Why(ex)));
        }
        result.Unreadable += unread.Folders;
        // (A name in it that Windows would take for its neighbour's: every path of this job in the exact form.)
        bool exact = found.Exists(e => FolderPath.IsReadAsAnother(FolderPath.Plain(e.Path)));
        string start = exact ? walked : from, goal = exact ? LongPath(to) : to;
        dirs.Add((start, goal));
        foreach (var e in found)
        {
            string inside = e.Path[walked.Length..].TrimStart('\\'), src = Path.Join(start, inside);
            if (e.IsLink) links.Add(src);
            else if (e.IsDirectory) dirs.Add((src, Path.Join(goal, inside)));
            else files.Add((src, Path.Join(goal, inside), e.Size));
        }
        return new Job(from, to, true, files, dirs, links);
    }

    /// <summary>
    /// Before a move deletes its original: is everything there at the destination, the same size? Anything not (skipped,
    /// unreadable, a folder link) keeps the original where it is. The last guard against a move losing files.
    /// </summary>
    private static string? WhyKeepOriginal(Job job)
    {
        if (job.Links.Count > 0)
            return $"it holds {job.Links.Count} {(job.Links.Count == 1 ? "folder link (a shortcut to another folder)" : "folder links (shortcuts to other folders)")} that can't be carried to another drive";
        foreach (var (src, dst, _) in job.Files)
        {
            try
            {
                var a = new FileInfo(src);
                var b = new FileInfo(dst);
                if (!b.Exists || a.Exists && a.Length != b.Length) return $"“{Path.GetFileName(src)}” didn't arrive complete";
                // (Saved again meanwhile, to the same size: only its date tells.)
                if (a.Exists && job.WrittenAt.TryGetValue(src, out var written) && a.LastWriteTimeUtc != written) return $"“{Path.GetFileName(src)}” was changed while it was being moved";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
        }
        if (job.IsDirectory)
        {
            // Anything in the original now that wasn't planned (added meanwhile, or unreadable when planned).
            try
            {
                var planned = new HashSet<string>(job.Files.Select(f => f.Src).Concat(job.Dirs.Select(d => d.Src)), StringComparer.OrdinalIgnoreCase);
                string start = job.Dirs[0].Src, walked = LongPath(start);
                foreach (var e in FolderWalk.All(walked, unread: null))
                    if (!planned.Contains(Path.Join(start, e.Path[walked.Length..].TrimStart('\\')))) return $"“{Path.GetFileName(e.Path)}” wasn't copied";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
        }
        return null;
    }

    /// <returns>null on success, otherwise an error message.</returns>
    private static string? CopyOne(string src, string dst, OperationControl control, Action checkpoint, Action<long> onBytes, out bool accessDenied)
    {
        accessDenied = false;
        CopyProgressRoutine callback = (total, transferred, _, _, _, _, _, _, _) =>
        {
            if (control.IsCancelled) return PROGRESS_CANCEL;
            // (Anything thrown here would go through Windows' own code and end File Lab: the copy is stopped instead.)
            try { checkpoint(); onBytes(transferred); } catch (Exception) { return PROGRESS_CANCEL; } // blocks while paused
            return PROGRESS_CONTINUE;
        };
        int cancel = 0;
        bool ok = CopyFileExW(LongPath(src), LongPath(dst), callback, 0, ref cancel, COPY_FILE_FAIL_IF_EXISTS);
        int err = Marshal.GetLastPInvokeError();
        GC.KeepAlive(callback); // the native side holds the callback until CopyFileEx returns
        if (ok) return null;
        if (err == ERROR_REQUEST_ABORTED) return control.IsCancelled ? null : "Cancelled";
        accessDenied = err == ERROR_ACCESS_DENIED; // (a protected place: administrator permission may do it)
        if (err is 2 or 3) return Path.Exists(LongPath(src)) ? "the folder it was going to isn't there any more" : "it isn't there any more";
        return err is 32 or 33 ? InUse : new System.ComponentModel.Win32Exception(err).Message;
    }

    /// <summary>Is this path on a drive whose copies are to be compared with their originals before those are removed (USB
    /// sticks, cards: they can say a file was written when it wasn't)? Null: none are.</summary>
    public static Func<string, bool>? CompareOn { get; set; }

    /// <summary>For tests: between a file's copying and the comparing.</summary>
    internal static Action? BeforeCompareForTests { get; set; }

    /// <summary>Everything read again and compared, the copy from the drive itself rather than from Windows' memory of
    /// what was just written. Null when it's all the same.</summary>
    private static string? WhyNotTheSame(Job job, OperationControl control, Action checkpoint, Action<string> note)
    {
        BeforeCompareForTests?.Invoke();
        foreach (var (src, dst, _) in job.Files)
        {
            note($"Checking {Path.GetFileName(src)}");
            try { if (!SameContents(src, dst, checkpoint)) return $"“{Path.GetFileName(src)}” didn't arrive as it was: the drive may be failing"; }
            catch (OperationCanceledException) when (control.IsCancelled) { return "stopped before the copy was checked"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"“{Path.GetFileName(src)}” couldn't be checked: {ex.Message}"; }
        }
        return null;
    }

    private static unsafe bool SameContents(string src, string dst, Action checkpoint)
    {
        const int Size = 1 << 20;
        const FileOptions NoBuffering = (FileOptions)0x20000000; // FILE_FLAG_NO_BUFFERING: whole sectors, into memory that starts on one
        using var a = File.OpenHandle(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
        using var b = File.OpenHandle(dst, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, NoBuffering);
        long length = RandomAccess.GetLength(a);
        if (length != RandomAccess.GetLength(b)) return false;
        void* memory = System.Runtime.InteropServices.NativeMemory.AlignedAlloc(Size * 2, 4096);
        try
        {
            var one = new Span<byte>(memory, Size);
            var two = new Span<byte>((byte*)memory + Size, Size);
            for (long at = 0; at < length; at += Size)
            {
                checkpoint();
                int wanted = (int)Math.Min(Size, length - at), got = 0;
                while (got < wanted && RandomAccess.Read(a, one[got..wanted], at + got) is > 0 and var n) got += n;
                if (got < wanted || RandomAccess.Read(b, two, at) < wanted) return false;
                if (!one[..wanted].SequenceEqual(two[..wanted])) return false;
            }
            return true;
        }
        finally { System.Runtime.InteropServices.NativeMemory.AlignedFree(memory); }
    }

    /// <summary>Is this move's copy to be read back and compared?</summary>
    private static bool Compared(Job job) => CompareOn is { } compare && (compare(job.From) || compare(job.To));

    /// <param name="notOut">Why its copy isn't safely on the drive, if it isn't: the original is kept.</param>
    private static void DeleteSource(Job job, string? notOut, OperationResult result, OperationControl control, Action checkpoint, Action<string> note)
    {
        string? why = notOut ?? WhyKeepOriginal(job);
        if (why is null && Compared(job)) why = WhyNotTheSame(job, control, checkpoint, note) ?? WhyKeepOriginal(job);
        if (why is not null)
        {
            result.Errors.Add((job.From, "Copied, but the original was kept: " + why));
            result.OriginalKept.Add((job.From, job.To));
            return;
        }
        // (Read-only files and folders would block the delete; the marks go back on what's left if it fails.)
        var marked = new List<(string Path, FileAttributes Was)>();
        void Unmark(string path, FileAttributes a)
        {
            if ((a & FileAttributes.ReadOnly) == 0) return;
            File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
            marked.Add((path, a));
        }
        void PutMarksBack()
        {
            foreach (var (path, was) in marked)
                try { if (Path.Exists(path)) File.SetAttributes(path, was); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            AfterChecksForTests?.Invoke();
            if (job.IsDirectory)
            {
                // Only what was copied is removed, file by file, and then the folders, each only once it's empty: something
                // saved into the original since the check above was never copied, and mustn't go with it.
                bool stays = false;
                foreach (var (src, _, _) in job.Files)
                {
                    var file = new FileInfo(src);
                    if (!file.Exists) continue;
                    if (job.WrittenAt.TryGetValue(src, out var written) && file.LastWriteTimeUtc != written) { stays = true; continue; }
                    Unmark(src, file.Attributes);
                    File.Delete(src);
                }
                foreach (var (dir, _) in Enumerable.Reverse(job.Dirs)) // (the deepest first)
                {
                    if (!Directory.Exists(dir)) continue;
                    Unmark(dir, File.GetAttributes(dir));
                    stays |= !RemoveEmpty(dir);
                }
                if (stays)
                {
                    PutMarksBack();
                    result.Errors.Add((job.From, "Moved, but something was saved in the original folder meanwhile, so that has stayed there"));
                    result.OriginalLeft.Add((job.From, job.To));
                }
            }
            else if (job.WrittenAt.TryGetValue(job.From, out var written) && File.GetLastWriteTimeUtc(job.From) != written)
            {
                result.Errors.Add((job.From, "Copied, but the original was kept: it was changed while it was being moved"));
                result.OriginalKept.Add((job.From, job.To));
            }
            else
            {
                Unmark(job.From, File.GetAttributes(job.From));
                File.Delete(job.From);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PutMarksBack();
            result.Errors.Add((job.From, "Copied, but the original couldn't be removed: " + Why(ex)));
            // (A file is whole still; of a folder some may have gone.)
            (job.IsDirectory ? result.OriginalLeft : result.OriginalKept).Add((job.From, job.To));
        }
    }

    /// <summary>Tests: between a move's last check and the removal of its original.</summary>
    internal static Action? AfterChecksForTests { get; set; }

    /// <summary>Removes a folder if there's nothing in it. False: there is. (A file just deleted can still be listed for a
    /// moment while a virus scanner or the search index has it open: tried again, briefly.)</summary>
    private static bool RemoveEmpty(string dir)
    {
        for (int tries = 0; ; tries++)
        {
            try { Directory.Delete(dir); return true; }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 145 /* ERROR_DIR_NOT_EMPTY */)
            {
                if (tries >= 5) return false;
                Thread.Sleep(20 << tries);
            }
        }
    }

    /// <summary>"Access denied" however .NET words it: a refused folder move is an IOException with that HResult, not an
    /// UnauthorizedAccessException.</summary>
    public static bool IsDenied(Exception ex) =>
        ex is UnauthorizedAccessException || ex is IOException { HResult: unchecked((int)0x80070005) };

    /// <summary>
    /// Would Windows let this file or folder be removed? Asked by opening it for "delete" — which Windows grants from the
    /// item's own rights or its folder's "delete what's inside" right, the same check a real delete makes — and closing it
    /// at once; nothing is deleted. Only a plain refusal says no (in use, or anything else, is left to the move itself).
    /// </summary>
    public static bool MayRemove(string path)
    {
        var h = CreateFileW(LongPath(path), DELETE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, 0, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, 0);
        if (h != -1) { CloseHandle(h); return true; }
        return Marshal.GetLastPInvokeError() != ERROR_ACCESS_DENIED;
    }

    /// <summary>
    /// May new files and folders be made in this folder without administrator permission? Asked by opening the folder
    /// for "add a file / add a folder" and closing it at once — nothing is written. False only on a plain refusal (a
    /// protected place: C:\Windows…, Program Files).
    /// </summary>
    public static bool MayAddTo(string folder)
    {
        var h = CreateFileW(LongPath(folder), FILE_ADD_FILE | FILE_ADD_SUBDIRECTORY, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, 0,
            OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, 0);
        if (h != -1) { CloseHandle(h); return true; }
        return Marshal.GetLastPInvokeError() != ERROR_ACCESS_DENIED;
    }

    private const uint FILE_ADD_FILE = 0x2, FILE_ADD_SUBDIRECTORY = 0x4;

    /// <summary>A refused move is a protected place (C:\Windows…, Program Files) when the original may not be removed
    /// or nothing may be added where it's going; otherwise the refusal came from something held inside it.</summary>
    private static bool Protected(string from, string to) =>
        !MayRemove(from) || Path.GetDirectoryName(to) is not { } into || !MayAddTo(into);

    /// <summary>The first file inside this folder that another program has open without letting it be removed (opened for
    /// "delete" and closed at once, as <see cref="MayRemove"/>; nothing is deleted), else null.</summary>
    private static string? FirstInUse(string folder)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true }))
            {
                var h = CreateFileW(LongPath(f), DELETE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, 0, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, 0);
                if (h != -1) { CloseHandle(h); continue; }
                if (Marshal.GetLastPInvokeError() == ERROR_SHARING_VIOLATION) return f;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// Is this file — or, for a folder, a file inside it — open in another program in a way that stops it being deleted?
    /// The first such file, else null. Asked before Delete hands items to Windows, whose own "File In Use" box would
    /// otherwise come up. A big folder is only looked through for <paramref name="budget"/>: past that, it's left to
    /// Windows.
    /// </summary>
    public static string? HeldOpen(string path, TimeSpan budget)
    {
        if (File.Exists(path))
        {
            var h = CreateFileW(LongPath(path), DELETE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, 0, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, 0);
            if (h != -1) { CloseHandle(h); return null; }
            return Marshal.GetLastPInvokeError() == ERROR_SHARING_VIOLATION ? path : null;
        }
        if (!Directory.Exists(path)) return null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true }))
            {
                if (clock.Elapsed > budget) return null;
                var h = CreateFileW(LongPath(f), DELETE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, 0, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, 0);
                if (h != -1) { CloseHandle(h); continue; }
                if (Marshal.GetLastPInvokeError() == ERROR_SHARING_VIOLATION) return f;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private const int ERROR_SHARING_VIOLATION = 32;
    private const uint DELETE = 0x00010000, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4, OPEN_EXISTING = 3,
        FILE_FLAG_BACKUP_SEMANTICS = 0x02000000, FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint h);

    private static void CopyDirectoryFacts(string from, string to)
    {
        const FileAttributes marks = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly;
        try
        {
            var was = new DirectoryInfo(from);
            if (!was.Exists || !Directory.Exists(to)) return;
            Directory.SetCreationTimeUtc(to, was.CreationTimeUtc);
            Directory.SetLastWriteTimeUtc(to, was.LastWriteTimeUtc);
            // (A drive's top folder is always marked hidden + system: not carried to what's made of it.)
            if ((was.Attributes & marks) is var has and not 0 && Path.GetDirectoryName(from) is not null) File.SetAttributes(to, File.GetAttributes(to) & ~marks | has);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Tests only: moves within one drive go the way moves to another drive do (copy, check, delete).</summary>
    internal static bool TestAsOtherDrive { get; set; }
    /// <summary>Tests: every drive counts as a hard disk (copies take turns).</summary>
    internal static bool TestSpins { get; set; }

    private static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(FolderPath.Plain(a))), Path.GetPathRoot(Path.GetFullPath(FolderPath.Plain(b))), StringComparison.OrdinalIgnoreCase);

    /// <summary>\\?\ prefix lets CopyFileEx handle paths longer than 260 characters.</summary>
    private static string LongPath(string p) => FolderPath.Long(p);

    private const int PROGRESS_CONTINUE = 0, PROGRESS_CANCEL = 1;
    private const uint COPY_FILE_FAIL_IF_EXISTS = 0x1;
    private const int ERROR_REQUEST_ABORTED = 1235, ERROR_ACCESS_DENIED = 5;

    private delegate int CopyProgressRoutine(long totalFileSize, long totalBytesTransferred, long streamSize, long streamBytesTransferred,
        uint streamNumber, uint callbackReason, nint sourceFile, nint destinationFile, nint data);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileExW(string existing, string newFile, CopyProgressRoutine progress, nint data, ref int cancel, uint flags);
}
