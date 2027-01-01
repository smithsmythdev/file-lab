using FileLab.Engine.Naming;

namespace FileLab.Engine.FileSystem;

/// <summary>What to do with one file whose name is already taken where it's going.</summary>
public enum ClashChoice { Replace, Skip, KeepBoth }

/// <summary>A file arriving where a file of the same name already is.</summary>
public sealed record Clash(string Source, string Destination, long SourceSize, long DestinationSize, DateTime SourceModifiedUtc, DateTime DestinationModifiedUtc)
{
    /// <summary>
    /// How far apart two times can be and still be "the same": FAT / exFAT drives (memory cards, many USB sticks)
    /// keep times only to 2 s, so a file copied there differs by up to that; NTFS keeps them exactly and copies keep
    /// them, so there it's exact (a 1 s tolerance once marked two different same-length files saved a second apart
    /// as identical).
    /// </summary>
    public double ToleranceSeconds { get; init; } = 0.001;
    /// <summary>Same size and the same time: almost surely the same file ("Skip N files with the same date and size").</summary>
    public bool Identical => SourceSize == DestinationSize && Math.Abs((SourceModifiedUtc - DestinationModifiedUtc).TotalSeconds) <= ToleranceSeconds;
    public bool SourceNewer => SourceModifiedUtc > DestinationModifiedUtc.AddSeconds(ToleranceSeconds);
    public bool SourceOlder => SourceModifiedUtc < DestinationModifiedUtc.AddSeconds(-ToleranceSeconds);
}

/// <summary>
/// Works out a copy or move before anything is touched (dropping files whose names already exist must ask, as
/// Windows does, not quietly number them):
/// - items whose name is free go across as they are;
/// - a folder whose name is taken by a folder is merged into it, its contents looked at one by one;
/// - a file whose name is taken by a file is a <see cref="Clash"/>, for the user to decide;
/// - a file meeting a folder of the same name (or the other way round) can't replace it, so it keeps both;
/// - copying into the folder the items are in (duplicating) numbers them, as before.
/// Then <see cref="Resolve"/> turns the user's choices into the final list of what goes where.
/// </summary>
public sealed class TransferPlan
{
    /// <summary>Ready to go: whole items, or (inside merged folders) single files and sub-folders.</summary>
    public List<(string From, string To)> Pairs { get; } = [];
    public List<Clash> Clashes { get; } = [];
    /// <summary>Source folders that were merged into existing ones — after a move, removed if left empty.</summary>
    public List<string> MergedSources { get; } = [];
    /// <summary>How many of the items asked for take part (moving onto the same folder doesn't).</summary>
    public int ItemCount { get; set; }
    /// <summary>Why nothing can be done (e.g. a folder into itself), or null.</summary>
    public string? Problem { get; set; }
    /// <summary>Items being moved to where they already are, by another address (a mapped drive and its network address, a
    /// folder link): left alone.</summary>
    public int AlreadyThere { get; private set; }
    /// <summary>Folders inside merged ones that Windows wouldn't let File Lab read: left out.</summary>
    public int Unreadable { get; private set; }

    private bool _move;

    private readonly Dictionary<string, HashSet<string>> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private DuplicateNamingStyle _naming;

    public static TransferPlan Make(IReadOnlyList<string> sources, string targetFolder, bool move, DuplicateNamingStyle naming)
    {
        var plan = new TransferPlan { _naming = naming, _move = move };
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetFolder));
        // The same folder by another address counts as the same (SameItem): asked once per folder the items are in.
        var isTarget = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        List<string>? above = null;
        foreach (var src in sources)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(src));
            string parent = Path.GetDirectoryName(full) ?? "";
            if (!isTarget.TryGetValue(parent, out bool sameFolder))
                isTarget[parent] = sameFolder = string.Equals(Path.TrimEndingDirectorySeparator(parent), target, StringComparison.OrdinalIgnoreCase)
                    || parent.Length > 0 && SameItem.Are(parent, target);
            if (move && sameFolder) continue; // moving onto itself: nothing to do
            bool isDir = Directory.Exists(full);
            above ??= Above(target);
            if (isDir && ((target + "\\").StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase) || SameItem.IdOf(full) is { } id && above.Any(a => SameItem.IdOf(a) == id && SameItem.Are(a, full))))
            {
                plan.Problem = "Can't put a folder inside itself";
                return plan;
            }
            plan.ItemCount++;
            if (sameFolder) { plan.KeepBoth(full, target, isDir); continue; } // duplicating
            plan.Place(full, Path.Combine(target, Path.GetFileName(full)), isDir);
        }
        return plan;
    }

    /// <summary>The folder and every folder above it.</summary>
    private static List<string> Above(string folder)
    {
        var all = new List<string>();
        for (string? at = folder; at is not null; at = Path.GetDirectoryName(at)) all.Add(at);
        return all;
    }

    /// <summary>One item going to one place: straight there, merged, a clash, or kept beside what's there.</summary>
    private void Place(string from, string to, bool isDir)
    {
        string dir = Path.GetDirectoryName(to)!;
        bool reservedHere = _reserved.TryGetValue(dir, out var names) && names.Contains(Path.GetFileName(to));
        if (!reservedHere && !Path.Exists(to))
        {
            Reserve(dir, Path.GetFileName(to));
            Pairs.Add((from, to));
            return;
        }
        // What's there is this very item, by another address: "Replace" would have taken the only copy. A move leaves it
        // alone, a copy goes beside it, as when duplicating.
        if (!reservedHere && SameItem.Are(from, to))
        {
            if (_move) { AlreadyThere++; Reserve(dir, Path.GetFileName(to)); }
            else KeepBoth(from, dir, isDir);
            return;
        }
        bool targetIsDir = Directory.Exists(to);
        // (Folder links — either side — are never merged into: that would follow them. Kept beside instead.)
        if (!reservedHere && isDir && targetIsDir && !FolderLinks.IsLink(from) && !FolderLinks.IsLink(to)) { Merge(from, to); return; }
        // (A name Windows takes for its neighbour's: what's there can't go to the Recycle Bin, so it's kept beside, never replaced.)
        if (!reservedHere && !isDir && !targetIsDir && !FolderPath.IsReadAsAnother(FolderPath.Plain(to)))
        {
            var s = new FileInfo(from);
            var d = new FileInfo(to);
            // (Gone since it was picked: it goes on to the copy under a name of its own, which reports it like any missing file.)
            if (!s.Exists || !d.Exists) { KeepBoth(from, dir, isDir); return; }
            Clashes.Add(new Clash(from, to, s.Length, d.Length, s.LastWriteTimeUtc, d.LastWriteTimeUtc)
            {
                ToleranceSeconds = IsFat(from) || IsFat(to) ? 2 : 0.001,
            });
            // The name is this clash's now: a second item of the same name in the same transfer (two "a.txt" from two
            // folders) is kept beside it, not made a second clash for the same file — both "Replace" sent two files to one
            // name, and the second failed.
            Reserve(dir, Path.GetFileName(to));
            return;
        }
        KeepBoth(from, dir, isDir); // a file meeting a folder (or the reverse), or two arrivals with one name
    }

    private void Merge(string fromDir, string toDir)
    {
        MergedSources.Add(fromDir);
        // Every file, online-only cloud files included (they're "reparse points" too: skipping those left them out of merged
        // copies). Folder links aren't merged into (a link is placed as a whole instead, and the copy
        // engine keeps its original).
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 };
        List<string> dirs, files;
        try { (dirs, files) = ([.. Directory.EnumerateDirectories(fromDir, "*", options)], [.. Directory.EnumerateFiles(fromDir, "*", options)]); }
        catch (UnauthorizedAccessException) { Unreadable++; return; } // (said at the end, not passed over in silence)
        foreach (var d in dirs)
            Place(FolderPath.Exact(d), FolderPath.Exact(Path.Combine(toDir, Path.GetFileName(d))), isDir: true);
        foreach (var f in files)
            Place(FolderPath.Exact(f), FolderPath.Exact(Path.Combine(toDir, Path.GetFileName(f))), isDir: false);
    }

    private readonly Dictionary<string, bool> _fat = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Is the path on a FAT / exFAT drive (times kept to 2 s)? Asked once per drive.</summary>
    private bool IsFat(string path)
    {
        string root = Path.GetPathRoot(path) ?? "";
        if (_fat.TryGetValue(root, out bool fat)) return fat;
        try { fat = !root.StartsWith(@"\\", StringComparison.Ordinal) && new DriveInfo(root).DriveFormat.Contains("FAT", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { fat = false; }
        return _fat[root] = fat;
    }

    private void KeepBoth(string from, string dir, bool isDir)
    {
        string name = NameCollision.GetAvailableName(dir, Path.GetFileName(from), isDir, _naming, reserved: ReservedIn(dir));
        Pairs.Add((from, Path.Combine(dir, name)));
    }

    private HashSet<string> ReservedIn(string dir)
    {
        if (!_reserved.TryGetValue(dir, out var set)) _reserved[dir] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return set;
    }

    private void Reserve(string dir, string name) => ReservedIn(dir).Add(name);

    /// <summary>
    /// The final list: everything ready plus each clash as chosen — Replace goes to the same name (the file there is
    /// listed in <paramref name="replaced"/>, to be put in the Recycle Bin first), Keep both gets a free name in the
    /// user's style, Skip leaves both where they are.
    /// </summary>
    public List<(string From, string To)> Resolve(IReadOnlyDictionary<Clash, ClashChoice> choices, out List<string> replaced)
    {
        var pairs = new List<(string, string)>(Pairs);
        replaced = [];
        foreach (var clash in Clashes)
        {
            switch (choices.TryGetValue(clash, out var c) ? c : ClashChoice.Skip)
            {
                case ClashChoice.Replace:
                    replaced.Add(clash.Destination);
                    pairs.Add((clash.Source, clash.Destination));
                    break;
                case ClashChoice.KeepBoth:
                    string dir = Path.GetDirectoryName(clash.Destination)!;
                    pairs.Add((clash.Source, Path.Combine(dir, NameCollision.GetAvailableName(dir, Path.GetFileName(clash.Source), false, _naming, reserved: ReservedIn(dir)))));
                    break;
            }
        }
        return pairs;
    }

    /// <summary>After a move: merged source folders left empty are removed (deepest first); ones still holding skipped files stay.</summary>
    public void RemoveEmptyMergedSources()
    {
        foreach (var dir in MergedSources.OrderByDescending(d => d.Length))
        {
            try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
