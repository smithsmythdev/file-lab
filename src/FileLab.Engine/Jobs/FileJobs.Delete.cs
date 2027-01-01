using FileLab.Engine.FileSystem;
using FileLab.Engine.Naming;

namespace FileLab.Engine.Jobs;

/// <summary>Deleting, to the Recycle Bin or for good, and bringing it back.</summary>
public sealed partial class FileJobs
{
    /// <summary>Can this go to a Recycle Bin (a fixed drive)? USB sticks and network shares have none.</summary>
    private static bool CanRecycle(string path) => HasRecycleBin(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? path);

    /// <summary>
    /// Why this can't go to the Recycle Bin and would be deleted for good instead; null if it can. Too big for it: Windows
    /// would ask in a box of its own, so it's told from the size first and asked in File Lab's, like any delete for good.
    /// </summary>
    internal static string? WhyForGood(string path)
    {
        long? size = null;
        if (!CanRecycle(path))
            // No Recycle Bin on this drive: short and not claiming more than File Lab knows — a NAS may keep its own recycle
            // bin.
            return IsNetworkFolder(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? path)
                ? "Network drives skip Windows' Recycle Bin." : "This drive has no Recycle Bin, so this can't be undone.";
        // (Windows' Recycle Bin doesn't take these: "the file name is too long".)
        if (ShellOperations.IsTooLong(path)) return "Its path is too long for the Recycle Bin, so this can't be undone.";
        if (ShellOperations.HoldsOddName(path)) return "A name in it ends in a dot or a space, which the Recycle Bin can't take, so this can't be undone.";
        if (RecycleBin.Limit(path) is not { } most) return null;
        if (most == 0) return "The Recycle Bin is turned off for this drive, so this can't be undone.";
        try { if (new FileInfo(path) is { Exists: true } f && (f.Attributes & FileAttributes.Offline) == 0) size = f.Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return size > most ? $"It's too big for the Recycle Bin, which takes up to {Formatting.Size(most)} on this drive, so this can't be undone." : null;
    }

    /// <summary>More than this many at once are asked about first.</summary>
    private const int ManyItems = 10;

    /// <summary>
    /// To the Recycle Bin (Undo brings them back) or deleted for good. Items on a drive with no Recycle Bin are always
    /// deleted for good — asked first in File Lab's own box, never silently, and never called "moved to
    /// the Recycle Bin" with an Undo that can't bring them back. False if nothing happened. </summary>
    public async Task<bool> DeleteAsync(List<string> paths, bool permanent)
    {
        if (Blocked(paths)) return false;
        paths = FolderPath.Outermost(paths);
        using var looking = FileWork.Begin("Deleting", steps: true); // (what can go to the bin, what is asked)
        var chosen = paths;
        var going = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // (Off the window's thread: Windows is asked about each, which thousands of files held the window for.)
        var asked = paths;
        var cannot = permanent ? [] : await Task.Run(() => asked.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => (Path: p, Why: WhyForGood(p))).Where(p => p.Why is not null).ToDictionary(p => p.Path, p => p.Why!, StringComparer.OrdinalIgnoreCase));
        var forGood = permanent ? paths : paths.Where(cannot.ContainsKey).ToList();
        var toBin = permanent ? [] : paths.Where(p => !cannot.ContainsKey(p)).ToList();
        // To the Recycle Bin: asked only for more items than are picked by a slip of the hand.
        int binning = toBin.Count(going.Contains);
        bool AskBin()
        {
            string what = binning == 1 ? $"“{Path.GetFileName(toBin[0])}”" : $"{binning:N0} items";
            return host.Ask($"Move {what} to the Recycle Bin?", toBin.Any(RecycleBin.GoesToAnothersBin)
                ? "An administrator has to allow this, and Undo can't bring everything back." : "Undo brings " + (binning == 1 ? "it" : "them") + " back.", "Move to Recycle Bin");
        }
        if (binning > ManyItems && !AskBin()) return false;
        // Deleting for good is always asked first — in File Lab's own box (Windows isn't asked again: DeletePermanentlyAsync).
        // Never silently: either the user chose it (Shift+Delete), or it can't go to a Recycle Bin, and the box says why.
        if (forGood.Count > 0)
        {
            var picked = chosen.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var shown = forGood.Where(picked.Contains).ToList();
            if (shown.Count == 0) shown = forGood;
            string what = shown.Count == 1 ? $"“{Path.GetFileName(shown[0])}”" : $"these {shown.Count} items";
            string why = permanent ? "They won't go to the Recycle Bin. This can't be undone."
                : shown.Count > 1 && cannot[shown[0]].StartsWith("It's too big") ? "They're too big for the Recycle Bin, so this can't be undone."
                : cannot[shown[0]];
            // (A network drive may keep a bin of its own: not called "for good" there.)
            bool sure = permanent || cannot[shown[0]].Contains("can't be undone");
            string title = sure ? $"Delete {what} for good?" : $"Delete {what}?";
            if (!host.Ask(title, why.Replace("They", shown.Count == 1 ? "It" : "They"), sure ? "Delete for Good" : "Delete", danger: true))
            {
                if (toBin.Count == 0) return false;
                forGood.Clear(); // (the rest still go to the Recycle Bin)
            }
        }
        // (In words, for the progress shown.)
        string Doing()
        {
            var one = toBin.Concat(forGood).Where(going.Contains).ToList();
            string what = one.Count == 1 ? $"“{Path.GetFileName(Path.TrimEndingDirectorySeparator(one[0]))}”" : $"{one.Count:N0} items";
            return forGood.Count == 0 ? $"Moving {what} to the Recycle Bin" : $"Deleting {what}" + (toBin.Count == 0 && permanent ? " for good" : "");
        }
        using var working = FileWork.Begin(Doing(), steps: true); // (the whole of it)
        looking.Dispose(); // (what is being done is said from here on)
        bool ok = true, cancelled = false;
        int inside = 0; // (how many went, those in folders too)
        List<string> held = [];
        HashSet<string> gone = [];
        (DateTime From, DateTime To) when = default; // (when they went into the bin: Undo brings back those, not another of the same name)
        try
        {
            // Open in another program (a document being edited): left where it is, and File Lab says
            // which program has it — not Windows' "File In Use" box.
            var heldPaths = paths;
            // (Gone already, by another window or program: not said to be in the Recycle Bin.)
            var lost = await Task.Run(() => heldPaths.Where(p => !Path.Exists(p)).ToHashSet(StringComparer.OrdinalIgnoreCase));
            if (lost.Count > 0)
            {
                toBin.RemoveAll(lost.Contains);
                forGood.RemoveAll(lost.Contains);
                heldPaths = paths = [.. paths.Where(p => !lost.Contains(p))];
                if (paths.Count == 0) host.Say(lost.Count == 1 ? $"“{Path.GetFileName(lost.First())}” isn't there any more" : "They aren't there any more");
            }
            held = await Task.Run(() =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                return heldPaths.Where(p => FileCopier.HeldOpen(p, TimeSpan.FromSeconds(1.5) - clock.Elapsed) is not null).ToList();
            });
            if (held.Count > 0)
            {
                var skip = new HashSet<string>(held, StringComparer.OrdinalIgnoreCase);
                toBin.RemoveAll(skip.Contains);
                forGood.RemoveAll(skip.Contains);
                paths = [.. paths.Where(p => !skip.Contains(p))];
            }
            when.From = DateTime.UtcNow;
            (ok, cancelled, inside) = await RunDeleteAsync(Doing(), toBin, forGood);
            when.To = DateTime.UtcNow;
        }
        finally
        {
            var asked2 = paths.Concat(toBin).Concat(forGood).ToHashSet(StringComparer.OrdinalIgnoreCase);
            gone = await Task.Run(() => asked2.Where(p => !Path.Exists(p)).ToHashSet(StringComparer.OrdinalIgnoreCase)); // (off the window's thread: thousands, or a slow drive)
        }
        var binned = toBin.Where(gone.Contains).ToList();
        var destroyed = forGood.Where(gone.Contains).ToList();
        if (binned.Count + destroyed.Count == 0)
        {
            if (held.Count > 0) await ExplainInUseAsync("delete", held);
            else if (cancelled) host.Say(inside > 0 && forGood.Count > 0 ? $"Stopped, but {Formatting.Count(inside, "item")} in there {(inside == 1 ? "was" : "were")} already deleted for good" : "Cancelled. Nothing was deleted");
            else if (paths.Count > 0) await ExplainInUseAsync("delete", paths); // (Windows refused, without a reason)
            if (inside > 0) await host.RefreshAsync();
            return false;
        }
        // (In an administrator's bin instead of this account's: no Undo is offered for those, and it's said.)
        var theirs = binned.Count == 0 ? [] : await Task.Run(() => RecycleBin.InAnothersBin(binned, when));
        if (binned.Count > theirs.Count)
        {
            paths = binned.Except(theirs, StringComparer.OrdinalIgnoreCase).ToList();
            List<string> broughtBack = []; // (Redo takes those away again, never another that has the name of one still in the bin)
            // Undo = restore from the Recycle Bin.
            Steps.Push(new DelegateUndoable(paths.Count == 1 ? $"Delete “{Path.GetFileName(paths[0])}”" : $"Delete {paths.Count} items",
                async () =>
                {
                    Allowed(paths);
                    var refused = new List<string>();
                    bool stopped = false;
                    var restored = await PutBackAsync(paths, when, refused, () => stopped = true);
                    broughtBack = restored;
                    if (stopped && restored.Count == 0) throw new OperationCanceledException();
                    if (stopped)
                    {
                        Steps.Say($"Stopped: restored {restored.Count:N0} of {paths.Count:N0}. The rest are still in the Recycle Bin");
                        host.Select(restored);
                        return;
                    }
                    if (refused.Count > 0)
                    {
                        Steps.Say(restored.Count == 0 ? $"Not brought back — administrator permission wasn't given. {(paths.Count == 1 ? "It's" : "They're")} still in the Recycle Bin"
                            : $"Restored {restored.Count} of {paths.Count} — administrator permission wasn't given for the rest: they're still in the Recycle Bin", nothing: restored.Count == 0);
                        host.Select(restored);
                        return;
                    }
                    // (Not back: something of that name is there now — or it's no longer in the bin.)
                    if (restored.Count < paths.Count)
                    {
                        bool taken = paths.Except(restored, StringComparer.OrdinalIgnoreCase).Any(Path.Exists);
                        if (restored.Count == 0 && taken) throw new IOException("something of that name is there now — it's still in the Recycle Bin");
                        // (Files that were only online never come into Windows' bin: the cloud app keeps its own.)
                        string? cloud = taken ? null : paths.Except(restored, StringComparer.OrdinalIgnoreCase).Select(p => FileCopier.CloudRootOf?.Invoke(p) is { } at ? Path.GetFileName(Path.TrimEndingDirectorySeparator(at)) : null).FirstOrDefault(c => c is not null);
                        var missing = paths.Except(restored, StringComparer.OrdinalIgnoreCase).ToList();
                        if (!taken && cloud is null && await Task.Run(() => RecycleBin.InAnothersBin(missing, when).Count == missing.Count))
                            Steps.Say((restored.Count == 0 ? "" : $"Restored {restored.Count} of {paths.Count}. ") + (missing.Count == 1 ? "It's" : "They're") + " in the administrator's Recycle Bin. Only they can bring " + (missing.Count == 1 ? "it" : "them") + " back", nothing: restored.Count == 0);
                        else Steps.Say(cloud is not null ? (restored.Count == 0 ? "" : $"Restored {restored.Count} of {paths.Count}. ") + $"{(paths.Count == 1 ? "It isn't" : "The rest aren't")} in this PC's Recycle Bin — look in the deleted files on {cloud}'s website"
                            : restored.Count == 0 ? (paths.Count == 1 ? "It can't be brought back — it isn't in the Recycle Bin any more" : "They can't be brought back — they aren't in the Recycle Bin any more") + ". Windows may have made room there for newer things"
                            : $"Restored {restored.Count} of {paths.Count} — the rest {(taken ? "are still in the Recycle Bin: something of that name is there now" : "aren't in the Recycle Bin any more")}", nothing: restored.Count == 0);
                    }
                    host.Select(restored);
                },
                async () =>
                {
                    var from = DateTime.UtcNow;
                    var again = broughtBack.Where(Path.Exists).ToList();
                    if ((await RecycleAsync($"Moving {Formatting.Count(again.Count, "item")} to the Recycle Bin", again, host.Window)).Cancelled && again.All(Path.Exists)) throw new OperationCanceledException();
                    when = (from, DateTime.UtcNow);
                }));
        }
        await host.RefreshAsync();
        int wanted = toBin.Count + forGood.Count, went = binned.Count + destroyed.Count;
        if (cancelled && went < wanted) host.Say($"Stopped: {went:N0} of {wanted:N0} {(destroyed.Count == 0 ? "went to the Recycle Bin" : "were deleted")}");
        else host.Say(binned.Count == 0 ? $"Deleted {Formatting.Count(destroyed.Count, "item")}" + (permanent ? "" : " for good")
            : destroyed.Count == 0 ? $"Moved {Formatting.Count(binned.Count, "item")} to the Recycle Bin"
            : $"Moved {Formatting.Count(binned.Count, "item")} to the Recycle Bin; deleted {destroyed.Count} for good");
        if (theirs.Count > 0) TellAnothersBin(theirs, replacing: false);
        // (The rest went; these are still here, and why.)
        var refusedToGo = held.Count > 0 || cancelled ? held : paths.Where(p => !gone.Contains(p) && going.Contains(p) && (toBin.Contains(p) || forGood.Contains(p))).ToList();
        if (refusedToGo.Count > 0) await ExplainInUseAsync("delete", refusedToGo);
        return true;
    }

    /// <summary>These went into the Recycle Bin of the administrator who allowed it (RecycleBin.InAnothersBin).</summary>
    /// <param name="replacing">They made room for new versions that then weren't added.</param>
    private void TellAnothersBin(IReadOnlyList<string> theirs, bool replacing)
    {
        bool one = theirs.Count == 1;
        string name = one ? $"“{Path.GetFileName(theirs[0])}”" : $"{theirs.Count:N0} items", it = one ? "it" : "them";
        host.Tell(replacing ? $"{name} {(one ? "was" : "were")} removed but not replaced" : $"{name} went to the administrator's Recycle Bin",
            (replacing ? $"The new {(one ? "version wasn't" : "versions weren't")} added. The old {(one ? "one is" : "ones are")} in the administrator's Recycle Bin. " : "")
            + $"Undo can't bring {it} back. To get {it} back, sign in to the administrator's account and restore {it} from the Recycle Bin there.");
    }
}
