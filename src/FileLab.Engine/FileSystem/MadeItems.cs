using System.IO.Enumeration;

namespace FileLab.Engine.FileSystem;

/// <summary>
/// Files and folders File Lab has just made (a copy, a new folder, what came out of an archive), remembered as they
/// were then: names, sizes and dates, everything in a folder included. Undo removes only what's still exactly that. Anything
/// edited, added or taken away since is somebody's work, and stays.
/// Looked at in the background, from names and dates alone: no file is opened, and no online-only file is downloaded.
/// </summary>
public sealed class MadeItems
{
    private readonly record struct Print(long Entries, long Bytes, ulong Mix);

    private readonly Task<Dictionary<string, Print?>> _made;

    public MadeItems(IEnumerable<string> paths)
    {
        Paths = [.. paths.Distinct(StringComparer.OrdinalIgnoreCase)];
        _made = Task.Run(() => Paths.ToDictionary(p => p, Of, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>These too, made just now; all others as they were remembered.</summary>
    private MadeItems(MadeItems before, IReadOnlyCollection<string> now)
    {
        Paths = [.. before.Paths.Union(now, StringComparer.OrdinalIgnoreCase)];
        _made = Task.Run(async () =>
        {
            var prints = new Dictionary<string, Print?>(await before._made.ConfigureAwait(false), StringComparer.OrdinalIgnoreCase);
            foreach (string p in now) prints[p] = Of(p);
            return prints;
        });
    }

    /// <summary>Some of them made again (a Redo): remembered as they are now. The others keep what is known of them: one that
    /// wasn't made again may be somebody's own by now.</summary>
    public MadeItems Again(IReadOnlyCollection<string> now) => new(this, now);

    public IReadOnlyList<string> Paths { get; }

    /// <summary>Done once they've been looked at.</summary>
    public Task Ready => _made;

    /// <summary>Which are still as they were made, and which have changed since (or couldn't be read, then or now: never taken
    /// for unchanged). Those that aren't there any more are in neither.</summary>
    public async Task<(List<string> Same, List<string> Changed)> LookAsync()
    {
        var made = await _made.ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var (same, changed) = (new List<string>(), new List<string>());
            foreach (var path in Paths)
                if (Path.Exists(path)) (made[path] is { } then && Of(path) is { } now && then == now ? same : changed).Add(path);
            return (same, changed);
        }).ConfigureAwait(false);
    }

    private static Print? Of(string path)
    {
        try
        {
            if (new FileInfo(path) is { Exists: true } file) return new Print(1, file.Length, Mix("", file.Length, file.LastWriteTimeUtc.Ticks));
            if (!Directory.Exists(path)) return null;
            if (FolderLinks.IsLink(path)) return new Print(0, 0, 1); // (the link itself; what it points to isn't part of it)
            long entries = 0, bytes = 0;
            ulong mix = 0;
            var all = new FileSystemEnumerable<(long Size, ulong Mix)>(path,
                (ref FileSystemEntry e) =>
                {
                    long size = e.IsDirectory ? -1 : e.Length;
                    // (A folder by its name only: its own date changes with anything touched inside, a Thumbs.db too.)
                    return (size, Mix(string.Concat(e.Directory[e.RootDirectory.Length..], "\\", e.FileName), size, e.IsDirectory ? 0 : e.LastWriteTimeUtc.Ticks));
                },
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 })
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => e.IsDirectory || !WindowsOwn(e.FileName),
                ShouldRecursePredicate = (ref FileSystemEntry e) => FolderLinks.ShouldRecurse(ref e),
            };
            foreach (var (size, one) in all)
            {
                entries++;
                if (size > 0) bytes += size;
                unchecked { mix += one; } // (a sum: whatever order Windows lists them in)
            }
            return new Print(entries, bytes, mix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Written by Windows itself just from looking at a folder: nobody's work.</summary>
    private static bool WindowsOwn(ReadOnlySpan<char> name) =>
        name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

    private static ulong Mix(string name, long size, long ticks)
    {
        unchecked
        {
            ulong h = 14695981039346656037;
            foreach (char c in name) h = (h ^ c) * 1099511628211;
            h = (h ^ (ulong)size) * 1099511628211;
            h ^= h >> 29;
            h = (h ^ (ulong)ticks) * 0xBF58476D1CE4E5B9;
            return h ^ h >> 32;
        }
    }
}
