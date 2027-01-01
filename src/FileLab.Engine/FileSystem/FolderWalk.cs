using System.IO.Enumeration;

namespace FileLab.Engine.FileSystem;

/// <summary>One thing found in a folder, however deep. <paramref name="IsLink"/>: a folder link, not gone into.</summary>
public readonly record struct WalkedItem(string Path, bool IsDirectory, bool IsLink, long Size);

/// <summary>
/// Everything in a folder, all the way down, without following folder links — counting the folders Windows won't let
/// File Lab read. Copies and archives left those out without a word. </summary>
public static class FolderWalk
{
    /// <summary>How many folders couldn't be read.</summary>
    public sealed class Unread { public int Folders; }

    /// <param name="unread">Unreadable folders are passed over and counted here; null: the walk fails at the first one
    /// (<see cref="UnauthorizedAccessException"/>).</param>
    /// <param name="notAtTop">Folders directly inside not gone into (Windows' own bookkeeping, when a whole drive is walked).</param>
    public static IEnumerable<WalkedItem> All(string root, Unread? unread, IReadOnlyCollection<string>? notAtTop = null)
    {
        using var walker = new Walker(root, unread is null) { NotAtTop = notAtTop };
        try { while (walker.MoveNext()) yield return walker.Current; }
        finally { if (unread is not null) unread.Folders += walker.Unreadable; }
    }

    private sealed class Walker(string root, bool strict) : FileSystemEnumerator<WalkedItem>(root,
        new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0, BufferSize = 64 * 1024 })
    {
        private readonly bool _strict = strict;
        public int Unreadable; // (counted from the base constructor on: the top folder is opened there)
        public IReadOnlyCollection<string>? NotAtTop { get; init; }

        protected override WalkedItem TransformEntry(ref FileSystemEntry e) =>
            new(e.ToFullPath(), e.IsDirectory, e.IsDirectory && !FolderLinks.ShouldRecurse(ref e), e.IsDirectory ? 0 : e.Length);

        protected override bool ShouldIncludeEntry(ref FileSystemEntry e) => !Left(ref e);

        // (Real folder links only: a cloud app's placeholder folder — OneDrive's — is a "reparse point" too, and is gone into.)
        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry e) => !Left(ref e) && FolderLinks.ShouldRecurse(ref e);

        private bool Left(ref FileSystemEntry e)
        {
            if (NotAtTop is null || !e.IsDirectory || e.Directory.Length != e.RootDirectory.Length) return false;
            foreach (var name in NotAtTop) if (e.FileName.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        protected override bool ContinueOnError(int error)
        {
            if (_strict || error != 5 /* ERROR_ACCESS_DENIED */) return false;
            Unreadable++;
            return true;
        }
    }
}
