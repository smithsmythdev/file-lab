namespace FileLab.Engine.FileSystem;

/// <summary>
/// Deletes through Windows, which gives Recycle Bin support and asks for permission where it is needed (ShellDelete does the
/// work, on a thread of its own). </summary>
public static class ShellOperations
{
    /// <summary>
    /// To the Recycle Bin. With FOF_NOCONFIRMATION alone Windows would destroy, without a word, whatever it can't recycle (no
    /// Recycle Bin on that drive, or too big for it): FOF_WANTNUKEWARNING makes it ask first — Microsoft Learn (SHFILEOPSTRUCT
    /// / IFileOperation::SetOperationFlags): "Send a warning if a file or folder is being destroyed during a delete operation
    /// rather than recycled. This flag partially overrides FOF_NOCONFIRMATION." </summary>
    public static Task<bool> RecycleAsync(IReadOnlyList<string> paths, nint owner, OperationControl? control = null, IProgress<OperationProgress>? progress = null) =>
        Delete(paths, toBin: true, owner, control, progress);

    private static async Task<bool> Delete(IReadOnlyList<string> paths, bool toBin, nint owner, OperationControl? control, IProgress<OperationProgress>? progress)
    {
        // (Windows would delete another file than the one meant: never handed over.)
        var meant = paths.Where(p => !FolderPath.IsReadAsAnother(FolderPath.Plain(p))).ToList();
        return (meant.Count == 0 || await ShellDelete.PathsAsync(meant, toBin, owner, control, progress)) && meant.Count == paths.Count;
    }

    /// <summary>Permanent delete. The caller has asked first, in File Lab's own box (Windows' own "permanently delete?"
    /// box looks out of place), so Windows isn't asked to confirm again.</summary>
    public static async Task<bool> DeletePermanentlyAsync(IReadOnlyList<string> paths, nint owner, OperationControl? control = null, IProgress<OperationProgress>? progress = null)
    {
        // Windows' own delete doesn't take paths of 260 characters and more ("the file name is too long"), nor a folder
        // holding one, nor a folder holding a name that ends in a dot or a space: File Lab deletes those itself.
        using var working = FileWork.Begin("Deleting", steps: true);
        var tooLong = await Task.Run(() => paths.Where(p => IsTooLong(p) || Holds(p, e => IsTooLong(e) || FolderPath.IsReadAsAnother(e))).ToHashSet(StringComparer.OrdinalIgnoreCase));
        bool ok = await Delete([.. paths.Where(p => !tooLong.Contains(p))], toBin: false, owner, control, progress);
        return tooLong.Count == 0 ? ok : await Task.Run(() => tooLong.Select(p => control?.IsCancelled != true && DeleteLong(p)).ToList().All(gone => gone)) && ok;
    }

    /// <summary>Too long a path for Windows' own delete and for the Recycle Bin.</summary>
    public static bool IsTooLong(string path) => path.Length >= 260;

    /// <summary>Somewhere in this folder is a name that ends in a dot or a space. Windows reads it as another name, finds
    /// nothing there, and refuses the whole folder, for the Recycle Bin too.</summary>
    public static bool HoldsOddName(string folder) => !FolderPath.IsReadAsAnother(FolderPath.Plain(folder)) && Holds(folder, FolderPath.IsReadAsAnother);

    private static bool Holds(string folder, Func<string, bool> such)
    {
        try
        {
            return Directory.Exists(folder) && !FolderLinks.IsLink(folder)
                && FolderWalk.All(folder, new FolderWalk.Unread()).Any(e => such(e.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool DeleteLong(string path)
    {
        if (FolderPath.IsReadAsAnother(FolderPath.Plain(path))) return false;
        path = FolderPath.Long(path); // (so every name inside is taken exactly as written)
        try
        {
            if (!Directory.Exists(path))
            {
                if (!File.Exists(path)) return true;
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                File.Delete(path);
                return true;
            }
            // (A folder link: the link goes, never what it points to.)
            // Those inside go first, one by one: .NET refuses them in a path written this way.
            if (!FolderLinks.IsLink(path))
            {
                List<string> links = [];
                foreach (var e in FolderWalk.All(path, new FolderWalk.Unread()))
                    if (e.IsLink) links.Add(e.Path);
                    else if (File.GetAttributes(e.Path) is var a && (a & FileAttributes.ReadOnly) != 0) File.SetAttributes(e.Path, a & ~FileAttributes.ReadOnly);
                foreach (string link in links) Directory.Delete(link);
            }
            Directory.Delete(path, recursive: !FolderLinks.IsLink(path));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
