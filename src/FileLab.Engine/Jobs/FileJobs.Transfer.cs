using FileLab.Engine.FileSystem;
using FileLab.Engine.Naming;

namespace FileLab.Engine.Jobs;

/// <summary>Copying and moving: what is asked, what is replaced, what happens when some of it fails, and the Undo of it all.</summary>
public sealed partial class FileJobs
{
    private const long CloudDownloadAsk = 5L * 1024 * 1024 * 1024;

    /// <summary>How much a copy is: files, bytes, how much of it is only in the cloud (would be downloaded to be read), and
    /// the files too big for the drive it's going to (not in <paramref name="Bytes"/>).</summary>
    private readonly record struct Amount(int Files, long Bytes, long OnlineOnly, int TooBig, string? FirstTooBig);

    /// <summary>All of that in one look — it was gone through once for the cloud, again for the size and again by the
    /// copy. Names, sizes and marks only: nothing is downloaded to find out. Folder links aren't followed; what can't be
    /// read counts as nothing.</summary>
    private static Amount Measure(IEnumerable<string> paths, long most, CancellationToken ct)
    {
        const FileAttributes cloudOnly = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000; // (recall on open / on data access)
        int files = 0, tooBig = 0;
        long bytes = 0, online = 0;
        string? first = null;
        void Add(string? name, long length, FileAttributes marks)
        {
            if ((++files & 1023) == 0) ct.ThrowIfCancellationRequested();
            if (length > most) { tooBig++; first ??= name; return; }
            bytes += length;
            if ((marks & cloudOnly) != 0) online += length;
        }
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(path)) { var f = new FileInfo(path); Add(f.Name, f.Length, f.Attributes); continue; }
                var walk = new System.IO.Enumeration.FileSystemEnumerable<(string? Name, long Length, FileAttributes Marks)>(path,
                    (ref System.IO.Enumeration.FileSystemEntry e) => (e.Length > most ? e.FileName.ToString() : null, e.Length, e.Attributes),
                    new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
                {
                    ShouldIncludePredicate = static (ref System.IO.Enumeration.FileSystemEntry e) => !e.IsDirectory,
                    ShouldRecursePredicate = FolderLinks.ShouldRecurse,
                };
                foreach (var (name, length, marks) in walk) Add(name, length, marks);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new Amount(files, bytes, online, tooBig, first);
    }

    /// <summary>
    /// Copies or moves into a folder. Names already there are asked about, as in Windows: Replace / Skip / Keep both /
    /// decide for each; same-name folders merge. Items whose name is free go across as they are;
    /// duplicating in place numbers in the chosen style (never "(2)" unless chosen). Replaced files go to the Recycle
    /// Bin first, and Undo puts everything back — the files where they came from, the replaced ones where they were.
    /// </summary>
    /// <returns>How many items arrived.</returns>
    public async Task<int> TransferAsync(IReadOnlyList<string> sources, string targetFolder, bool move)
    {
        if (Blocked(move ? sources : [], targetFolder)) return 0;
        if (move) sources = FolderPath.Outermost(sources);
        // (Pasted or dropped twice: the second would ask about replacing files that are just arriving.)
        if (OwnWork.Same(sources, targetFolder))
        {
            host.Say($"{(sources.Count == 1 ? $"“{Path.GetFileName(sources[0])}” is" : $"These {sources.Count:N0} items are")} already on the way to {FolderName(targetFolder)}");
            return 0;
        }
        using var own = OwnWork.Begin(move ? "moving" : "copying", sources, targetFolder);
        using var whole = FileWork.Begin(move ? "Moving" : "Copying", steps: true); // (from the first look to the last question)
        var planClock = System.Diagnostics.Stopwatch.StartNew();
        string gettingReady = move ? "Getting ready to move" : "Getting ready to copy";
        TransferPlan plan;
        try
        {
            using var ready = Prepare(gettingReady);
            // (A merge looks inside folders. Cancelled: what's still looking is left to end by itself, it changes nothing.)
            plan = await Task.Run(() => TransferPlan.Make(sources, targetFolder, move, Naming)).WaitAsync(ready.Token);
        }
        catch (OperationCanceledException) { host.Log("transfer: cancelled while getting ready"); return 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // (Something went, or can't be looked into, just then: it stopped without a word.)
            host.Say($"Couldn't {(move ? "move" : "copy")}: {ex.Message}");
            return 0;
        }
        host.Log($"transfer plan: {plan.Pairs.Count} ready, {plan.Clashes.Count} clashes, {plan.MergedSources.Count} merged in {planClock.ElapsedMilliseconds} ms");
        if (plan.Problem is { } problem) { host.Say(problem); host.Log("transfer: refused — " + problem); return 0; }
        if (plan.ItemCount == 0) { host.Log("transfer: nothing to do"); return 0; }

        var choices = new Dictionary<Clash, ClashChoice>();
        if (plan.Clashes.Count > 0)
        {
            var asked = host.AskClashes(plan.Clashes, move, HasRecycleBin(targetFolder));
            if (asked is null) { host.Log("transfer: cancelled at the clash dialog"); return 0; } // nothing touched
            choices = asked;
        }
        var pairs = plan.Resolve(choices, out var replaced);
        if (pairs.Count == 0)
        {
            host.Say(plan.Clashes.Count > 0 ? "Nothing to do — everything was skipped"
                : plan.Unreadable > 0 ? $"Couldn't {(move ? "move" : "copy")}: Windows doesn't let File Lab read what's inside"
                : plan.AlreadyThere > 0 ? (plan.AlreadyThere == 1 ? "It's there already" : "They're there already") : "Nothing to do");
            host.Log($"transfer: nothing left to do ({plan.Clashes.Count} skipped, {plan.AlreadyThere} already there)");
            return 0;
        }

        // Enough room on the destination? Asked before anything starts — a copy that runs out of space part-way leaves half
        // the files there (Explorer warns up front too). Moves within one drive need none, unless they're online-only files
        // leaving their cloud folder: those are downloaded.
        Amount amount;
        try
        {
            using var ready = Prepare(gettingReady);
            var token = ready.Token;
            amount = await Task.Run(() =>
            {
                var copying = pairs.Where(p => { token.ThrowIfCancellationRequested(); return !move || !FileCopier.CanJustRename(p.From, p.To); }).Select(p => p.From).ToList();
                return copying.Count == 0 ? default : Measure(copying, FileCopier.LargestFile(targetFolder), token);
            }).WaitAsync(token);
        }
        catch (OperationCanceledException) { host.Log("transfer: cancelled while getting ready"); return 0; }
        if (amount.Files > 0)
        {
            string drive = FolderName(Path.GetPathRoot(targetFolder) ?? targetFolder);
            // Files a FAT32 drive can't hold: said now, not after minutes of copying one.
            if (amount.TooBig > 0)
            {
                string which = amount.TooBig == 1 ? $"“{amount.FirstTooBig}” is" : $"{amount.TooBig:N0} files are";
                const string why = "It's formatted as FAT32, which holds files of up to 4 GB each.";
                if (amount.TooBig == amount.Files) { host.Tell($"{which} too big for {drive}", why); return 0; }
                if (!host.Ask($"{which} too big for {drive}", $"{why} Everything else can go there.", move ? "Move the Rest" : "Copy the Rest")) return 0;
            }
            // Cloud files not on this PC are downloaded to be copied — a big cloud folder can mean a long download, so a lot
            // of it (over 5 GB) is asked about first. Explorer just starts.
            if (amount.OnlineOnly > CloudDownloadAsk && !host.Ask($"{Formatting.Size(amount.OnlineOnly)} of this is only in the cloud",
                    $"It isn't on this PC yet, so it will be downloaded to be {(move ? "moved" : "copied")} — that can take a while.", "Start now")) return 0;
            if (FreeSpace(targetFolder) is { } free && amount.Bytes > free
                && !host.Ask($"There isn't enough space on {drive}",
                    $"This needs {Formatting.Size(amount.Bytes)}, and {Formatting.Size(free)} is free. Started anyway, it stops when the drive is full.",
                    "Start anyway", "Cancel", yesByDefault: false)) return 0;
        }
        return await RunTransferAsync(plan, pairs, replaced, resume: null, targetFolder, move);
    }

    /// <summary>The copy or move itself, once all is asked: also "Try Again" for what didn't go the first time.</summary>
    /// <param name="replaced">Files there now that are to be replaced.</param>
    /// <param name="resume">Folders there that are this same copy, half arrived: carried on with.</param>
    private async Task<int> RunTransferAsync(TransferPlan plan, List<(string From, string To)> pairs, List<string> replaced, HashSet<string>? resume, string targetFolder, bool move)
    {
        if (Outside(move ? pairs.SelectMany(p => new[] { p.From, p.To }) : pairs.Select(p => p.To))) return 0;
        var phase = System.Diagnostics.Stopwatch.StartNew(); // (where the time goes)
        var toReplace = replaced.ToHashSet(StringComparer.OrdinalIgnoreCase); // (all of them, as chosen: for Try Again)
        string? replaceProblem = null;

        // Of the ones being replaced, those that can't go to a Recycle Bin (none on this drive, turned off, too big for it):
        // the new file arrives beside the old one first and then takes its place. The old one was deleted first, so a copy
        // that failed after that left neither.
        var forGood = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (replaced.Count > 0)
        {
            var cannot = await Task.Run(() => replaced.Where(File.Exists).Select(r => (Path: r, Why: WhyForGood(r))).Where(r => r.Why is not null).ToList());
            forGood.UnionWith(cannot.Select(c => c.Path));
            // (On a drive without one the question about the names said so already.)
            if (cannot.Count > 0 && HasRecycleBin(targetFolder)
                && !host.Ask(cannot.Count == 1 ? $"Replace “{Path.GetFileName(cannot[0].Path)}” for good?" : $"Replace {cannot.Count:N0} files for good?",
                    (cannot.Count == 1 ? cannot[0].Why! : "The ones there now can't go to the Recycle Bin: they're too big for it, or it's turned off. This can't be undone."),
                    "Replace", "Skip", danger: true))
            {
                pairs = [.. pairs.Where(p => !forGood.Contains(p.To))];
                replaced = [.. replaced.Where(r => !forGood.Contains(r))];
                replaceProblem = $"{forGood.Count} skipped";
                forGood.Clear();
                if (pairs.Count == 0) { host.Say("Nothing to do — everything was skipped"); return 0; }
            }
        }
        var binned = replaced.Where(r => !forGood.Contains(r)).ToList(); // (to the Recycle Bin, so that Undo brings them back)
        var binnedFrom = DateTime.UtcNow;

        using var working = FileWork.Begin(move ? "Moving" : "Copying", steps: true); // (the whole of it, replaced files too)
        if (binned.Count > 0)
        {
            // The ones being replaced go to the Recycle Bin first. Any that couldn't go (in use…) keep their place, and that
            // file isn't copied.
            bool stopped = (await RecycleAsync($"Moving {Formatting.Count(binned.Count, "replaced file")} to the Recycle Bin", binned, host.Window)).Cancelled;
            if (stopped) // (nothing is copied, and what had already made room goes back)
            {
                var back = await PutBackAsync(binned.Where(p => !Path.Exists(p)).ToList(), (binnedFrom, DateTime.UtcNow));
                host.Say($"Cancelled. Nothing was {(move ? "moved" : "copied")}");
                return 0;
            }
            var stuck = binned.Where(Path.Exists).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (stuck.Count > 0)
            {
                pairs = [.. pairs.Where(p => !stuck.Contains(p.To))];
                binned.RemoveAll(stuck.Contains);
                bool guarded = stuck.All(p => Path.GetDirectoryName(p) is { } folder && !FileCopier.MayAddTo(folder));
                replaceProblem = $"{stuck.Count} {(guarded ? "not replaced: administrator permission wasn't given" : "couldn't be replaced (in use?)")}";
            }
        }
        var binnedWhen = (binnedFrom, DateTime.UtcNow);
        if (pairs.Count == 0) { host.Say(replaceProblem ?? "Nothing to do"); return 0; }

        string what = pairs.Count == 1 ? $"“{Path.GetFileName(pairs[0].From)}”" : $"{pairs.Count} items";
        long tPrep = phase.ElapsedMilliseconds;
        JobProgress? card = null;
        var result = await RunAsync($"{(move ? "Moving" : "Copying")} {what} to {FolderName(targetFolder)}",
            op => { card = op; return FileCopier.RunAsync(pairs, move, op.Control, op, forGood, resume); });
        long tRun = phase.ElapsedMilliseconds;
        // Refused for want of rights (a protected folder: Program Files, Windows, another user's): done by
        // Windows with administrator permission (its own UAC prompt) — File Lab itself never runs as administrator.
        if (result.NeedAdmin.Count > 0 && await TransferAsAdminAsync(result.NeedAdmin, targetFolder, move, forGood) is { } elevated)
            result.Completed.AddRange(elevated);
        if (move) plan.RemoveEmptyMergedSources(); // merged folders left empty by the move (ones with skipped files stay)
        // A replacement that didn't arrive (cancelled, disk full, unreadable…): the file it was to replace goes back
        // at once — never left with neither version in place.
        var doneTo = result.Completed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notArrived = binned.Where(r => !doneTo.Contains(r) && !Path.Exists(r)).ToList();
        if (notArrived.Count > 0)
        {
            var missing = notArrived.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inBin = new List<string>();
            var back = await PutBackAsync(notArrived, binnedWhen, inBin);
            if (inBin.Count > 0)
                host.Tell(inBin.Count == 1 ? $"“{Path.GetFileName(inBin[0])}” is in the Recycle Bin" : $"{inBin.Count} files are in the Recycle Bin",
                    "The new version wasn't put in its place, and Windows needs administrator permission to bring the old one back. To bring it back: open the Recycle Bin, right-click it and choose Restore.");
            var gone = notArrived.Where(p => !Path.Exists(p) && !inBin.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
            var theirs = gone.Count == 0 ? [] : await Task.Run(() => RecycleBin.InAnothersBin(gone, binnedWhen));
            if (theirs.Count > 0) TellAnothersBin(theirs, replacing: true);
            host.Log($"transfer: {notArrived.Count} replacement(s) didn't arrive — {back.Count} old version(s) put back");
            binned.RemoveAll(missing.Contains);
        }
        // "Try Again", beside the list of what went wrong: just what didn't go, and folders carried on with.
        var again = result.Failed.Concat(result.Partly).ToList();
        if (card is not null && !result.Cancelled && again.Count > 0)
            card.Retry = () => _ = RunTransferAsync(plan, again, again.Select(p => p.To).Where(t => toReplace.Contains(t) && File.Exists(t)).ToList(),
                result.Partly.Select(p => p.To).ToHashSet(StringComparer.OrdinalIgnoreCase), targetFolder, move);

        if (result.Completed.Count == 0 && result.Partly.Count == 0)
        {
            if (result.Errors.Count == 0) return 0;
            // Moving something in use (open in another program, or a program working inside a folder): say who has it.
            if (move && result.Errors.Any(e => Path.Exists(e.Path))) _ = ExplainInUseAsync("move", result.Errors.Select(e => e.Path).Where(Path.Exists).Distinct().ToList(), $"Couldn't move: {result.Errors[0].Error}");
            else host.Say($"Couldn't {(move ? "move" : "copy")}: {result.Errors[0].Error}");
            return 0;
        }

        // What really happened to each: some of a move may have ended as a copy, its original kept (result.OriginalKept).
        var kept = result.OriginalKept.Select(p => p.To).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var donePairs = pairs.Where(p => doneTo.Contains(p.To)).ToList();
        var moved = donePairs.Where(p => move && !kept.Contains(p.To)).ToList();
        var copied = donePairs.Where(p => !move || kept.Contains(p.To)).ToList();

        var overwritten = forGood.Where(doneTo.Contains).ToList();
        var replacedDone = binned.Where(doneTo.Contains).ToList();
        int replacedCount = replacedDone.Count;
        // (Those in an administrator's bin can't be brought back from here.)
        var theirBin = replacedDone.Count == 0 ? [] : (await Task.Run(() => RecycleBin.InAnothersBin(replacedDone, binnedWhen))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        replacedDone.RemoveAll(theirBin.Contains);
        // (A copy that took the place of a file Undo can't bring back isn't undone: that would leave neither.)
        bool undoable = PushTransferUndo(new TransferDone(moved, copied.Where(p => !forGood.Contains(p.To) && !theirBin.Contains(p.To)).ToList(), result.Partly, replacedDone,
            result.OriginalLeft.Select(p => p.From).ToHashSet(StringComparer.OrdinalIgnoreCase), move, binnedWhen));

        var arrived = donePairs.Concat(result.Partly).Select(p => p.To);
        host.Select(arrived);
        string note = donePairs.Count == 0 ? PartlyNote(result, move, undoable)
            : TransferNote(donePairs.Select(p => p.From).ToList(), pairs.Count, targetFolder, move, result, undoable);
        if (replacedCount + overwritten.Count > 0) note += $" — {replacedCount + overwritten.Count} replaced" + (overwritten.Count > 0 ? "" : theirBin.Count == 0 ? " (old ones in the Recycle Bin)" : replacedDone.Count == 0 ? " (old ones in the administrator's Recycle Bin)" : " (some old ones in the administrator's Recycle Bin)");
        if (plan.Unreadable + result.Unreadable is > 0 and var unread)
            note += unread == 1 ? " — one folder inside couldn't be read and was left out" : $" — {unread:N0} folders inside couldn't be read and were left out";
        host.Log($"transfer: {(move ? "moved" : "copied")} {donePairs.Count}, partly {result.Partly.Count}, kept {kept.Count}, replaced {replacedCount}, overwritten {overwritten.Count}, clashes {plan.Clashes.Count}, merged {plan.MergedSources.Count}" +
            $" (ms: before {tPrep}, files {tRun - tPrep}, undo+note {phase.ElapsedMilliseconds - tRun})");
        host.Say((replaceProblem is null ? note : $"{note} — {replaceProblem}"));
        return donePairs.Count;
    }

    private static bool SameFile(string a, string b)
    {
        var (x, y) = (new FileInfo(a), new FileInfo(b));
        return x.Exists && y.Exists && x.Length == y.Length && (x.LastWriteTimeUtc - y.LastWriteTimeUtc).Duration() <= TimeSpan.FromSeconds(2); // (FAT drives keep times to 2 s)
    }

    /// <summary>What a copy or move did, for its Undo.</summary>
    private sealed record TransferDone(List<(string From, string To)> Moved, List<(string From, string To)> Copied, List<(string From, string To)> Partly,
        List<string> Replaced, HashSet<string> Left, bool Move, (DateTime From, DateTime To) BinnedWhen);

    /// <summary>
    /// One Undo for the whole transfer: moved files go back where they came from (copies are removed), then the
    /// files they replaced come back out of the Recycle Bin into their places. Redo does it all again.
    /// </summary>
    /// <returns>False: there's nothing Undo could do.</returns>
    private bool PushTransferUndo(TransferDone did)
    {
        if (did.Moved.Count + did.Copied.Count + did.Partly.Count == 0) return false;
        var (replaced, move, binnedWhen) = (did.Replaced, did.Move, did.BinnedWhen);
        var done = did.Moved.Concat(did.Copied).ToList();
        var allBack = did.Moved.Select(p => (p.To, p.From)).ToList();
        var allCopies = did.Copied.Select(p => (p.To, p.From)).ToList();
        var replacedSet = replaced.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The copies as they arrived: Undo removes only those nobody has changed since. (Those that replaced a file have
        // their own way, below.)
        var made = new MadeItems(allCopies.Where(b => !replacedSet.Contains(b.To)).Select(b => b.To).Concat(did.Partly.Select(p => p.To)));
        // What this transfer has put there and hasn't taken back: all that Undo may touch. After an Undo and a Redo that didn't
        // do everything, another file may have one of the names.
        var standing = done.Select(d => d.To).ToHashSet(StringComparer.OrdinalIgnoreCase);
        async Task Undo()
        {
            Allowed(done.Select(d => d.To).Concat(move ? done.Select(d => d.From) : []).Concat(did.Partly.Select(p => p.To)));
            var back = allBack.Where(b => standing.Contains(b.To)).ToList();
            var copies = allCopies.Where(b => standing.Contains(b.To)).ToList();
            if (back.Count > 0)
            {
                foreach (var (_, original) in back)
                    try { Directory.CreateDirectory(Path.GetDirectoryName(original)!); } // merged folders may be gone
                    catch (UnauthorizedAccessException) { } // (a protected folder: the move back below asks)
                {
                    // (Left: a folder of which something stayed where it was — what's gone from it is put back in.)
                    var undone = await RunAsync("Undoing move", op => FileCopier.RunAsync(back, true, op.Control, op, resume: did.Left));
                    var arrivedBack = undone.Completed.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var isBack = back.Where(b => arrivedBack.Contains(b.From)).ToList();
                    standing.ExceptWith(isBack.Select(b => b.To));
                    if (undone.Completed.Count < back.Count)
                    {
                        int left = back.Count(b => !arrivedBack.Contains(b.From) && Path.Exists(b.To));
                        if (undone.Completed.Count == 0 && undone.Cancelled) throw new OperationCanceledException();
                        if (undone.Completed.Count == 0 && left > 0) throw new IOException(undone.Errors.Count > 0 ? undone.Errors[0].Error : "Windows couldn't move it back");
                        Steps.Say(undone.Completed.Count == 0 && left == 0 ? (back.Count == 1 ? $"“{Path.GetFileName(back[0].To)}” isn't there any more" : "They aren't there any more")
                            : $"Moved {undone.Completed.Count} of {back.Count} back" + (undone.Cancelled ? " — cancelled" : undone.Errors.Count > 0 ? $" — {undone.Errors[0].Error}" : ""),
                            nothing: undone.Completed.Count == 0 && left == 0);
                    }
                }
            }
            if (copies.Count + did.Partly.Count > 0)
            {
                // A copy that replaced a file is deleted outright (its original is still where it came from): the Recycle
                // Bin then hands back the replaced file — it gives the newest one deleted under a name. Changed since (or
                // its original gone): it's the only one of its kind now, so it goes to the Recycle Bin — under a name of
                // its own there, or the bin would hand it back in place of the replaced file. (It was deleted outright: an
                // hour's work in it would have gone with one Ctrl+Z.)
                var guarded = new List<string>(); // (in a protected folder)
                foreach (var (copy, original) in copies.Where(b => replacedSet.Contains(b.To) && File.Exists(b.To)))
                    try
                    {
                        if (SameFile(copy, original)) { File.Delete(copy); standing.Remove(copy); continue; }
                        string kept = Path.Combine(Path.GetDirectoryName(copy)!, NameCollision.GetAvailableName(Path.GetDirectoryName(copy)!, Path.GetFileName(copy), false, NewItemNaming));
                        File.Move(copy, kept);
                        standing.Remove(copy);
                        await ShellOperations.RecycleAsync([kept], host.Window);
                        Steps.Say(Path.Exists(kept) ? $"“{Path.GetFileName(copy)}” had been changed since — it's kept as “{Path.GetFileName(kept)}”"
                            : $"“{Path.GetFileName(copy)}” had been changed since — that version is in the Recycle Bin");
                    }
                    catch (UnauthorizedAccessException) { guarded.Add(copy); }
                    catch (IOException) { }
                // Windows takes those to the Recycle Bin, asking for permission. The replaced file is told from them there by
                // when it was deleted (binnedWhen).
                if (guarded.Count > 0) await RecycleAsync("Undoing copy", guarded, host.Window);
                var rest = copies.Where(b => !replacedSet.Contains(b.To) && Path.Exists(b.To)).Select(b => b.To)
                    .Concat(did.Partly.Where(p => Path.Exists(p.To) && Path.Exists(p.From)).Select(p => p.To)).ToList(); // (half a folder: only while the whole one is there)
                var changed = (await made.LookAsync()).Changed.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var stays = rest.Where(changed.Contains).ToList();
                rest.RemoveAll(changed.Contains);
                if (stays.Count > 0) Steps.Say(ChangedSince(stays), nothing: rest.Count == 0 && back.Count == 0 && replaced.Count == 0);
                if (rest.Count > 0) await RecycleAsync("Undoing copy", rest, host.Window);
                // (In a protected folder Windows asks for permission itself; told no, they stay, and it isn't asked again.)
                var still = rest.Where(Path.Exists).ToList();
                if (still.Count > 0 && stays.Count == 0)
                    Steps.Say(still.Count == 1 ? $"“{Path.GetFileName(still[0])}” is still there" : $"{still.Count:N0} of them are still there",
                        nothing: still.Count == rest.Count && back.Count == 0 && replaced.Count == 0);
                standing.RemoveWhere(p => !Path.Exists(p));
            }
            if (replaced.Count == 0) return;
            var inBin = new List<string>();
            var restored = await PutBackAsync(replaced, binnedWhen, inBin);
            var returned = restored.ToHashSet(StringComparer.OrdinalIgnoreCase);
            inBin.AddRange(replaced.Where(r => !returned.Contains(r) && Path.Exists(r))); // (the copy still in its place)
            if (restored.Count < replaced.Count)
                Steps.Say($"Brought back {restored.Count} of {replaced.Count} replaced files — the rest " + (inBin.Count > 0 ? "are still in the Recycle Bin"
                    : await Task.Run(() => RecycleBin.InAnothersBin(replaced.Except(restored, StringComparer.OrdinalIgnoreCase).ToList(), binnedWhen).Count > 0) ? "are in the administrator's Recycle Bin" : "aren't in the Recycle Bin"));
        }
        async Task Redo()
        {
            Allowed(done.Select(d => d.To).Concat(move ? done.Select(d => d.From) : []));
            if (done.Count == 0) { Steps.Say("Copy it once more instead: only part of it had arrived", nothing: true); return; }
            var todo = done.Where(d => !standing.Contains(d.To) || !Path.Exists(d.To) && Path.Exists(d.From)).ToList(); // (what Undo left where it is needs nothing, unless it has gone since)
            var todoTo = todo.Select(d => d.To).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var again = replaced.Where(r => todoTo.Contains(r) && Path.Exists(r)).ToList();
            var from = DateTime.UtcNow;
            if (again.Count > 0 && (await RecycleAsync($"Moving {Formatting.Count(again.Count, "replaced file")} to the Recycle Bin", again, host.Window)).Cancelled)
            {
                await PutBackAsync(again.Where(p => !Path.Exists(p)).ToList(), (from, DateTime.UtcNow));
                throw new OperationCanceledException();
            }
            binnedWhen = (from, DateTime.UtcNow);
            var redone = await RunAsync(move ? "Moving again" : "Copying again", op => FileCopier.RunAsync(todo, move, op.Control, op));
            var arrived = redone.Completed.ToHashSet(StringComparer.OrdinalIgnoreCase);
            standing.UnionWith(arrived);
            made = made.Again([.. allCopies.Select(c => c.To).Where(p => arrived.Contains(p) && !replacedSet.Contains(p))]);
            // (One that didn't come this time: the file it was to replace goes back at once, as the first time.)
            var missing = again.Where(r => !arrived.Contains(r) && !Path.Exists(r)).ToList();
            if (missing.Count > 0) await PutBackAsync(missing, binnedWhen);
            var kept = redone.OriginalKept.Select(p => p.To).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var isMoved = todo.Where(d => move && arrived.Contains(d.To) && !kept.Contains(d.To)).ToList();
            var isCopied = todo.Where(d => arrived.Contains(d.To) && (!move || kept.Contains(d.To))).ToList();
            if (redone.Completed.Count == 0 && redone.Cancelled) throw new OperationCanceledException();
            if (redone.Completed.Count == 0 && redone.Errors.Count > 0) throw new IOException(redone.Errors[0].Error);
            if (redone.Completed.Count < todo.Count) Steps.Say($"{(move ? "Moved" : "Copied")} {redone.Completed.Count} of {todo.Count} again" + (redone.Errors.Count > 0 ? $" — {redone.Errors[0].Error}" : ""));
        }
        string what = $"{(move ? "Move" : "Copy")} {Formatting.Count(done.Count + did.Partly.Count, "item")}" + (replaced.Count > 0 ? $", replacing {replaced.Count}" : "");
        Steps.Push(new DelegateUndoable(what, Undo, Redo));
        return true;
    }

    /// <summary>
    /// Whether replaced files can go to the Recycle Bin on this drive. Windows has one on fixed drives (internal and
    /// most external hard disks); network shares and removable sticks/cards have none — there Windows deletes instead.
    /// </summary>
    private static bool HasRecycleBin(string folder)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (root is null || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            return new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return false; }
    }

    /// <summary>
    /// The note after a move or copy (a paste, a drag and drop): "Moved “report.pdf” here",
    /// "Moved 12 items to Work", "Copied 3 of 4 items to Archive — 1 couldn't be copied: …", with the undo
    /// shortcut. Duplicating in the same folder says so instead.
    /// </summary>
    private string TransferNote(IReadOnlyList<string> done, int asked, string target, bool move, OperationResult result, bool undoable)
    {
        string verb = move ? "Moved" : "Copied";
        // What was to be moved and is there twice now, its original kept: why (it said "Moved").
        string? why = result.OriginalKept.Count == 0 ? null
            : result.Errors.Where(e => e.Path == result.OriginalKept[0].From).Select(e => e.Error[(e.Error.IndexOf(": ", StringComparison.Ordinal) + 2)..]).FirstOrDefault();
        if (result.OriginalKept.Count > 0 && done.Count == 1)
            return $"“{Trim(Path.GetFileName(done[0]))}” was copied, not moved" + (why is null ? "" : $": {why}");
        bool duplicate = !move && done.All(p => string.Equals(Path.GetDirectoryName(p), Path.TrimEndingDirectorySeparator(target), StringComparison.OrdinalIgnoreCase));
        string what = done.Count == 1 ? $"“{Trim(Path.GetFileName(done[0]))}”" : $"{done.Count} items";
        if (done.Count < asked) what = $"{done.Count} of {asked} items";
        string where = $" to {Trim(FolderName(target))}";
        string note = duplicate ? $"Duplicated {what}" : $"{verb} {what}{where}";
        string? firstError = result.Errors.Select(e => e.Error).FirstOrDefault(e => !e.StartsWith("Copied, but", StringComparison.Ordinal));
        if (done.Count < asked && firstError is not null)
            note += $" — {asked - done.Count} couldn't be {(move ? "moved" : "copied")}{(result.Partly.Count > 0 ? " whole" : "")}: {firstError}";
        else if (result.OriginalKept.Count > 0)
            note += $" — {result.OriginalKept.Count} only copied, the original kept" + (why is null ? "" : $": {why}");
        else if (undoable && UndoKey is { } undo)
            note += $" · {undo} to undo";
        return note;
    }

    /// <summary>The note when all there is to show for it is part of a folder (cancelled, or files in it refused). It said
    /// nothing at all, and Ctrl+Z undid something older.</summary>
    private string PartlyNote(OperationResult result, bool move, bool undoable)
    {
        string what = result.Partly.Count == 1 ? $"“{Trim(Path.GetFileName(result.Partly[0].From))}”" : $"{result.Partly.Count} folders";
        string note = result.Cancelled ? $"Cancelled — part of {what} was copied"
            : result.Errors.Count == 1 ? $"Copied {what}, but for one thing in it: {result.Errors[0].Error}"
            : $"Copied {what}, but for {result.Errors.Count:N0} things in it: {result.Errors[0].Error}";
        if (move) note += ". Nothing was taken away where it was";
        return undoable && UndoKey is { } undo ? $"{note} · {undo} removes the copy" : note;
    }
}
