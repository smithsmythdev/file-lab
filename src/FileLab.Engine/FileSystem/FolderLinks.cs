namespace FileLab.Engine.FileSystem;

/// <summary>
/// Telling a folder link (a junction or symbolic link — followed, it can loop, or lead off to another drive) from a cloud
/// app's placeholder (OneDrive, Dropbox: also marked "reparse point", but ordinary files and folders of the user's own).
/// Skipping every reparse point — as merging once did — left online-only cloud files out of
/// merged copies (Dropbox's online-only files carry the mark). </summary>
public static class FolderLinks
{
    /// <summary>Is this folder a link to somewhere else (not to be gone into)? Only junctions and symbolic links have a
    /// link target; a cloud placeholder has none. Anything unreadable is treated as a link (the safe way: not followed).</summary>
    public static bool IsLink(string folder)
    {
        try { return new DirectoryInfo(folder).LinkTarget is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    /// <summary>For enumerations: go into this folder? Every folder except links (checked only for reparse points: rare).</summary>
    public static bool ShouldRecurse(ref System.IO.Enumeration.FileSystemEntry e) =>
        (e.Attributes & FileAttributes.ReparsePoint) == 0 || !IsLink(e.ToFullPath());

    /// <summary>
    /// A cloud folder whose contents aren't listed on this PC yet (Windows' "recall on open", or offline): opening it makes
    /// the cloud app fetch its listing from the internet.
    /// </summary>
    public static bool NotListedYet(FileAttributes a) => (a & ((FileAttributes)0x00040000 | FileAttributes.Offline)) != 0;
}
