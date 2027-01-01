using FileLab.Engine.FileSystem;
using FileLab.Engine.Archives;
using FileLab.Engine.Naming;

namespace FileLab.Engine.Jobs;

/// <summary>Undo for things newly made: taken away only while they are still as they were made.</summary>
public sealed partial class FileJobs
{
    /// <summary>Undo of a new folder: removed if it's still empty (what's been put in it since is never deleted), and said if not.</summary>
    private void UnmakeFolder(string path)
    {
        if (!Directory.Exists(path)) Steps.Say($"“{Path.GetFileName(path)}” isn't there any more", nothing: true);
        else if (Directory.EnumerateFileSystemEntries(path).Any()) Steps.Say($"“{Path.GetFileName(path)}” stays — there are things in it now", nothing: true);
        else Directory.Delete(path);
    }

    /// <summary>
    /// One Undo step for something File Lab has just made. Undo puts it in the Recycle Bin only while it's still as it was
    /// made: changed or added to since (a new folder worked in all day), it stays, and that's said.
    /// </summary>
    /// <param name="redo">Makes it again, and gives back what it made: only that is Undo's to take away. Nothing made: it says why
    /// (an exception), or gives null.</param>
    private MadeItems PushMade(string description, IEnumerable<string> paths, Func<Task<IReadOnlyList<string>?>> redo)
    {
        var made = new MadeItems(paths);
        Steps.Push(new DelegateUndoable(description, () => UnmakeAsync(made), async () =>
            made = await redo() is { Count: > 0 } now ? new MadeItems(now) : throw new IOException("it couldn't be made again")));
        return made;
    }

    /// <summary>What a Redo made, or why it made nothing.</summary>
    private static IReadOnlyList<string> Remade(OperationResult result) =>
        result.Completed.Count > 0 ? result.Completed : result.Cancelled ? throw new OperationCanceledException()
            : throw new IOException(result.Errors.Count > 0 ? result.Errors[0].Error : "it couldn't be made again");

    private async Task UnmakeAsync(MadeItems made)
    {
        Allowed(made.Paths);
        var (same, changed) = await made.LookAsync();
        if (same.Count > 0) await RecycleAsync($"Undoing: {Formatting.Count(same.Count, "item")} to the Recycle Bin", same, host.Window);
        var still = same.Where(Path.Exists).ToList(); // (Windows asked first, and was told no — or it's in use)
        bool nothing = still.Count == same.Count;
        if (same.Count + changed.Count == 0) Steps.Say(made.Paths.Count == 1 ? $"“{Path.GetFileName(made.Paths[0])}” isn't there any more" : "They aren't there any more", nothing: true);
        else if (changed.Count > 0) Steps.Say(ChangedSince(changed), nothing);
        else if (still.Count > 0) Steps.Say(still.Count == 1 ? $"“{Path.GetFileName(still[0])}” is still there" : $"{still.Count:N0} of them are still there", nothing);
    }

    /// <summary>What Undo says of things it leaves.</summary>
    private static string ChangedSince(IReadOnlyList<string> kept) => kept.Count == 1
        ? $"“{Path.GetFileName(Path.TrimEndingDirectorySeparator(kept[0]))}” stays — it has been changed since"
        : $"{kept.Count:N0} items stay — they have been changed since";

    /// <summary>
    /// A free name for a new archive: numbered like other new items when taken. A split one is free only if its first
    /// part's name is too ("photos.7z.001") — it's the parts that are made.
    /// </summary>
    private string AvailableArchiveName(string dir, string fileName, ArchiveOptions options)
    {
        string ext = ArchiveOptions.ExtensionFor(options.Format);
        string stem = fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? fileName[..^ext.Length] : fileName;
        bool split = ArchiveOptions.CanSplit(options.Format) && options.VolumeBytes > 0;
        // Numbered on the part before the extension, so "photos.tar.gz" goes to "photos 2.tar.gz" (not "photos.tar 2.gz").
        return NameCollision.GetAvailableName(dir, stem, isDirectory: true, NewItemNaming,
            exists: s => Path.Exists(Path.Combine(dir, s + ext)) || split && Path.Exists(Path.Combine(dir, s + ext + ".001"))) + ext;
    }

    /// <summary>The folder an archive extracts to: "Photos.7z" → "Photos", "photos.tar.gz", "photos.part1.rar", "photos.7z.001" → "photos".</summary>
    private static string ExtractFolderName(string archiveName)
    {
        string stem = NameCollision.Split(archiveName, false).Stem;
        if (stem.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
        stem = System.Text.RegularExpressions.Regex.Replace(stem, @"\.part\d+$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (stem.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) || stem.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            stem = NameCollision.Split(stem, false).Stem;
        return stem;
    }
}
