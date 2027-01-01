using System.Collections.Concurrent;
using System.IO.Enumeration;

namespace FileLab.Engine.FileSystem;

/// <summary>
/// Online-only files: a name, a size and a date here, their contents only in the cloud. Renamed out of their cloud folder
/// they'd be empty stand-ins that nothing can open, with the cloud app no longer looking after them. So a move that takes
/// any of them out of their cloud folder is done as to another drive: downloaded, checked, and only then removed.
/// </summary>
public static partial class FileCopier
{
    /// <summary>The cloud folder a path is in (its top folder), or null. Set by the app, which knows them.</summary>
    public static Func<string, string?>? CloudRootOf { get; set; }

    /// <summary>Can this move be a rename, or do the contents have to be copied? May look through a whole folder: not for
    /// the window's thread.</summary>
    public static bool CanJustRename(string from, string to) =>
        SameVolume(from, to) && !TestAsOtherDrive && !TakesOnlineOnlyOut(from, to);

    private static bool TakesOnlineOnlyOut(string from, string to)
    {
        // (A cloud folder moved as a whole is left to the cloud app: copied and removed, it would be emptied online too.)
        if (CloudRootOf is not { } rootOf || rootOf(from) is not { } root || SamePlace(from, root)) return false;
        return !(rootOf(to) is { } other && SamePlace(root, other)) && AnyOnlineOnly(from);
    }

    /// <summary>Is this file, or anything in this folder, online-only? Names and marks only: nothing is downloaded.</summary>
    private static bool AnyOnlineOnly(string path)
    {
        const FileAttributes online = FileAttributes.Offline | (FileAttributes)0x40000 /* recall on open */ | (FileAttributes)0x400000 /* recall on data access */;
        try
        {
            if ((File.GetAttributes(path) & online) != 0) return true;
            if (!Directory.Exists(path) || FolderLinks.IsLink(path)) return false;
            return new FileSystemEnumerable<bool>(path, static (ref FileSystemEntry e) => true,
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
            {
                ShouldIncludePredicate = static (ref FileSystemEntry e) => (e.Attributes & online) != 0,
                ShouldRecursePredicate = FolderLinks.ShouldRecurse,
            }.Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool SamePlace(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, string> ArrivingNow = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The kind a file File Lab is copying now will be (".txt" for "x.txt.partial"), or null.</summary>
    public static string? ArrivingAs(string path) => ArrivingNow.TryGetValue(path, out var kind) ? kind : null;

    private readonly struct Arriving : IDisposable
    {
        private readonly string _at;
        public Arriving(string at, string dst) { _at = at; ArrivingNow[at] = Path.GetExtension(dst); }
        public void Dispose() => ArrivingNow.TryRemove(_at, out _);
    }
}
